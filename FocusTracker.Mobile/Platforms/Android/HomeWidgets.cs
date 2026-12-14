using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Graphics;
using SystemClock = Android.OS.SystemClock;
using Android.Runtime;
using Android.Widget;
using FocusTracker.Mobile.Services;
using AColor = Android.Graphics.Color;
using ACanvas = Android.Graphics.Canvas;
using APaint = Android.Graphics.Paint;
using ARectF = Android.Graphics.RectF;
using ViewStates = Android.Views.ViewStates;

namespace FocusTracker.Mobile.Platforms.Android;

// Віджети на домашньому екрані. Кожен малює збережені дані (WidgetData); нові приходять із фоновою
// синхронізацією (раз на 15 хв) і при зміні фокус-режиму. Натиск відкриває застосунок.
public abstract class HomeWidget : AppWidgetProvider
{
    protected static readonly AColor Productive = AColor.ParseColor("#4CD964");
    protected static readonly AColor Neutral = AColor.ParseColor("#FFD54F");
    protected static readonly AColor Unproductive = AColor.ParseColor("#FF6B6B");
    protected static readonly AColor Accent = AColor.ParseColor("#6EA8FE");
    protected static readonly AColor Track = AColor.ParseColor("#2C2A31");
    protected static readonly AColor Muted = AColor.ParseColor("#A3A0AA");

    protected abstract int Layout { get; }
    protected abstract void Fill(Context context, RemoteViews views, WidgetData.Summary? today);

    public override void OnUpdate(Context? context, AppWidgetManager? manager, int[]? ids)
    {
        if (context == null || manager == null || ids == null) return;
        manager.UpdateAppWidget(ids, Build(context));
    }

    public RemoteViews Build(Context context)
    {
        var views = new RemoteViews(context.PackageName, Layout);
        var launch = context.PackageManager?.GetLaunchIntentForPackage(context.PackageName!);
        if (launch != null)
        {
            var pending = PendingIntent.GetActivity(context, 0, launch, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            views.SetOnClickPendingIntent(Resource.Id.widget_root, pending);
        }
        var summary = WidgetData.Current;
        // Учорашні дані після півночі не показуємо як сьогоднішні
        Fill(context, views, summary != null && summary.Date == DateTime.Today ? summary : null);
        return views;
    }

    protected static void Show(RemoteViews views, int id, bool visible) =>
        views.SetViewVisibility(id, visible ? ViewStates.Visible : ViewStates.Gone);

    protected static void Text(RemoteViews views, int id, string? text)
    {
        views.SetTextViewText(id, text ?? "");
        Show(views, id, !string.IsNullOrEmpty(text));
    }

    protected static string Percent(WidgetData.Summary? s) =>
        s is { TotalSeconds: > 0 } ? $"{Math.Round(s.ProductiveSeconds * 100 / s.TotalSeconds)}%" : "—";

    protected static string Format(double minutes)
    {
        var m = (int)Math.Round(Math.Max(minutes, 0));
        return m >= 60 ? $"{m / 60} год {m % 60:00} хв" : $"{m} хв";
    }

    protected static string Short(double minutes)
    {
        var m = (int)Math.Round(Math.Max(minutes, 0));
        return $"{m / 60}:{m % 60:00}";
    }

    protected static string LimitText(string name, double left)
    {
        var minutes = (int)Math.Floor(left);
        return minutes > 0 ? $"Ліміт {name}: залишилось {Format(minutes)}" : $"Ліміт {name} вичерпано";
    }

    protected static string? FocusLine()
    {
        if (!FocusState.IsActive || FocusState.UntilUtc is not { } until) return null;
        return $"Фокус до {until.ToLocalTime():HH:mm}";
    }

    protected static AColor CategoryColor(string? category) => category switch
    {
        "Продуктивні" => Productive,
        "Суміжні" => Neutral,
        "Непродуктивні" => Unproductive,
        _ => Muted,
    };

    // Смужка з кольорових частин; RemoteViews не вміє змінювати ваги, тож малюємо картинкою
    protected static Bitmap Bar(params (double Value, AColor Color)[] parts)
    {
        const int width = 600, height = 12;
        var bitmap = Bitmap.CreateBitmap(width, height, Bitmap.Config.Argb8888!)!;
        using var canvas = new ACanvas(bitmap);
        using var clip = new global::Android.Graphics.Path();
        clip.AddRoundRect(new ARectF(0, 0, width, height), height / 2f, height / 2f, global::Android.Graphics.Path.Direction.Cw!);
        canvas.ClipPath(clip);
        using var paint = new APaint { AntiAlias = true, Color = Track };
        canvas.DrawRect(0, 0, width, height, paint);

        var total = parts.Sum(p => p.Value);
        if (total <= 0) return bitmap;
        float x = 0;
        foreach (var (value, color) in parts)
        {
            var w = (float)(value / total * width);
            if (w <= 0) continue;
            paint.Color = color;
            canvas.DrawRect(x, 0, x + w, height, paint);
            x += w;
        }
        return bitmap;
    }

    protected static Bitmap Balance(WidgetData.Summary? s) => s == null
        ? Bar()
        : Bar((s.ProductiveSeconds, Productive), (s.NeutralSeconds, Neutral), (s.UnproductiveSeconds, Unproductive));

    // Кільце: частка fraction кольором color від 12 години за годинниковою стрілкою
    protected static Bitmap Ring(double fraction, AColor color)
    {
        const int size = 240, stroke = 22;
        var bitmap = Bitmap.CreateBitmap(size, size, Bitmap.Config.Argb8888!)!;
        using var canvas = new ACanvas(bitmap);
        using var paint = new APaint { AntiAlias = true, StrokeWidth = stroke, Color = Track };
        paint.SetStyle(APaint.Style.Stroke);
        paint.StrokeCap = APaint.Cap.Round;
        var rect = new ARectF(stroke / 2f, stroke / 2f, size - stroke / 2f, size - stroke / 2f);
        canvas.DrawArc(rect, 0, 360, false, paint);
        if (fraction > 0)
        {
            paint.Color = color;
            canvas.DrawArc(rect, -90, (float)(Math.Clamp(fraction, 0, 1) * 360), false, paint);
        }
        return bitmap;
    }
}

// Усі віджети застосунку: перемалювати після синхронізації чи зміни фокус-режиму
public static class HomeWidgets
{
    private static readonly HomeWidget[] All =
    {
        new FocusWidget(), new RingWidget(), new FocusTimerWidget(), new CoachWidget(), new DayWidget(),
    };

