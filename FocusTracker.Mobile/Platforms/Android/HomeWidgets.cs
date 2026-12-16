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
    // Material You: тональна гама з акценту FocusTracker #6EA8FE
    protected static readonly AColor Productive = AColor.ParseColor("#7FD49A");
    protected static readonly AColor Neutral = AColor.ParseColor("#FFE1A8");
    protected static readonly AColor Unproductive = AColor.ParseColor("#FFB4AB");
    protected static readonly AColor Accent = AColor.ParseColor("#AFC6FF");
    protected static readonly AColor AccentDark = AColor.ParseColor("#1B4B91");
    protected static readonly AColor Light = AColor.ParseColor("#D6E3FF");
    protected static readonly AColor Track = AColor.ParseColor("#33415F");
    protected static readonly AColor Muted = AColor.ParseColor("#C9D3EA");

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
    protected static Bitmap Bar(params (double Value, AColor Color)[] parts) => Bar(Track, parts);

    protected static Bitmap Bar(AColor track, params (double Value, AColor Color)[] parts)
    {
        const int width = 600, height = 12;
        var bitmap = Bitmap.CreateBitmap(width, height, Bitmap.Config.Argb8888!)!;
        using var canvas = new ACanvas(bitmap);
        using var clip = new global::Android.Graphics.Path();
        clip.AddRoundRect(new ARectF(0, 0, width, height), height / 2f, height / 2f, global::Android.Graphics.Path.Direction.Cw!);
        canvas.ClipPath(clip);
        using var paint = new APaint { AntiAlias = true, Color = track };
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

    // Кільця від 12 години за годинниковою стрілкою: зовнішнє першим
    protected static Bitmap Rings(AColor track, params (double Fraction, AColor Color)[] rings)
    {
        const int size = 240, stroke = 26, gap = 10;
        var bitmap = Bitmap.CreateBitmap(size, size, Bitmap.Config.Argb8888!)!;
        using var canvas = new ACanvas(bitmap);
        using var paint = new APaint { AntiAlias = true, StrokeWidth = stroke };
        paint.SetStyle(APaint.Style.Stroke);
        paint.StrokeCap = APaint.Cap.Round;
        for (var i = 0; i < rings.Length; i++)
        {
            var inset = stroke / 2f + i * (stroke + gap);
            var rect = new ARectF(inset, inset, size - inset, size - inset);
            paint.Color = track;
            canvas.DrawArc(rect, 0, 360, false, paint);
            if (rings[i].Fraction <= 0) continue;
            paint.Color = rings[i].Color;
            canvas.DrawArc(rect, -90, (float)(Math.Clamp(rings[i].Fraction, 0.01, 1) * 360), false, paint);
        }
        return bitmap;
    }

    protected static double ProductiveFraction(WidgetData.Summary? s) =>
        s is { TotalSeconds: > 0 } ? s.ProductiveSeconds / s.TotalSeconds : 0;

    // Яка частка фокусу ще лишилась (для кільця й смужки)
    protected static double FocusLeftFraction()
    {
        if (!FocusState.IsActive || FocusState.UntilUtc is not { } until) return 0;
        var started = FocusState.StartedUtc is { } st && st < until ? st : DateTime.UtcNow;
        var length = (until - started).TotalSeconds;
        return length > 0 ? Math.Clamp((until - DateTime.UtcNow).TotalSeconds / length, 0, 1) : 0;
    }

    protected static string Sleep(WidgetData.Summary? s) =>
        s?.SleepMinutes is { } sleep ? $"{sleep / 60} год {sleep % 60:00}" : "—";

    protected static string Steps() => PhoneSync.StepsToday is { } steps ? steps.ToString("N0") : "—";
}

