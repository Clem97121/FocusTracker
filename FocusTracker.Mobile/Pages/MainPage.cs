using System.Text.Json;
using FocusTracker.Mobile.Platforms.Android;
using FocusTracker.Mobile.Services;

namespace FocusTracker.Mobile.Pages;

// Стан синхронізації телефону й статистика за сьогодні з усіх пристроїв
public class MainPage : ContentPage
{
    private readonly PhoneAccount _account = new();
    // Ті самі кольори, що й у ПК-застосунку
    private static readonly Color Muted = Color.FromArgb("#A3A0AA");
    private static readonly Color Card = Color.FromArgb("#26252B");
    private static readonly Color Productive = Color.FromArgb("#4CD964");
    private static readonly Color Neutral = Color.FromArgb("#FFD54F");
    private static readonly Color Unproductive = Color.FromArgb("#FF6B6B");

    private readonly Label _status = new() { TextColor = Muted, FontSize = 13 };
    private readonly Button _permission = new() { Text = "Дати доступ до історії використання" };
    private readonly Button _sync = new() { Text = "Синхронізувати зараз" };
    private readonly Button _blocker = new() { Text = "Дозволити згортати програми у фокус-режимі" };
    private readonly Button _health = new() { Text = "Кроки й сон для Коуча (Health Connect)" };
    private readonly Button _location = new();
    private readonly Label _focus = new() { TextColor = Color.FromArgb("#6EA8FE"), FontAttributes = FontAttributes.Bold };
    private readonly Entry _deviceName = new() { Placeholder = "Назва пристрою" };
    private readonly Label _total = new() { FontSize = 28, FontAttributes = FontAttributes.Bold };
    private readonly Label _devices = new() { TextColor = Muted, FontSize = 13 };
    private readonly Grid _balance = new() { HeightRequest = 10, ColumnSpacing = 2 };
    private readonly Label _balanceText = new() { TextColor = Muted, FontSize = 13 };
    private readonly VerticalStackLayout _apps = new() { Spacing = 6 };
    private readonly RefreshView _refresh = new();
    private readonly Button _update = new() { IsVisible = false };
    private readonly Border _focusCard;
    private AppUpdate? _available;