    public static void UpdateAll(Context context)
    {
        var manager = AppWidgetManager.GetInstance(context);
        if (manager == null) return;
        foreach (var widget in All)
        {
            try
            {
                var ids = manager.GetAppWidgetIds(new ComponentName(context, Java.Lang.Class.FromType(widget.GetType())));
                if (ids == null || ids.Length == 0) continue;
                manager.UpdateAppWidget(ids, widget.Build(context));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Widget update {widget.GetType().Name}: {ex}");
            }
        }
    }
}

// A · Компакт 4×2 (назва класу лишилась від першої версії, щоб уже додані віджети не зникли)
[BroadcastReceiver(Label = "FocusTracker · Компакт", Exported = true)]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/focus_widget_info")]
[Register("com.clem97121.focustracker.FocusWidget")]
public class FocusWidget : HomeWidget
{
    protected override int Layout => Resource.Layout.focus_widget;

    protected override void Fill(Context context, RemoteViews views, WidgetData.Summary? s)
    {
        views.SetTextViewText(Resource.Id.widget_total, s == null ? "—" : Format(s.TotalSeconds / 60));
        views.SetTextViewText(Resource.Id.widget_percent, s == null ? "" : Percent(s));
        views.SetTextViewText(Resource.Id.widget_updated, s?.UpdatedAt.ToString("HH:mm") ?? (WidgetData.Current == null ? "чекає синхронізації" : ""));
        views.SetImageViewBitmap(Resource.Id.widget_bar, Balance(s));
        Text(views, Resource.Id.widget_focus, FocusLine());

        if (s is { LimitName: { } name, LimitLeftMinutes: { } left })
        {
            Text(views, Resource.Id.widget_limit, LimitText(name, left));
            views.SetTextColor(Resource.Id.widget_limit, left > 10 ? AColor.White : Unproductive);
        }
        else
        {
            Show(views, Resource.Id.widget_limit, false);
        }
    }
}

// E · Кільце продуктивності 2×2
[BroadcastReceiver(Label = "FocusTracker · Кільце", Exported = true)]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/focus_widget_ring_info")]
[Register("com.clem97121.focustracker.RingWidget")]
public class RingWidget : HomeWidget
{
    protected override int Layout => Resource.Layout.focus_widget_ring;

