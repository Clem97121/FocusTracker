using Android.App;
using Android.App.Usage;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Widget;
using FocusTracker.Mobile.Services;

namespace FocusTracker.Mobile.Platforms.Android;

// Фокус-режим на телефоні без служби спеціальних можливостей (її підозрюють банки й Play Protect).
// Поки фокус триває, служба зі значком у шторці раз на секунду дивиться в історію використання,
// яка програма відкрилася. Заблоковану згортає на робочий стіл (потрібен дозвіл «Поверх інших
// програм» — без нього Android не дає фоновій програмі відкрити робочий стіл) і коротко пояснює чому.
// Фокус закінчився — служба зупиняється сама.
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeSpecialUse)]
public class FocusGuardService : Service
{
    private const int NotificationId = 7001;
    private const string ChannelId = "focus_guard";
    private const string AlertChannelId = "focus_alert";
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);
    // Без дозволу на згортання нагадуємо не частіше, ніж раз на стільки, поки програма відкрита
    private static readonly TimeSpan RemindEvery = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan RetryMinimize = TimeSpan.FromSeconds(3);

    private Handler? _handler;
    private long _checkedUntilMs;
    private string? _foreground;
    private DateTime _remindedAt = DateTime.MinValue;
    private DateTime? _shownUntil;

    // Запустити службу, якщо фокус активний (після оновлення стану з хмари чи відкриття застосунку).
    // Із фону Android інколи не дає запустити службу — тоді спробуємо з наступною синхронізацією.
    public static void Sync(Context context)
    {
        if (!FocusState.IsActive || !UsageCollector.HasPermission(context)) return;
        try
        {
            context.StartForegroundService(new Intent(context, typeof(FocusGuardService)));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Focus guard start: {ex.Message}");
        }
    }

    public static bool CanMinimize(Context context) => global::Android.Provider.Settings.CanDrawOverlays(context);

    // Системний екран «Поверх інших програм» для FocusTracker
    public static void RequestMinimizePermission(Context context)
    {
        var intent = new Intent(global::Android.Provider.Settings.ActionManageOverlayPermission,
            global::Android.Net.Uri.Parse("package:" + context.PackageName));
        intent.AddFlags(ActivityFlags.NewTask);
        context.StartActivity(intent);
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        ShowStatus();
        if (_handler == null)
        {
            // Програма, відкрита до запуску служби, теж рахується
            _checkedUntilMs = Java.Lang.JavaSystem.CurrentTimeMillis() - (long)TimeSpan.FromMinutes(5).TotalMilliseconds;
            _handler = new Handler(Looper.MainLooper!);
            _handler.Post(Check);
        }
        return StartCommandResult.Sticky;
    }

    public override void OnDestroy()
    {
        _handler?.RemoveCallbacksAndMessages(null);
        _handler = null;
        base.OnDestroy();
    }

    private void Check()
    {
        if (_handler == null) return;
        if (!FocusState.IsActive || !UsageCollector.HasPermission(this))
        {
            StopForeground(StopForegroundFlags.Remove);
            StopSelf();
            return;
        }

        try
        {
            if (FocusState.UntilUtc != _shownUntil) ShowStatus();
            UpdateForeground();
            if (_foreground != null)
            {
                var label = Label(_foreground);
                if (FocusState.Blocks(label, _foreground)) Block(label);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Focus guard: {ex}");
        }
        _handler?.PostDelayed(Check, (long)Tick.TotalMilliseconds);
    }

    // Яка програма зараз на екрані — за подіями «вікно програми стало активним» з минулої перевірки
    private void UpdateForeground()
    {
        var manager = (UsageStatsManager)GetSystemService(UsageStatsService)!;
        var now = Java.Lang.JavaSystem.CurrentTimeMillis();
        var events = manager.QueryEvents(_checkedUntilMs, now);
        _checkedUntilMs = now;
        if (events == null) return;

        var e = new UsageEvents.Event();
        while (events.HasNextEvent)
        {
            events.GetNextEvent(e);
            if (e.EventType == UsageEventType.ActivityResumed && e.PackageName != _foreground)
            {
                _foreground = e.PackageName;
                _remindedAt = DateTime.MinValue;
            }
        }
    }

    private void Block(string label)
    {
        var until = FocusState.UntilUtc?.ToLocalTime();
        var text = until is { } u ? $"{label}: фокус-режим до {u:HH:mm}" : $"{label}: фокус-режим";

        if (CanMinimize(this))
        {
            // Якщо програма досі на екрані (Android не пустив), повторимо за кілька секунд
            if (DateTime.UtcNow - _remindedAt < RetryMinimize) return;
            _remindedAt = DateTime.UtcNow;
            var home = new Intent(Intent.ActionMain).AddCategory(Intent.CategoryHome);
            home.AddFlags(ActivityFlags.NewTask);
            StartActivity(home);
            Toast.MakeText(this, text, ToastLength.Short)?.Show();
            return;
        }

        // Згорнути не можемо — лише нагадування, раз на RemindEvery
        if (DateTime.UtcNow - _remindedAt < RemindEvery) return;
        _remindedAt = DateTime.UtcNow;
        Toast.MakeText(this, text, ToastLength.Long)?.Show();
        Alert(text);
    }

    private void Alert(string text)
    {
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        if (manager.GetNotificationChannel(AlertChannelId) == null)
            manager.CreateNotificationChannel(new NotificationChannel(AlertChannelId, "Фокус-режим: нагадування", NotificationImportance.High));

        var notification = new Notification.Builder(this, AlertChannelId)
            .SetSmallIcon(Resource.Mipmap.appicon)
            .SetContentTitle("Фокус-режим")
            .SetContentText(text)
            .SetContentIntent(OpenApp())
            .SetTimeoutAfter((long)TimeSpan.FromMinutes(1).TotalMilliseconds)
            .SetAutoCancel(true)
            .Build();
        manager.Notify(NotificationId + 1, notification);
    }

    // Постійне тихе сповіщення: Android вимагає його для служби, що працює у фоні
    private void ShowStatus()
    {
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        if (manager.GetNotificationChannel(ChannelId) == null)
            manager.CreateNotificationChannel(new NotificationChannel(ChannelId, "Фокус-режим", NotificationImportance.Low));

        _shownUntil = FocusState.UntilUtc;
        var until = _shownUntil?.ToLocalTime();
        var reason = FocusState.Reason;
        var notification = new Notification.Builder(this, ChannelId)
            .SetSmallIcon(Resource.Mipmap.appicon)
            .SetContentTitle(until is { } u ? $"Фокус-режим до {u:HH:mm}" : "Фокус-режим")
            .SetContentText(reason.Length > 0 ? reason : string.Join(", ", FocusState.Apps))
            .SetContentIntent(OpenApp())
            .SetOngoing(true)
            .Build();

        if (Build.VERSION.SdkInt >= BuildVersionCodes.UpsideDownCake)
            StartForeground(NotificationId, notification, ForegroundService.TypeSpecialUse);
        else
            StartForeground(NotificationId, notification);
    }

    private PendingIntent OpenApp()
    {
        var intent = new Intent(this, typeof(MainActivity));
        intent.AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        return PendingIntent.GetActivity(this, 1, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
    }

    private string Label(string package)
    {
        try
        {
            var info = PackageManager!.GetApplicationInfo(package, PackageInfoFlags.MetaData);
            return PackageManager.GetApplicationLabel(info) ?? package;
        }
        catch (PackageManager.NameNotFoundException)
        {
            return package;
        }
    }
}