    public MainPage()
    {
        Title = "FocusTracker";
        _focusCard = CardOf(_focus);
        _focusCard.IsVisible = false;
        _deviceName.Text = _account.DeviceName;
        _deviceName.Unfocused += (_, _) => _account.DeviceName = _deviceName.Text;

        _permission.Clicked += (_, _) => UsageCollector.RequestPermission(Platform.CurrentActivity!);
        _health.Clicked += async (_, _) =>
        {
            await DisplayAlertAsync("Кроки й сон",
                "FocusTracker лише читатиме з Health Connect кроки й сон, щоб Коуч їх бачив. Кроки телефон рахує сам, " +
                "годинник не потрібен. Сон з'явиться, лише якщо його записує інша програма (напр. Samsung Health).",
                "Далі");
            if (Preferences.Get("health.asked", false)) HealthData.OpenSettings(Platform.AppContext);
            else HealthData.RequestPermissions(Platform.CurrentActivity!);
            Preferences.Set("health.asked", true);
        };
        _location.Clicked += async (_, _) => await ToggleLocationAsync();
        _sync.Clicked += async (_, _) => await SyncAndLoadAsync();
        _refresh.Command = new Command(async () => await SyncAndLoadAsync());
        _update.Clicked += async (_, _) => await InstallUpdateAsync();
        _blocker.Clicked += async (_, _) =>
        {
            await DisplayAlertAsync("Згортання у фокус-режимі",
                "Увімкніть для FocusTracker «Поверх інших програм». Це потрібно лише для того, щоб під час фокус-режиму " +
                "повертати на робочий стіл із заблокованих програм; нічого поверх інших програм застосунок не показує. " +
                "Без дозволу буде лише нагадування.",
                "Відкрити налаштування");
            FocusGuardService.RequestMinimizePermission(Platform.AppContext);
        };

        ToolbarItems.Add(new ToolbarItem("Коуч", null, async () => await Navigation.PushAsync(new ChatPage())));
        MainActivity.OpenChat += () => MainThread.BeginInvokeOnMainThread(OpenChatIfRequested);
        MainActivity.PermissionsChanged += () => MainThread.BeginInvokeOnMainThread(async () => await SyncAndLoadAsync());

        ToolbarItems.Add(new ToolbarItem("Вийти", null, () =>
        {
            _account.SignOut();
            Application.Current!.Windows[0].Page = new NavigationPage(new LoginPage());
        }));

        _refresh.Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = 16,
                Spacing = 12,
                Children =
                {
                    _update,
                    _focusCard,
                    CardOf(
                        new Label { Text = "Сьогодні на всіх пристроях", TextColor = Muted, FontSize = 13 },
                        _total, _devices, _balance, _balanceText),
                    CardOf(new Label { Text = "Найбільше часу", FontSize = 15, FontAttributes = FontAttributes.Bold }, _apps),
                    CardOf(
                        new Label { Text = "Телефон", FontSize = 15, FontAttributes = FontAttributes.Bold },
                        _status, _permission, _blocker, _health, _location, _sync,
                        new Label { Text = "Назва цього телефону", TextColor = Muted, FontSize = 13 }, _deviceName),
                }
            }
        };
        Content = _refresh;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        SyncWorker.Schedule(Platform.AppContext);
        CoachNotifications.RequestPermission(Platform.CurrentActivity!);
        OpenChatIfRequested();
        _ = CheckUpdateAsync();
        await SyncAndLoadAsync();
    }

    private async Task CheckUpdateAsync()
    {
        try
        {
            _available = await AppUpdater.CheckAsync();
            if (_available == null) return;
            _update.Text = $"Доступна версія {_available.Version} — оновити";
            _update.IsVisible = true;
        }
        catch
        {
            // Без мережі перевіримо наступного разу
        }
    }

    // Завантажити APK з GitHub і відкрити системне встановлення поверх поточної версії
    private async Task InstallUpdateAsync()
    {
        if (_available == null) return;
        var context = Platform.AppContext;
        if (!ApkInstaller.CanInstall(context))
        {
            await DisplayAlertAsync("Оновлення", "Дозвольте FocusTracker встановлювати програми й натисніть «Оновити» ще раз.", "Добре");
            ApkInstaller.RequestInstallPermission(context);
            return;
        }

        _update.IsEnabled = false;
        try
        {
            var path = await AppUpdater.DownloadAsync(_available,
                new Progress<double>(p => _update.Text = $"Завантаження… {p:P0}"));
            await ApkInstaller.InstallAsync(path);
            _update.Text = $"Встановіть версію {_available.Version}";
        }
        catch (Exception ex)
        {
            _update.Text = $"Не вдалося завантажити: {ex.Message}";
        }
        finally
        {
            _update.IsEnabled = true;
        }
    }

    // Відкрили зі сповіщення Коуча — одразу в чат
    private async void OpenChatIfRequested()
    {
        if (!MainActivity.OpenChatRequested) return;
        MainActivity.OpenChatRequested = false;
        if (Navigation.NavigationStack.LastOrDefault() is not ChatPage)
            await Navigation.PushAsync(new ChatPage());
    }

    private async Task SyncAndLoadAsync()
    {
        _sync.IsEnabled = false;
        var hasPermission = UsageCollector.HasPermission(Platform.AppContext);
        _permission.IsVisible = !hasPermission;
        _blocker.IsVisible = !FocusGuardService.CanMinimize(Platform.AppContext);
        _health.IsVisible = HealthData.IsSupported && !HealthData.HasStepsPermission(Platform.AppContext);
        UpdateLocationButton();
        try
        {
            if (hasPermission)
            {
                _status.Text = "Синхронізую…";
                await new PhoneSync().SyncAsync();
            }
            await LoadTodayAsync();
        }
        catch (Exception ex)
        {
            _status.Text = $"Помилка: {ex.Message}";
            _refresh.IsRefreshing = false;
            _sync.IsEnabled = true;
            return;
        }

        _focus.Text = FocusState.IsActive
            ? $"Фокус-режим до {FocusState.UntilUtc!.Value.ToLocalTime():HH:mm}: {string.Join(", ", FocusState.Apps)}"
            : "";
        _focusCard.IsVisible = FocusState.IsActive;
        _status.Text = hasPermission
            ? $"Синхронізовано о {PhoneSync.LastSyncAt:HH:mm}. Далі — автоматично кожні 15 хвилин." + HealthLine() + LocationLine()
            : "Щоб рахувати час на телефоні, дайте FocusTracker доступ до історії використання.";
        _refresh.IsRefreshing = false;
        _sync.IsEnabled = true;
    }

    private void UpdateLocationButton()
    {
        var context = Platform.AppContext;
        _location.Text = !LocationData.Enabled ? "Місця для Коуча (геолокація)"
            : !LocationData.HasForeground(context) ? "Дозволити геолокацію"
            : !LocationData.HasBackground(context) ? "Дозволити геолокацію «Завжди»"
            : "Вимкнути місця для Коуча";
    }

    private async Task ToggleLocationAsync()
    {
        var context = Platform.AppContext;
        var activity = Platform.CurrentActivity!;
        if (!LocationData.Enabled)
        {
            var ok = await DisplayAlertAsync("Місця для Коуча",
                "Раз на 15 хвилин телефон передаватиме одну точку геолокації (за Wi-Fi й мережею, без постійного GPS, " +
                "з точністю ~10 м), щоб Коуч знав, де ви були: вдома, на вулиці, в залі, в магазині. Маршрут не будується, " +
                "точки зберігаються 14 днів у вашій базі Supabase. Назвіть місце в чаті («я вдома», «це мій зал») — " +
                "Коуч його запам'ятає.\n\nПотрібен дозвіл на геолокацію, а щоб працювало із закритим застосунком — " +
                "«Дозволити завжди». Android інколи показуватиме нагадування, що програма бачить геолокацію у фоні — це нормально. " +
                "Вимкнути можна цією ж кнопкою.",
                "Увімкнути", "Скасувати");
            if (!ok) return;
            LocationData.Enabled = true;
            LocationData.RequestPermissions(activity);
        }
        else if (!LocationData.HasForeground(context))
        {
            LocationData.RequestPermissions(activity);
        }
        else if (!LocationData.HasBackground(context))
        {
            await DisplayAlertAsync("Геолокація «Завжди»",
                "На наступному екрані виберіть «Дозволити завжди». Інакше місця передаватимуться лише тоді, коли FocusTracker відкрито.",
                "Далі");
            LocationData.RequestPermissions(activity);
        }
        else
        {
            if (!await DisplayAlertAsync("Місця для Коуча", "Перестати передавати геолокацію? Дозвіл можна потім забрати в налаштуваннях Android.",
                    "Вимкнути", "Скасувати")) return;
            LocationData.Enabled = false;
        }
        UpdateLocationButton();
    }

    private static string LocationLine() =>
        LocationData.Enabled && PhoneSync.LocationStatus is { } status ? $"\nМісця для Коуча: {status}" : "";

    private static string HealthLine()
    {
        if (!HealthData.HasStepsPermission(Platform.AppContext)) return "";
        if (PhoneSync.HealthError is { } error) return $"\nHealth Connect: {error}";
        return PhoneSync.StepsToday is { } steps ? $"\nКроків сьогодні: {steps:N0}" : "";
    }

    private async Task LoadTodayAsync()
    {
        var api = _account.Api();
        var token = await _account.GetAccessTokenAsync();
        var today = DateTime.Today.ToString("yyyy-MM-dd");

        using var devices = await api.SelectAsync("ft_devices", "select=device_id,name", token);
        var names = devices.RootElement.EnumerateArray()
            .ToDictionary(d => d.GetProperty("device_id").GetString()!, d => d.GetProperty("name").GetString()!);

        using var rows = await api.SelectAsync("ft_hourly_usage", $"select=device_id,app_name,total_seconds&date=eq.{today}", token);
        var usage = rows.RootElement.EnumerateArray()
            .Select(r => (Device: r.GetProperty("device_id").GetString()!, App: r.GetProperty("app_name").GetString()!,
                Seconds: r.GetProperty("total_seconds").GetDouble()))
            .ToList();

        var total = TimeSpan.FromSeconds(usage.Sum(u => u.Seconds));
        var byDevice = usage.GroupBy(u => u.Device)
            .Select(g => $"{names.GetValueOrDefault(g.Key, "?")}: {Format(TimeSpan.FromSeconds(g.Sum(u => u.Seconds)))}");
        _total.Text = Format(total);
        _devices.Text = string.Join(" · ", byDevice);

        var top = usage.GroupBy(u => u.App).Select(g => (App: g.Key, Seconds: g.Sum(u => u.Seconds)))
            .OrderByDescending(a => a.Seconds).Take(25).ToList();
        var icons = await LoadIconsAsync(api, token, top.Select(a => a.App));
        var categories = await LoadCategoriesAsync(api, token, usage.Select(u => u.App).Distinct());
        ShowBalance(usage.GroupBy(u => u.App).Select(g => (g.Key, g.Sum(u => u.Seconds))), categories);

        _apps.Children.Clear();
        foreach (var app in top)
        {
            _apps.Children.Add(new Grid
            {
                ColumnSpacing = 10,
                ColumnDefinitions = { new ColumnDefinition(10), new ColumnDefinition(28), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto) },
                Children =
                {
                    new BoxView
                    {
                        WidthRequest = 8, HeightRequest = 8, CornerRadius = 4, VerticalOptions = LayoutOptions.Center,
                        Color = CategoryColor(categories.GetValueOrDefault(app.App)),
                    },
                    new Image
                    {
                        HeightRequest = 24, WidthRequest = 24,
                        Source = icons.TryGetValue(app.App, out var icon) ? ImageSource.FromStream(() => new MemoryStream(icon)) : null,
                    }.Column(1),
                    new Label { Text = app.App, LineBreakMode = LineBreakMode.TailTruncation, VerticalOptions = LayoutOptions.Center }.Column(2),
                    new Label { Text = Format(TimeSpan.FromSeconds(app.Seconds)), TextColor = Muted, VerticalOptions = LayoutOptions.Center }.Column(3),
                }
            });
        }
    }

    private static Border CardOf(params View[] children)
    {
        var stack = new VerticalStackLayout { Spacing = 8 };
        foreach (var child in children) stack.Children.Add(child);
        return new Border
        {
            BackgroundColor = Card,
            StrokeThickness = 0,
            StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 12 },
            Padding = 16,
            Content = stack,
        };
    }

    private static Color CategoryColor(string? category) => category switch
    {
        "Продуктивні" => Productive,
        "Суміжні" => Neutral,
        "Непродуктивні" => Unproductive,
        _ => Muted,
    };

    // Смужка «продуктивно / суміжне / непродуктивно» як на головній ПК
    private void ShowBalance(IEnumerable<(string App, double Seconds)> apps, Dictionary<string, string> categories)
    {
        double p = 0, n = 0, u = 0;
        foreach (var (app, seconds) in apps)
        {
            switch (categories.GetValueOrDefault(app))
            {
                case "Продуктивні": p += seconds; break;
                case "Суміжні": n += seconds; break;
                case "Непродуктивні": u += seconds; break;
            }
        }

        _balance.Children.Clear();
        _balance.ColumnDefinitions.Clear();
        var any = p + n + u > 0;
        var parts = new[] { (p, Productive), (n, Neutral), (u, Unproductive) };
        for (var i = 0; i < parts.Length; i++)
        {
            _balance.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(any ? parts[i].Item1 : 1, GridUnitType.Star)));
            _balance.Add(new BoxView { Color = parts[i].Item2, CornerRadius = 5, Opacity = any ? 1 : 0.25 }, i, 0);
        }
        _balanceText.Text = $"Продуктивно {Format(TimeSpan.FromSeconds(p))} · суміжне {Format(TimeSpan.FromSeconds(n))} · непродуктивно {Format(TimeSpan.FromSeconds(u))}";
    }

    // Категорії зі спільної ft_programs (ті самі, що на ПК); без доступу — без кольорів
    private static async Task<Dictionary<string, string>> LoadCategoriesAsync(SupabaseApi api, string token, IEnumerable<string> apps)
    {
        try
        {
            var names = apps.Select(a => "\"" + a.Replace("\"", "\\\"") + "\"").ToList();
            if (names.Count == 0) return new();
            var filter = Uri.EscapeDataString($"({string.Join(",", names)})");
            using var rows = await api.SelectAsync("ft_programs", $"select=identifier,category&identifier=in.{filter}", token);
            return rows.RootElement.EnumerateArray().ToDictionary(
                r => r.GetProperty("identifier").GetString()!,
                r => r.GetProperty("category").GetString() ?? "");
        }
        catch
        {
            return new();
        }
    }

    // Іконки зі спільної ft_program_icons: і програм телефону, і програм з ПК
    private static async Task<Dictionary<string, byte[]>> LoadIconsAsync(SupabaseApi api, string token, IEnumerable<string> apps)
    {
        var names = apps.Select(a => "\"" + a.Replace("\"", "\\\"") + "\"").ToList();
        if (names.Count == 0) return new();

        var filter = Uri.EscapeDataString($"({string.Join(",", names)})");
        using var rows = await api.SelectAsync("ft_program_icons", $"select=identifier,icon&identifier=in.{filter}", token);
        return rows.RootElement.EnumerateArray().ToDictionary(
            r => r.GetProperty("identifier").GetString()!,
            r => SupabaseApi.FromBytea(r.GetProperty("icon").GetString()!));
    }

    private static string Format(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours} год {t.Minutes} хв" : $"{t.Minutes} хв";
}

internal static class ViewExtensions
{
    public static T Column<T>(this T view, int column) where T : View
    {
        Grid.SetColumn(view, column);
        return view;
    }
}