// Усі віджети застосунку: перемалювати після синхронізації чи зміни фокус-режиму
public static class HomeWidgets
{
    private static readonly HomeWidget[] All =
    {
        new FocusWidget(), new PillWidget(), new RingWidget(), new FocusTimerWidget(), new CoachWidget(), new DayWidget(),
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

// Сьогодні 4×2 (назва класу лишилась від першої версії, щоб уже додані віджети не зникли)
[BroadcastReceiver(Label = "FocusTracker · Сьогодні", Exported = true)]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/focus_widget_info")]
[Register("com.clem97121.focustracker.FocusWidget")]
public class FocusWidget : HomeWidget
{
    protected override int Layout => Resource.Layout.focus_widget;

    protected override void Fill(Context context, RemoteViews views, WidgetData.Summary? s)
    {
        views.SetTextViewText(Resource.Id.widget_total, s == null ? "—" : Short(s.TotalSeconds / 60));
        views.SetTextViewText(Resource.Id.widget_caption, s == null
            ? (WidgetData.Current == null ? "чекає синхронізації" : "ще немає даних")
            : $"активно · {Percent(s)} продуктивно");
        Text(views, Resource.Id.widget_focus, FocusLine());
        Text(views, Resource.Id.widget_limit, s is { LimitName: { } name, LimitLeftMinutes: { } left } && left <= 30
            ? LimitText(name, left) : null);
        views.SetTextViewText(Resource.Id.widget_sleep, Sleep(s));
        views.SetTextViewText(Resource.Id.widget_steps, Steps());
    }
}

// Таблетка 4×1
[BroadcastReceiver(Label = "FocusTracker · Таблетка", Exported = true)]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/focus_widget_pill_info")]
[Register("com.clem97121.focustracker.PillWidget")]
public class PillWidget : HomeWidget
{
    protected override int Layout => Resource.Layout.focus_widget_pill;

    // Лише числа: активний час, залишок фокусу (системний таймер), задачі, найближчий ліміт
    protected override void Fill(Context context, RemoteViews views, WidgetData.Summary? s)
    {
        var minutes = (int)((s?.TotalSeconds ?? 0) / 60);
        views.SetTextViewText(Resource.Id.widget_total, s == null ? "—" : $"{minutes / 60}:{minutes % 60:00}");

        if (FocusState.IsActive && FocusState.UntilUtc is { } until && until > DateTime.UtcNow)
        {
            views.SetChronometer(Resource.Id.widget_timer, SystemClock.ElapsedRealtime() + (long)(until - DateTime.UtcNow).TotalMilliseconds, null, true);
            views.SetChronometerCountDown(Resource.Id.widget_timer, true);
            Show(views, Resource.Id.widget_focus_box, true);
        }
        else
        {
            views.SetChronometer(Resource.Id.widget_timer, SystemClock.ElapsedRealtime(), null, false);
            Show(views, Resource.Id.widget_focus_box, false);
        }

        Show(views, Resource.Id.widget_tasks_box, s is { TasksTotal: > 0 });
        if (s is { TasksTotal: > 0 })
            views.SetTextViewText(Resource.Id.widget_tasks, $"{s.TasksDone}/{s.TasksTotal}");

        var limit = s?.Limits.Where(l => l.LeftMinutes <= 30).OrderBy(l => l.LeftMinutes).FirstOrDefault();
        Show(views, Resource.Id.widget_limit_box, limit != null);
        if (limit != null)
            views.SetTextViewText(Resource.Id.widget_limit, limit.LeftMinutes >= 1 ? $"{(int)limit.LeftMinutes}′" : "0′");
    }
}

// Кільце 2×2: зовнішнє — частка продуктивного, внутрішнє — скільки лишилось фокусу
[BroadcastReceiver(Label = "FocusTracker · Кільце", Exported = true)]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/focus_widget_ring_info")]
[Register("com.clem97121.focustracker.RingWidget")]
public class RingWidget : HomeWidget
{
    protected override int Layout => Resource.Layout.focus_widget_ring;

    protected override void Fill(Context context, RemoteViews views, WidgetData.Summary? s)
    {
        views.SetImageViewBitmap(Resource.Id.widget_ring, Rings(Track, (ProductiveFraction(s), Productive), (FocusLeftFraction(), Accent)));
        views.SetTextViewText(Resource.Id.widget_percent, Percent(s));
        views.SetTextViewText(Resource.Id.widget_ring_sub, FocusState.IsActive && FocusState.UntilUtc is { } until
            ? $"фокус до {until.ToLocalTime():HH:mm}" : "продуктивно");
    }
}

// Фокус-таймер 2×2: системний Chronometer рахує назад сам, без оновлень щосекунди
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
            views.SetChronometer(Resource.Id.widget_timer, SystemClock.ElapsedRealtime() + (long)left.TotalMilliseconds, null, true);
            views.SetChronometerCountDown(Resource.Id.widget_timer, true);
            Show(views, Resource.Id.widget_timer, true);
            Show(views, Resource.Id.widget_total, false);
            views.SetTextViewText(Resource.Id.widget_focus_until, $"до {until.ToLocalTime():HH:mm}");
            Text(views, Resource.Id.widget_focus_reason, string.IsNullOrWhiteSpace(FocusState.Reason) ? null : FocusState.Reason);
            views.SetImageViewBitmap(Resource.Id.widget_bar, Bar(Light, (FocusLeftFraction(), AccentDark), (1 - FocusLeftFraction(), Light)));
        }
        else
        {
            views.SetChronometer(Resource.Id.widget_timer, SystemClock.ElapsedRealtime(), null, false);
            Show(views, Resource.Id.widget_timer, false);
            Text(views, Resource.Id.widget_total, s == null ? "—" : Short(s.TotalSeconds / 60));
            views.SetTextViewText(Resource.Id.widget_focus_until, "вимкнено");
            Text(views, Resource.Id.widget_focus_reason, "активно сьогодні");
            views.SetImageViewBitmap(Resource.Id.widget_bar, Bar(Light, (ProductiveFraction(s), AccentDark), (1 - ProductiveFraction(s), Light)));
        }
    }
}