    protected override void Fill(Context context, RemoteViews views, WidgetData.Summary? s)
    {
        var fraction = s is { TotalSeconds: > 0 } ? s.ProductiveSeconds / s.TotalSeconds : 0;
        views.SetImageViewBitmap(Resource.Id.widget_ring, Ring(fraction, Productive));
        views.SetTextViewText(Resource.Id.widget_percent, Percent(s));
        views.SetTextViewText(Resource.Id.widget_total, s == null ? "" : Format(s.TotalSeconds / 60));
    }
}

// B · Фокус-таймер 4×2: системний Chronometer рахує назад сам, без оновлень щосекунди
[BroadcastReceiver(Label = "FocusTracker · Фокус-таймер", Exported = true)]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/focus_widget_timer_info")]
[Register("com.clem97121.focustracker.FocusTimerWidget")]
public class FocusTimerWidget : HomeWidget
{
    protected override int Layout => Resource.Layout.focus_widget_timer;

    protected override void Fill(Context context, RemoteViews views, WidgetData.Summary? s)
    {
        if (FocusState.IsActive && FocusState.UntilUtc is { } until)
        {
            var left = until - DateTime.UtcNow;
            var started = FocusState.StartedUtc is { } st && st < until ? st : DateTime.UtcNow;
            var length = (until - started).TotalSeconds;
            views.SetImageViewBitmap(Resource.Id.widget_ring, Ring(length > 0 ? left.TotalSeconds / length : 0, Accent));
            views.SetChronometer(Resource.Id.widget_timer, SystemClock.ElapsedRealtime() + (long)left.TotalMilliseconds, null, true);
            views.SetChronometerCountDown(Resource.Id.widget_timer, true);
            Show(views, Resource.Id.widget_timer, true);
            Show(views, Resource.Id.widget_total, false);
            views.SetTextViewText(Resource.Id.widget_focus_label, $"Фокус до {until.ToLocalTime():HH:mm}");
            Text(views, Resource.Id.widget_focus_reason, string.IsNullOrWhiteSpace(FocusState.Reason) ? "Фокус-режим" : FocusState.Reason);
            Text(views, Resource.Id.widget_focus_apps, FocusState.Apps.Count > 0 ? $"Заблоковано: {string.Join(", ", FocusState.Apps)}" : null);
        }
        else
        {
            views.SetImageViewBitmap(Resource.Id.widget_ring, Ring(0, Accent));
            views.SetChronometer(Resource.Id.widget_timer, SystemClock.ElapsedRealtime(), null, false);
            Show(views, Resource.Id.widget_timer, false);
            Text(views, Resource.Id.widget_total, s == null ? "—" : Short(s.TotalSeconds / 60));
            views.SetTextViewText(Resource.Id.widget_focus_label, "Фокус не увімкнено");
            Text(views, Resource.Id.widget_focus_reason, "Попросіть Коуча в чаті");
            Text(views, Resource.Id.widget_focus_apps, s == null ? null : $"Сьогодні: {Format(s.TotalSeconds / 60)}, продуктивно {Percent(s)}");
        }
    }
}

// C · План від Коуча 4×3
[BroadcastReceiver(Label = "FocusTracker · План від Коуча", Exported = true)]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/focus_widget_coach_info")]
[Register("com.clem97121.focustracker.CoachWidget")]
public class CoachWidget : HomeWidget
{
    private static readonly int[] Rows = { Resource.Id.widget_task0, Resource.Id.widget_task1, Resource.Id.widget_task2, Resource.Id.widget_task3, Resource.Id.widget_task4 };
    private static readonly int[] Boxes = { Resource.Id.widget_task0_box, Resource.Id.widget_task1_box, Resource.Id.widget_task2_box, Resource.Id.widget_task3_box, Resource.Id.widget_task4_box };
    private static readonly int[] Texts = { Resource.Id.widget_task0_text, Resource.Id.widget_task1_text, Resource.Id.widget_task2_text, Resource.Id.widget_task3_text, Resource.Id.widget_task4_text };

    protected override int Layout => Resource.Layout.focus_widget_coach;

