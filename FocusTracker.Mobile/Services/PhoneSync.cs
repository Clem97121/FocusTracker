using FocusTracker.Mobile.Platforms.Android;

namespace FocusTracker.Mobile.Services;

// Відправляє статистику телефону в ті самі таблиці, що й ПК: телефон — ще один пристрій
public class PhoneSync
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly PhoneAccount _account = new();

    public static DateTime? LastSyncAt
    {
        get => Preferences.ContainsKey("sync.last") ? Preferences.Get("sync.last", DateTime.MinValue) : null;
        private set => Preferences.Set("sync.last", value ?? DateTime.MinValue);
    }

    public static string? LastError
    {
        get => Preferences.Get("sync.error", null as string);
        private set => Preferences.Set("sync.error", value);
    }

    public async Task<int> SyncAsync()
    {
        await Gate.WaitAsync();
        try
        {
            var context = global::Android.App.Application.Context;
            if (!_account.IsConfigured)
                throw new SupabaseException("Спершу увійдіть.");
            if (!UsageCollector.HasPermission(context))
            {
                // Без доступу до історії фокус-режим на телефоні не працює — під час фокусу Коуч має знати
                await ReportDisabledBlockerAsync(_account.Api(), await _account.GetAccessTokenAsync(), _account.DeviceId, context);
                throw new SupabaseException("Немає доступу до історії використання.");
            }

            // Абсолютні значення за вчора й сьогодні: повторна відправка нічого не подвоює
            var now = DateTime.Now;
            var snapshot = UsageCollector.Collect(context, DateTime.Today.AddDays(-1), now);

            var api = _account.Api();
            var token = await _account.GetAccessTokenAsync();
            var device = _account.DeviceId;
            var updatedAt = DateTime.UtcNow;

            await api.UpsertAsync("ft_devices", "device_id",
                new[] { new { device_id = device, name = _account.DeviceName, last_seen_at = updatedAt } }, token);

            if (snapshot.Hours.Count > 0)
            {
                await api.UpsertAsync("ft_hourly_usage", "device_id,app_name,date,hour", snapshot.Hours.Select(h => new
                {
                    device_id = device,
                    app_name = h.App,
                    date = h.Date.ToString("yyyy-MM-dd"),
                    hour = h.Hour,
                    total_seconds = h.Seconds,
                    // На телефоні програма на екрані — це завжди активне використання
                    active_seconds = h.Seconds,
                    updated_at = updatedAt,
                }).ToList(), token);
            }

            if (snapshot.Minutes.Count > 0)
            {
                await api.UpsertAsync("ft_activity", "device_id,date", snapshot.Minutes.Select(m => new
                {
                    device_id = device,
                    date = m.Key.ToString("yyyy-MM-dd"),
                    minutes = SupabaseApi.ToBytea(m.Value),
                    updated_at = updatedAt,
                }).ToList(), token);
            }

            await api.UpsertAsync("ft_presence", "device_id", new[]
            {
                new
                {
                    device_id = device,
                    name = _account.DeviceName,
                    last_input_at = snapshot.LastActivityUtc,
                    foreground_app = snapshot.ForegroundApp,
                    updated_at = updatedAt,
                }
            }, token);

            // Дані вже лежать під стабільним ідентифікатором — старий запис телефону більше не потрібен
            if (_account.PreviousDeviceId is { } previous)
            {
                await api.DeleteAsync("ft_presence", $"device_id=eq.{previous}", token);
                await api.DeleteAsync("ft_devices", $"device_id=eq.{previous}", token);
                _account.ForgetPreviousDeviceId();
            }

            await SyncHealthAsync(api, token, device, context);
            await SyncLocationAsync(api, token, device, context);
            await FocusState.RefreshAsync(_account);
            await RefreshWidgetAsync(api, token, context);
            await ReportDisabledBlockerAsync(api, token, device, context);
            await UploadIconsAsync(api, token, snapshot, context);
            await PushService.UploadTokenAsync(api, token, device);

            // Нові втручання Коуча — сповіщеннями (поки без push, разом із синхронізацією)
            try
            {
                await CoachNotifications.CheckAsync(context, device);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Coach notifications: {ex}");
            }

            LastSyncAt = now;
            LastError = null;
            return snapshot.Hours.Count;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            throw;
        }
        finally
        {
            Gate.Release();
        }
    }

    // Віджет на домашньому екрані: помилка тут не зупиняє решту синхронізації
    private static async Task RefreshWidgetAsync(SupabaseApi api, string token, global::Android.Content.Context context)
    {
        try
        {
            await WidgetData.RefreshAsync(api, token);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Widget: {ex}");
        }
        HomeWidgets.UpdateAll(context);
    }

    public static long? StepsToday =>
        Preferences.Get("health.steps_date", "") == DateTime.Today.ToString("yyyy-MM-dd") ? Preferences.Get("health.steps", 0L) : null;

    public static string? HealthError
    {
        get => Preferences.Get("health.error", null as string);
        private set => Preferences.Set("health.error", value);
    }

    // Кроки й сон із Health Connect — для Коуча. Помилка тут не зупиняє решту синхронізації:
    // напр. Android 14 не дає читати у фоні, тоді дані підуть, коли застосунок відкриють.
    private static async Task SyncHealthAsync(SupabaseApi api, string token, Guid device, global::Android.Content.Context context)
    {
        if (!HealthData.HasStepsPermission(context) && !HealthData.HasSleepPermission(context)) return;
        try
        {
            var updatedAt = DateTime.UtcNow;
            var today = DateOnly.FromDateTime(DateTime.Today);
            var steps = await HealthData.ReadStepsAsync(context, today.AddDays(-6), today);
            if (steps.Count > 0)
            {
                await api.UpsertAsync("ft_health_steps", "device_id,date", steps.Select(s => new
                {
                    device_id = device,
                    date = s.Date.ToString("yyyy-MM-dd"),
                    steps = s.Steps,
                    updated_at = updatedAt,
                }).ToList(), token);
                var todaySteps = steps.FirstOrDefault(s => s.Date == today)?.Steps ?? 0;
                Preferences.Set("health.steps", todaySteps);
                Preferences.Set("health.steps_date", today.ToString("yyyy-MM-dd"));
            }

            var sleep = await HealthData.ReadSleepAsync(context, updatedAt.AddDays(-4), updatedAt);
            if (sleep.Count > 0)
            {
                await api.UpsertAsync("ft_health_sleep", "device_id,start_at", sleep.Select(s => new
                {
                    device_id = device,
                    start_at = s.StartUtc,
                    end_at = s.EndUtc,
                    asleep_minutes = s.AsleepMinutes,
                    source = s.Source,
                    title = s.Title,
                    updated_at = updatedAt,
                }).ToList(), token);
            }
            HealthError = null;
        }
        catch (Exception ex)
        {
            HealthError = ex.Message;
            System.Diagnostics.Debug.WriteLine($"Health Connect: {ex}");
        }
    }

    public static string? LocationStatus
    {
        get => Preferences.Get("location.status", null as string);
        private set => Preferences.Set("location.status", value);
    }

    // Одна точка геолокації на синхронізацію — для Коуча («де я сьогодні був»). Лише якщо користувач увімкнув.
    // Помилка не зупиняє решту синхронізації.
    private static async Task SyncLocationAsync(SupabaseApi api, string token, Guid device, global::Android.Content.Context context)
    {
        if (!LocationData.Enabled) return;
        try
        {
            var point = await LocationData.SampleAsync(context);
            if (point == null)
            {
                LocationStatus = "місце не визначено (вимкнена геолокація чи немає дозволу)";
                return;
            }
            await api.UpsertAsync("ft_location_points", "device_id,at", new[]
            {
                new
                {
                    device_id = device,
                    at = point.AtUtc,
                    lat = point.Lat,
                    lng = point.Lng,
                    accuracy_m = point.AccuracyM,
                    address = point.Address,
                }
            }, token, ignoreDuplicates: true);
            LocationStatus = $"місце передано о {point.AtUtc.ToLocalTime():HH:mm}";
        }
        catch (Exception ex)
        {
            LocationStatus = $"помилка: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"Location: {ex}");
        }
    }

    // Іконки програм телефону — у спільну ft_program_icons, лише ті, яких там ще немає.
    // ПК забирає звідти іконки програм, яких у нього немає.
    private static async Task UploadIconsAsync(SupabaseApi api, string token, UsageSnapshot snapshot, global::Android.Content.Context context)
    {
        if (snapshot.Packages.Count == 0) return;

        using var existing = await api.SelectAsync("ft_program_icons", "select=identifier", token);
        var known = existing.RootElement.EnumerateArray()
            .Select(e => e.GetProperty("identifier").GetString())
            .ToHashSet();

        var icons = snapshot.Packages
            .Where(p => !known.Contains(p.Key))
            .Select(p => (Identifier: p.Key, Icon: UsageCollector.IconPng(context, p.Value)))
            .Where(i => i.Icon != null)
            .Select(i => new { identifier = i.Identifier, icon = SupabaseApi.ToBytea(i.Icon!) })
            .ToList();
        if (icons.Count > 0)
            await api.UpsertAsync("ft_program_icons", "identifier", icons, token, ignoreDuplicates: true);
    }

    // Під час фокус-режиму забрали дозвіл, без якого телефон не блокує програми (доступ до історії
    // використання, або «Поверх інших програм», якщо його вже давали) — Коуч дізнається одразу (раз на кожен фокус)
    private static async Task ReportDisabledBlockerAsync(SupabaseApi api, string token, Guid device, global::Android.Content.Context context)
    {
        var canMinimize = FocusGuardService.CanMinimize(context);
        if (canMinimize) Preferences.Set("focus.minimize_granted", true);
        if (!FocusState.IsActive) return;

        string? what = !UsageCollector.HasPermission(context)
            ? "доступ до історії використання"
            : !canMinimize && Preferences.Get("focus.minimize_granted", false)
                ? "дозвіл «Поверх інших програм» (згортання заблокованих програм)"
                : null;
        if (what == null) return;

        var key = FocusState.UntilUtc!.Value.Ticks;
        if (Preferences.Get("focus.blocker_off_reported", 0L) == key) return;

        await api.InsertAsync("ft_assistant_messages", new
        {
            role = "user",
            kind = "event",
            text = $"На телефоні під час фокус-режиму забрано {what} у FocusTracker: заблоковані програми там знову відкриваються.",
            device_id = device,
            status = "pending",
        }, token);
        Preferences.Set("focus.blocker_off_reported", key);
    }
}
