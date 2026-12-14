using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Graphics;
using AColor = Android.Graphics.Color;
using APaint = Android.Graphics.Paint;
using ARectF = Android.Graphics.RectF;
using ACanvas = Android.Graphics.Canvas;
using Android.Runtime;
using Android.Widget;
using FocusTracker.Mobile.Services;

namespace FocusTracker.Mobile.Platforms.Android;

// Віджет на домашньому екрані. Малює збережені дані (WidgetData); нові приходять із фоновою синхронізацією
[BroadcastReceiver(Label = "FocusTracker", Exported = true)]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/focus_widget_info")]
[Register("com.clem97121.focustracker.FocusWidget")]
public class FocusWidget : AppWidgetProvider
{
    private static readonly AColor Productive = AColor.ParseColor("#4CD964");
    private static readonly AColor Neutral = AColor.ParseColor("#FFD54F");
    private static readonly AColor Unproductive = AColor.ParseColor("#FF6B6B");
    private static readonly AColor Empty = AColor.ParseColor("#2C2A31");

    public override void OnUpdate(Context? context, AppWidgetManager? manager, int[]? ids)
    {
        if (context == null || manager == null || ids == null) return;
        manager.UpdateAppWidget(ids, Build(context));
    }

    // Перемалювати всі віджети (після синхронізації чи зміни фокус-режиму)
    public static void UpdateAll(Context context)
    {
        try
        {
            var manager = AppWidgetManager.GetInstance(context);
            if (manager == null) return;
            var ids = manager.GetAppWidgetIds(new ComponentName(context, Java.Lang.Class.FromType(typeof(FocusWidget))));
            if (ids == null || ids.Length == 0) return;
            manager.UpdateAppWidget(ids, Build(context));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Widget update: {ex}");
        }
    }

    private static RemoteViews Build(Context context)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.focus_widget);

        // Натиск відкриває застосунок
        var launch = context.PackageManager?.GetLaunchIntentForPackage(context.PackageName!);
        if (launch != null)
        {
            var pending = PendingIntent.GetActivity(context, 0, launch, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            views.SetOnClickPendingIntent(Resource.Id.widget_root, pending);
        }

        var summary = WidgetData.Current;
        // Учорашні дані після півночі не показуємо як сьогоднішні
        if (summary == null || summary.Date != DateTime.Today)
        {
            views.SetTextViewText(Resource.Id.widget_total, "—");
            views.SetTextViewText(Resource.Id.widget_percent, "");
            views.SetTextViewText(Resource.Id.widget_updated, summary == null ? "чекає синхронізації" : "");
            views.SetImageViewBitmap(Resource.Id.widget_bar, Bar(0, 0, 0));
        }
        else
        {
            views.SetTextViewText(Resource.Id.widget_total, Format(summary.TotalSeconds / 60));
            views.SetTextViewText(Resource.Id.widget_percent,
                summary.TotalSeconds > 0 ? $"{Math.Round(summary.ProductiveSeconds * 100 / summary.TotalSeconds)}%" : "");
            views.SetTextViewText(Resource.Id.widget_updated, summary.UpdatedAt.ToString("HH:mm"));
            views.SetImageViewBitmap(Resource.Id.widget_bar,
                Bar(summary.ProductiveSeconds, summary.NeutralSeconds, summary.UnproductiveSeconds));
        }

        if (FocusState.IsActive && FocusState.UntilUtc is { } until)
        {
            views.SetTextViewText(Resource.Id.widget_focus, $"Фокус до {until.ToLocalTime():HH:mm}");
            views.SetViewVisibility(Resource.Id.widget_focus, global::Android.Views.ViewStates.Visible);
        }
        else
        {
            views.SetViewVisibility(Resource.Id.widget_focus, global::Android.Views.ViewStates.Gone);
        }

        if (summary is { LimitName: { } name, LimitLeftMinutes: { } left } && summary.Date == DateTime.Today)
        {
            var minutes = (int)Math.Floor(left);
            views.SetTextViewText(Resource.Id.widget_limit, minutes > 0 ? $"Ліміт {name}: залишилось {Format(minutes)}" : $"Ліміт {name} вичерпано");
            views.SetTextColor(Resource.Id.widget_limit, minutes > 10 ? AColor.White : Unproductive);
            views.SetViewVisibility(Resource.Id.widget_limit, global::Android.Views.ViewStates.Visible);
        }
        else
        {
            views.SetViewVisibility(Resource.Id.widget_limit, global::Android.Views.ViewStates.Gone);
        }

        return views;
    }

    // Смужка «продуктивно / суміжне / непродуктивно»; RemoteViews не вміє змінювати ваги, тож малюємо картинкою
    private static Bitmap Bar(double p, double n, double u)
    {
        const int width = 600, height = 12;
        var bitmap = Bitmap.CreateBitmap(width, height, Bitmap.Config.Argb8888!)!;
        using var canvas = new ACanvas(bitmap);
        using var clip = new global::Android.Graphics.Path();
        clip.AddRoundRect(new ARectF(0, 0, width, height), height / 2f, height / 2f, global::Android.Graphics.Path.Direction.Cw!);
        canvas.ClipPath(clip);

        using var paint = new APaint { AntiAlias = true };
        var total = p + n + u;
        if (total <= 0)
        {
            paint.Color = Empty;
            canvas.DrawRect(0, 0, width, height, paint);
            return bitmap;
        }

        float x = 0;
        foreach (var (value, color) in new[] { (p, Productive), (n, Neutral), (u, Unproductive) })
        {
            var w = (float)(value / total * width);
            if (w <= 0) continue;
            paint.Color = color;
            canvas.DrawRect(x, 0, x + w, height, paint);
            x += w;
        }
        return bitmap;
    }

    private static string Format(double minutes)
    {
        var m = (int)Math.Round(Math.Max(minutes, 0));
        return m >= 60 ? $"{m / 60} год {m % 60:00} хв" : $"{m} хв";
    }
}