    protected override void Fill(Context context, RemoteViews views, WidgetData.Summary? s)
    {
        var tasks = s?.Tasks ?? new();
        views.SetTextViewText(Resource.Id.widget_tasks_header, s == null ? "Сьогодні" : $"Сьогодні · {s.TasksDone} з {s.TasksTotal}");
        views.SetTextViewText(Resource.Id.widget_xp, s is { XpToday: > 0 } ? $"+{s.XpToday} XP" : "");
        Show(views, Resource.Id.widget_no_tasks, tasks.Count == 0);
        for (var i = 0; i < Rows.Length; i++)
        {
            Show(views, Rows[i], i < tasks.Count);
            if (i >= tasks.Count) continue;
            var task = tasks[i];
            views.SetImageViewResource(Boxes[i], task.Done ? Resource.Drawable.focus_widget_task_done : Resource.Drawable.focus_widget_task_open);
            views.SetTextViewText(Texts[i], task.Title);
            views.SetTextColor(Texts[i], task.Done ? Muted : AColor.White);
            views.SetInt(Texts[i], "setPaintFlags", (int)(task.Done ? PaintFlags.StrikeThruText | PaintFlags.AntiAlias : PaintFlags.AntiAlias));
        }
        Text(views, Resource.Id.widget_coach, s?.CoachText is { } text ? $"Коуч: {text}" : null);
    }
}

// D · День цілком 4×4
[BroadcastReceiver(Label = "FocusTracker · День цілком", Exported = true)]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/focus_widget_day_info")]
[Register("com.clem97121.focustracker.DayWidget")]
public class DayWidget : HomeWidget
{
    private static readonly int[] AppRows = { Resource.Id.widget_app0, Resource.Id.widget_app1, Resource.Id.widget_app2 };
    private static readonly int[] AppNames = { Resource.Id.widget_app0_name, Resource.Id.widget_app1_name, Resource.Id.widget_app2_name };
    private static readonly int[] AppBars = { Resource.Id.widget_app0_bar, Resource.Id.widget_app1_bar, Resource.Id.widget_app2_bar };
    private static readonly int[] AppTimes = { Resource.Id.widget_app0_time, Resource.Id.widget_app1_time, Resource.Id.widget_app2_time };
    private static readonly int[] LimRows = { Resource.Id.widget_lim0, Resource.Id.widget_lim1, Resource.Id.widget_lim2 };
    private static readonly int[] LimNames = { Resource.Id.widget_lim0_name, Resource.Id.widget_lim1_name, Resource.Id.widget_lim2_name };
    private static readonly int[] LimLefts = { Resource.Id.widget_lim0_left, Resource.Id.widget_lim1_left, Resource.Id.widget_lim2_left };

    protected override int Layout => Resource.Layout.focus_widget_day;

    protected override void Fill(Context context, RemoteViews views, WidgetData.Summary? s)
    {
        views.SetTextViewText(Resource.Id.widget_total, s == null ? "—" : Format(s.TotalSeconds / 60));
        views.SetTextViewText(Resource.Id.widget_percent, s == null ? "" : Percent(s));
        views.SetImageViewBitmap(Resource.Id.widget_bar, Balance(s));
        views.SetTextViewText(Resource.Id.widget_sleep, s?.SleepMinutes is { } sleep ? $"{sleep / 60}:{sleep % 60:00}" : "—");
        views.SetTextViewText(Resource.Id.widget_steps, PhoneSync.StepsToday is { } steps ? steps.ToString("N0") : "—");
        views.SetTextViewText(Resource.Id.widget_tasks, s == null ? "—" : $"{s.TasksDone} / {s.TasksTotal}");

        var apps = s?.TopApps ?? new();
        var top = Math.Max(apps.FirstOrDefault()?.Seconds ?? 1, 1);
        for (var i = 0; i < AppRows.Length; i++)
        {
            Show(views, AppRows[i], i < apps.Count);
            if (i >= apps.Count) continue;
            views.SetTextViewText(AppNames[i], apps[i].Name);
            views.SetTextViewText(AppTimes[i], Short(apps[i].Seconds / 60));
            views.SetImageViewBitmap(AppBars[i], Bar((apps[i].Seconds, CategoryColor(apps[i].Category)), (top - apps[i].Seconds, Track)));
        }

        var limits = s?.Limits ?? new();
        Show(views, Resource.Id.widget_limits_title, limits.Count > 0);
        for (var i = 0; i < LimRows.Length; i++)
        {
            Show(views, LimRows[i], i < limits.Count);
            if (i >= limits.Count) continue;
            var left = Math.Floor(limits[i].LeftMinutes);
            views.SetTextViewText(LimNames[i], limits[i].Name);
            views.SetTextViewText(LimLefts[i], left >= 1 ? Format(left) : "вичерпано");
            views.SetTextColor(LimLefts[i], left > 10 ? AColor.White : Unproductive);
        }

        Text(views, Resource.Id.widget_focus, FocusLine());
    }
}
