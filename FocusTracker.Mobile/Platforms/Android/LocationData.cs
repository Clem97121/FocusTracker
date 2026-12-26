using Android;
using Android.Content;
using Android.Content.PM;
using Android.Locations;
using Location = Android.Locations.Location;
using Android.OS;
using Android.Runtime;
using Java.Util.Concurrent;

namespace FocusTracker.Mobile.Platforms.Android;

public record LocationPoint(DateTime AtUtc, double Lat, double Lng, int AccuracyM, string? Address);

// Місця для Коуча (вмикається вручну, за замовчуванням вимкнено). Без постійного GPS:
// раз на 15 хвилин, разом із фоновою синхронізацією, беремо одну точку — спершу останню відому
// (її вже визначила система для інших програм, це нічого не коштує), інакше одне визначення
// за Wi-Fi й мережею (fused/network, без увімкнення GPS). Координати округлюються до ~10 м.
// Що це за місце (дім, зал, магазин), вирішує Коуч на сервері; маршрут на мапі не будується.
public static class LocationData
{
    private const int ForegroundRequestCode = 4251;
    private const int BackgroundRequestCode = 4252;
    // Довше чекати фікс у фоновій синхронізації не варто
    private static readonly TimeSpan FixTimeout = TimeSpan.FromSeconds(20);
    // Остання відома точка, свіжіша за це, підходить без нового визначення
    private static readonly TimeSpan FreshEnough = TimeSpan.FromMinutes(10);
    // Точність гірша за це (напр. лише за вежами мобільного зв'язку) — не відрізнить дім від магазину
    private const float WorstAccuracyM = 300;

    public static bool Enabled
    {
        get => Preferences.Get("location.enabled", false);
        set => Preferences.Set("location.enabled", value);
    }

    public static bool HasForeground(Context context) =>
        context.CheckSelfPermission(Manifest.Permission.AccessFineLocation) == Permission.Granted
        || context.CheckSelfPermission(Manifest.Permission.AccessCoarseLocation) == Permission.Granted;

    // «Дозволити завжди»: без нього фонова синхронізація (коли застосунок закрито) місця не бачить
    public static bool HasBackground(Context context) =>
        Build.VERSION.SdkInt < BuildVersionCodes.Q
            ? HasForeground(context)
            : context.CheckSelfPermission(Manifest.Permission.AccessBackgroundLocation) == Permission.Granted;

    // Крок 1: системний запит «під час використання». Крок 2 (після нього): «Дозволити завжди» —
    // на Android 11+ система відкриває для цього сторінку налаштувань.
    public static void RequestPermissions(global::Android.App.Activity activity)
    {
        if (!HasForeground(activity))
        {
            activity.RequestPermissions(
                [Manifest.Permission.AccessFineLocation, Manifest.Permission.AccessCoarseLocation], ForegroundRequestCode);
            return;
        }
        if (!HasBackground(activity) && Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            activity.RequestPermissions([Manifest.Permission.AccessBackgroundLocation], BackgroundRequestCode);
    }

    // Одна точка зараз або null (немає дозволу, геолокацію вимкнено, точність погана)
    public static async Task<LocationPoint?> SampleAsync(Context context)
    {
        if (!Enabled || !HasForeground(context)) return null;
        var manager = (LocationManager?)context.GetSystemService(Context.LocationService);
        if (manager == null) return null;
        if (Build.VERSION.SdkInt >= BuildVersionCodes.P && !manager.IsLocationEnabled) return null;

        var best = Freshest(manager);
        if (best == null && Build.VERSION.SdkInt >= BuildVersionCodes.R)
        {
            var provider = Build.VERSION.SdkInt >= BuildVersionCodes.S && manager.HasProvider(LocationManager.FusedProvider)
                ? LocationManager.FusedProvider
                : manager.IsProviderEnabled(LocationManager.NetworkProvider) ? LocationManager.NetworkProvider : null;
            if (provider != null) best = await CurrentAsync(manager, provider);
        }

        if (best == null || (best.HasAccuracy && best.Accuracy > WorstAccuracyM)) return null;
        return new LocationPoint(
            DateTimeOffset.FromUnixTimeMilliseconds(best.Time).UtcDateTime,
            Math.Round(best.Latitude, 4),
            Math.Round(best.Longitude, 4),
            best.HasAccuracy ? (int)Math.Round(best.Accuracy) : 0,
            await AddressAsync(context, best.Latitude, best.Longitude));
    }

    // Приблизна адреса системним геокодером телефона (безкоштовно, без ключа): «вулиця будинок, район, місто».
    // Хмарні сервіси карт відмовляють серверу Коуча (403), тому адресу визначає телефон. null — якщо не вдалося.
    private static async Task<string?> AddressAsync(Context context, double lat, double lng)
    {
        if (!Geocoder.IsPresent) return null;
        try
        {
            var work = Task.Run(() =>
            {
#pragma warning disable CA1422 // синхронний варіант є на всіх версіях; ми й так у фоновому потоці
                var list = new Geocoder(context, new Java.Util.Locale("uk")).GetFromLocation(lat, lng, 1);
#pragma warning restore CA1422
                var a = list?.FirstOrDefault();
                if (a == null) return null;
                var street = string.Join(" ", new[] { a.Thoroughfare, a.SubThoroughfare }.Where(x => !string.IsNullOrWhiteSpace(x)));
                var parts = new[] { street, a.SubLocality, a.Locality }.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                return parts.Count > 0 ? string.Join(", ", parts) : a.GetAddressLine(0);
            });
            var finished = await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(10)));
            return finished == work ? await work : null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Geocoder: {ex}");
            return null;
        }
    }

    private static Location? Freshest(LocationManager manager)
    {
        Location? best = null;
        foreach (var provider in manager.GetProviders(true))
        {
            Location? location;
            try
            {
                location = manager.GetLastKnownLocation(provider);
            }
            catch (Java.Lang.SecurityException)
            {
                continue;
            }
            if (location == null) continue;
            var age = DateTime.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(location.Time).UtcDateTime;
            if (age > FreshEnough) continue;
            if (best == null || location.Accuracy < best.Accuracy) best = location;
        }
        return best;
    }

    private static async Task<Location?> CurrentAsync(LocationManager manager, string provider)
    {
        var result = new TaskCompletionSource<Location?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancel = new CancellationSignal();
        try
        {
            manager.GetCurrentLocation(provider, cancel, Executors.NewSingleThreadExecutor()!, new Consumer(result));
        }
        catch (Java.Lang.SecurityException)
        {
            return null;
        }
        var finished = await Task.WhenAny(result.Task, Task.Delay(FixTimeout));
        if (finished != result.Task)
        {
            cancel.Cancel();
            return null;
        }
        return await result.Task;
    }

    private sealed class Consumer(TaskCompletionSource<Location?> result) : Java.Lang.Object, Java.Util.Functions.IConsumer
    {
        public void Accept(Java.Lang.Object? value) => result.TrySetResult(value?.JavaCast<Location>());
    }
}