// План від Коуча 4×3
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
        Text(views, Resource.Id.widget_xp, s == null ? null
            : s.XpToday > 0 ? $"{s.TasksDone} / {s.TasksTotal} · +{s.XpToday} XP" : $"{s.TasksDone} / {s.TasksTotal}");
        Show(views, Resource.Id.widget_no_tasks, tasks.Count == 0);
        for (var i = 0; i < Rows.Length; i++)
        {
            Show(views, Rows[i], i < tasks.Count);
            if (i >= tasks.Count) continue;
            var task = tasks[i];
            views.SetImageViewResource(Boxes[i], task.Done ? Resource.Drawable.focus_widget_task_done : Resource.Drawable.focus_widget_task_open);
            views.SetTextViewText(Texts[i], task.Title);
            views.SetTextColor(Texts[i], task.Done ? AColor.ParseColor("#8C9AB8") : AColor.White);
            views.SetInt(Texts[i], "setPaintFlags", (int)(task.Done ? PaintFlags.StrikeThruText | PaintFlags.AntiAlias : PaintFlags.AntiAlias));
        }
        Text(views, Resource.Id.widget_coach, s?.CoachText is { } text ? $"Коуч: {text}" : null);
    }
}

// День цілком 4×4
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
        views.SetTextViewText(Resource.Id.widget_total, s == null ? "—" : Short(s.TotalSeconds / 60));
        views.SetTextViewText(Resource.Id.widget_caption, s == null ? "" : $"активно · {Percent(s)} продуктивно");
        views.SetImageViewBitmap(Resource.Id.widget_bar, Balance(s));
        views.SetTextViewText(Resource.Id.widget_sleep, Sleep(s));
        views.SetTextViewText(Resource.Id.widget_steps, Steps());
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
