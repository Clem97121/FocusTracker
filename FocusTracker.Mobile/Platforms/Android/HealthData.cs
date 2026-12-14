using Android.Content;
using Android.Content.PM;
using Android.Health.Connect;
using Android.Health.Connect.DataTypes;
using Android.OS;
using Android.Runtime;
using Java.Time;
using Java.Util.Concurrent;

namespace FocusTracker.Mobile.Platforms.Android;

public record DailySteps(DateOnly Date, long Steps);

public record SleepSession(DateTime StartUtc, DateTime EndUtc, int? AsleepMinutes, string Source, string? Title);

// Кроки й сон із Health Connect (вбудований в Android 14+). Лише читання.
// Кроки телефон рахує сам, без годинника: Health Connect починає записувати їх з датчика кроків,
// щойно хоч одна програма має дозвіл READ_STEPS. Сон є, лише якщо його туди пише інша програма
// (Samsung Health, Sleep as Android, Google Fit тощо).
public static class HealthData
{
    private const int RequestCode = 4247;

    private static readonly string[] Permissions =
    [
        HealthPermissions.ReadSteps,
        HealthPermissions.ReadSleep,
        // Щоб читати з фонової синхронізації кожні 15 хв, а не лише коли застосунок відкрито (Android 15+)
        HealthPermissions.ReadHealthDataInBackground,
    ];

    private static readonly IExecutor Executor = Executors.NewSingleThreadExecutor()!;

    // На Android 9–13 Health Connect — окрема програма з іншим API; її не підтримуємо
    public static bool IsSupported => Build.VERSION.SdkInt >= BuildVersionCodes.UpsideDownCake;

    public static bool HasStepsPermission(Context context) => IsSupported && Granted(context, HealthPermissions.ReadSteps);

    public static bool HasSleepPermission(Context context) => IsSupported && Granted(context, HealthPermissions.ReadSleep);

    private static bool Granted(Context context, string permission) =>
        context.CheckSelfPermission(permission) == Permission.Granted;

    // Системне вікно Health Connect з вибором дозволів
    public static void RequestPermissions(global::Android.App.Activity activity)
    {
        if (!IsSupported) return;
        activity.RequestPermissions(Permissions, RequestCode);
    }

    // Налаштування Health Connect (якщо дозвіл уже відхилили двічі, система більше не питає)
    public static void OpenSettings(Context context)
    {
        if (!IsSupported) return;
        var intent = new Intent(HealthConnectManager.ActionManageHealthPermissions)
            .PutExtra(Intent.ExtraPackageName, context.PackageName)
            .AddFlags(ActivityFlags.NewTask);
        try
        {
            context.StartActivity(intent);
        }
        catch (ActivityNotFoundException)
        {
            context.StartActivity(new Intent("android.health.connect.action.HEALTH_HOME_SETTINGS").AddFlags(ActivityFlags.NewTask));
        }
    }

    private static HealthConnectManager Manager(Context context) =>
        (HealthConnectManager)context.GetSystemService(Java.Lang.Class.FromType(typeof(HealthConnectManager)))!;

    // Кроки по днях за місцевим часом, з усіх джерел разом (Health Connect сам прибирає дублі)
    public static async Task<List<DailySteps>> ReadStepsAsync(Context context, DateOnly from, DateOnly to)
    {
        if (!HasStepsPermission(context)) return [];

        var range = new LocalTimeRangeFilter.Builder()
            .SetStartTime(LocalDateTime.Of(from.Year, from.Month, from.Day, 0, 0))!
            .SetEndTime(LocalDateTime.Of(to.Year, to.Month, to.Day, 0, 0)!.PlusDays(1))!
            .Build();
        var request = new AggregateRecordsRequest.Builder(range)
            .AddAggregationType(StepsRecord.StepsCountTotal!)!
            .Build();

        var result = await CallAsync(r => Manager(context).AggregateGroupByPeriod(request, Period.OfDays(1)!, Executor, r));
        var list = result.JavaCast<Java.Util.IList>()!;
        var days = new List<DailySteps>();
        for (var i = 0; i < list.Size(); i++)
        {
            var group = list.Get(i)!.JavaCast<AggregateRecordsGroupedByPeriodResponse>()!;
            var value = group.Get(StepsRecord.StepsCountTotal!);
            if (value == null) continue;
            var start = group.StartTime!;
            days.Add(new DailySteps(new DateOnly(start.Year, start.MonthValue, start.DayOfMonth),
                value.JavaCast<Java.Lang.Long>()!.LongValue()));
        }
        return days;
    }

    // Сесії сну, що закінчились у проміжку
    public static async Task<List<SleepSession>> ReadSleepAsync(Context context, DateTime fromUtc, DateTime toUtc)
    {
        if (!HasSleepPermission(context)) return [];

        var range = new TimeInstantRangeFilter.Builder()
            .SetStartTime(Instant.OfEpochMilli(new DateTimeOffset(fromUtc).ToUnixTimeMilliseconds()))!
            .SetEndTime(Instant.OfEpochMilli(new DateTimeOffset(toUtc).ToUnixTimeMilliseconds()))!
            .Build();
        var request = new ReadRecordsRequestUsingFilters.Builder(Java.Lang.Class.FromType(typeof(SleepSessionRecord)))
            .SetTimeRangeFilter(range)!
            .SetPageSize(100)!
            .Build();

        var result = await CallAsync(r => Manager(context).ReadRecords(request, Executor, r));
        var response = result.JavaCast<ReadRecordsResponse>()!;
        var sessions = new List<SleepSession>();
        foreach (var item in response.Records)
        {
            var record = ((Java.Lang.Object)item).JavaCast<SleepSessionRecord>()!;
            var start = ToUtc(record.StartTime!);
            var end = ToUtc(record.EndTime!);

            // Якщо програма записала фази — віднімаємо час, коли не спав
            int? asleep = null;
            var stages = record.Stages;
            if (stages is { Count: > 0 })
            {
                var awake = stages
                    .Where(s => s.Type is SleepStageType.Awake or SleepStageType.AwakeInBed or SleepStageType.AwakeOutOfBed)
                    .Sum(s => (ToUtc(s.EndTime!) - ToUtc(s.StartTime!)).TotalMinutes);
                asleep = (int)Math.Round((end - start).TotalMinutes - awake);
            }

            sessions.Add(new SleepSession(start, end, asleep,
                record.Metadata?.DataOrigin?.PackageName ?? "", record.Title));
        }
        return sessions;
    }

    private static DateTime ToUtc(Instant instant) =>
        DateTimeOffset.FromUnixTimeMilliseconds(instant.ToEpochMilli()).UtcDateTime;

    private static Task<Java.Lang.Object> CallAsync(Action<IOutcomeReceiver> call)
    {
        var receiver = new Receiver();
        call(receiver);
        return receiver.Task;
    }

    private sealed class Receiver : Java.Lang.Object, IOutcomeReceiver
    {
        private readonly TaskCompletionSource<Java.Lang.Object> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Java.Lang.Object> Task => _result.Task;

        public void OnResult(Java.Lang.Object? result) => _result.TrySetResult(result!);

        public void OnError(Java.Lang.Object error) =>
            _result.TrySetException(new InvalidOperationException(error.JavaCast<Java.Lang.Throwable>()?.Message ?? error.ToString()));
    }
}
