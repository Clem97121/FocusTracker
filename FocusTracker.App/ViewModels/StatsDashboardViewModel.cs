using FocusTracker.App.Helpers;
using FocusTracker.App.Services;
using FocusTracker.Data;
using FocusTracker.Data.Cloud;
using FocusTracker.Data.Services;
using FocusTracker.Domain;
using FocusTracker.Domain.Interfaces;
using FocusTracker.Domain.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace FocusTracker.App.ViewModels
{
    public enum StatsPeriod { Day, Week, Month }

    public record StatTile(string Title, string Value, string Sub, Brush SubBrush);
    public record TipLine(string Title, string Value, Brush Dot);
    public record TimelineCell(Brush Fill, double Opacity, string Header, IReadOnlyList<TipLine> Lines, int Hour, bool Selected);
    public record TimelineLane(string Name, IReadOnlyList<TimelineCell> Cells);
    public record StackBar(string Label, string Top, double ProdHeight, double NeuHeight, double UnprodHeight,
        string Header, IReadOnlyList<TipLine> Lines, int Hour, bool Highlight, bool Selected);
    public record BarRow(string Title, ImageSource? Icon, string Value, GridLength Fill, GridLength Rest, Brush Brush);
    public record ChangeRow(string Title, ImageSource? Icon, string Delta, Brush Brush);

    // Сторінка «Статистика»: день (плитки, стрічка пристроїв, години) або тиждень/місяць (дні, тренди, зміни)
    public class StatsDashboardViewModel : INotifyPropertyChanged
    {
        private const string Productive = "Продуктивні";
        private const string Neutral = "Суміжні";
        private const string Unproductive = "Непродуктивні";
        private const double BarArea = 150;

        private static readonly CultureInfo Uk = new("uk-UA");

        private readonly IDbContextFactory<FocusTrackerDbContext> _dbFactory = App.Services.GetRequiredService<IDbContextFactory<FocusTrackerDbContext>>();
        private readonly IAppUsageStatService _usage = App.Services.GetRequiredService<IAppUsageStatService>();
        private readonly ComputerTimeService _computerTime = App.Services.GetRequiredService<ComputerTimeService>();
        private readonly StatsScope _scope = App.Services.GetRequiredService<StatsScope>();
        private readonly SettingsStore _settings = App.Services.GetRequiredService<SettingsStore>();

        private int _loadVersion;

        public StatsDashboardViewModel()
        {
            PrevCommand = new RelayCommand(_ => Shift(-1));
            NextCommand = new RelayCommand(_ => Shift(1));
            TodayCommand = new RelayCommand(_ => { _anchor = DateTime.Today; Reload(); });
            LoadDevices();
            Reload();
        }

        public ICommand PrevCommand { get; }
        public ICommand NextCommand { get; }
        public ICommand TodayCommand { get; }

        // ---------- Період і дата ----------

        private StatsPeriod _period = StatsPeriod.Day;
        public bool IsDay { get => _period == StatsPeriod.Day; set { if (value) SetPeriod(StatsPeriod.Day); } }
        public bool IsWeek { get => _period == StatsPeriod.Week; set { if (value) SetPeriod(StatsPeriod.Week); } }
        public bool IsMonth { get => _period == StatsPeriod.Month; set { if (value) SetPeriod(StatsPeriod.Month); } }
        public bool IsRange => _period != StatsPeriod.Day;

        private void SetPeriod(StatsPeriod period)
        {
            if (_period == period) return;
            _period = period;
            OnPropertyChanged(nameof(IsDay));
            OnPropertyChanged(nameof(IsWeek));
            OnPropertyChanged(nameof(IsMonth));
            OnPropertyChanged(nameof(IsRange));
            Reload();
        }

        private DateTime _anchor = DateTime.Today;

        private (DateTime From, DateTime To) Range()
        {
            var day = _anchor.Date;
            return _period switch
            {
                StatsPeriod.Week => (day.AddDays(-(((int)day.DayOfWeek + 6) % 7)), day.AddDays(-(((int)day.DayOfWeek + 6) % 7) + 6)),
                StatsPeriod.Month => (new DateTime(day.Year, day.Month, 1), new DateTime(day.Year, day.Month, 1).AddMonths(1).AddDays(-1)),
                _ => (day, day)
            };
        }

        private void Shift(int direction)
        {
            _anchor = _period switch
            {
                StatsPeriod.Week => _anchor.AddDays(7 * direction),
                StatsPeriod.Month => _anchor.AddMonths(direction),
                _ => _anchor.AddDays(direction)
            };
            if (_anchor > DateTime.Today) _anchor = DateTime.Today;
            Reload();
        }

        public bool CanGoNext => Range().To < DateTime.Today;

        private string _periodTitle = string.Empty;
        public string PeriodTitle { get => _periodTitle; private set { _periodTitle = value; OnPropertyChanged(); } }

        private string PeriodName(DateTime from, DateTime to) => _period switch
        {
            StatsPeriod.Week => $"{from.ToString("d MMM", Uk)} – {to.ToString("d MMM", Uk)}",
            StatsPeriod.Month => Uk.TextInfo.ToTitleCase(from.ToString("MMMM yyyy", Uk)),
            _ => from == DateTime.Today ? "Сьогодні, " + from.ToString("d MMMM", Uk)
                : from == DateTime.Today.AddDays(-1) ? "Вчора, " + from.ToString("d MMMM", Uk)
                : Uk.TextInfo.ToTitleCase(from.ToString("dddd", Uk)) + ", " + from.ToString("d MMMM", Uk)
        };

        // ---------- Пристрої ----------

        public ObservableCollection<PeriodStatsViewModel.DeviceOption> Devices { get; } = new();
        public bool HasRemoteDevices => Devices.Count > 2;

        private PeriodStatsViewModel.DeviceOption? _selectedDevice;
        public PeriodStatsViewModel.DeviceOption? SelectedDevice
        {
            get => _selectedDevice;
            set
            {
                if (value == null || _selectedDevice == value) return;
                _selectedDevice = value;
                OnPropertyChanged();
                switch (value.Kind)
                {
                    case StatsScopeKind.ThisDevice: _scope.SetThisDevice(); break;
                    case StatsScopeKind.RemoteDevice: _scope.SetRemoteDevice(value.DeviceId); break;
                    default: _scope.SetAllDevices(); break;
                }
                Reload();
            }
        }

        private async void LoadDevices()
        {
            try
            {
                var remote = await App.Services.GetRequiredService<CloudSyncService>().GetRemoteDevicesAsync();
                Devices.Add(new("Усі пристрої", StatsScopeKind.AllDevices, Guid.Empty));
                Devices.Add(new($"Цей пристрій ({_settings.Current.DeviceName})", StatsScopeKind.ThisDevice, Guid.Empty));
                foreach (var device in remote)
                    Devices.Add(new(device.Name, StatsScopeKind.RemoteDevice, device.DeviceId));
                _selectedDevice = Devices.FirstOrDefault(d => d.Kind == _scope.Kind
                        && (d.Kind != StatsScopeKind.RemoteDevice || d.DeviceId == _scope.RemoteDeviceId))
                    ?? Devices[0];
                OnPropertyChanged(nameof(SelectedDevice));
                OnPropertyChanged(nameof(HasRemoteDevices));
            }
            catch
            {
            }
        }

        // ---------- Дані для розмітки ----------

        public ObservableCollection<StatTile> Tiles { get; } = new();
        public ObservableCollection<TimelineLane> Lanes { get; } = new();
        public ObservableCollection<StackBar> Bars { get; } = new();
        public ObservableCollection<BarRow> Apps { get; } = new();
        public ObservableCollection<BarRow> DeviceRows { get; } = new();
        public ObservableCollection<ChangeRow> Changes { get; } = new();

        private string _barsTitle = string.Empty;
        public string BarsTitle { get => _barsTitle; private set { _barsTitle = value; OnPropertyChanged(); } }

        private string _balanceText = string.Empty;
        public string BalanceText { get => _balanceText; private set { _balanceText = value; OnPropertyChanged(); } }

        public bool HasDeviceRows => DeviceRows.Count > 1;
        public bool HasChanges => Changes.Count > 0;
        public bool ShowLanes => IsDay && Lanes.Count > 0;

        private bool _isEmpty;
        public bool IsEmpty { get => _isEmpty; private set { _isEmpty = value; OnPropertyChanged(); } }

        private async void Reload()
        {
            var version = ++_loadVersion;
            var (from, to) = Range();
            PeriodTitle = PeriodName(from, to);
            OnPropertyChanged(nameof(CanGoNext));

            try
            {
                var data = await Task.Run(() => LoadAsync(from, to));
                if (version != _loadVersion) return;
                _selectedHour = -1;
                _last = data;
                _lastBody = null;
                Apply(data);

                // Сон і кроки з хмари — окремо, щоб сторінка не чекала мережу
                var body = await Task.Run(() => LoadBodyAsync(from, to));
                if (version != _loadVersion || body == null) return;
                _lastBody = body;
                ApplyBody(data, body);
            }
            catch (Exception ex)
            {
                if (version != _loadVersion) return;
                Clear();
                IsEmpty = true;
                BalanceText = "Не вдалося завантажити статистику: " + ex.Message;
            }
        }

        // ---------- Завантаження ----------

        private sealed class ProgramInfo
        {
            public string Title = string.Empty;
            public string Category = string.Empty;
            public byte[]? Icon;
        }

        private sealed class HourRow
        {
            public string Device = string.Empty;
            public string App = string.Empty;
            public DateTime Date;
            public int Hour;
            public double Minutes;
        }

        private sealed class Loaded
        {
            public DateTime From, To;
            public Dictionary<string, ProgramInfo> Programs = new();
            public HashSet<string> Excluded = new();
            public List<HourRow> Hours = new();               // лише для дня
            public List<(DateTime Date, string App, double Minutes)> Daily = new();
            public List<(DateTime Date, string App, double Minutes)> PrevDaily = new();
            public TimeSpan ScreenTime, PrevScreenTime;
            public int Streak;
        }

        private async Task<Loaded> LoadAsync(DateTime from, DateTime to)
        {
            var result = new Loaded { From = from, To = to };

            await using (var db = await _dbFactory.CreateDbContextAsync())
            {
                var programs = await db.TrackedPrograms.AsNoTracking()
                    .Select(p => new { p.Identifier, p.Name, p.DisplayName, p.Category, p.IconBytes, p.IsTracked, p.IsHidden })
                    .ToListAsync();
                foreach (var p in programs)
                {
                    // Приховані й невідстежувані (службові процеси) у статистику не потрапляють
                    if (!p.IsTracked || p.IsHidden)
                    {
                        result.Excluded.Add(p.Identifier);
                        continue;
                    }
                    result.Programs[p.Identifier] = new ProgramInfo
                    {
                        Title = string.IsNullOrWhiteSpace(p.DisplayName) ? p.Name : p.DisplayName!,
                        Category = p.Category,
                        Icon = p.IconBytes
                    };
                }

                if (_period == StatsPeriod.Day)
                {
                    var thisDevice = _settings.Current.DeviceName;
                    if (_scope.IncludesLocal)
                    {
                        var local = await db.HourlyAppUsageLogs.AsNoTracking()
                            .Where(h => h.Date == from)
                            .Select(h => new { h.AppName, h.Hour, h.TotalTime })
                            .ToListAsync();
                        result.Hours.AddRange(local.Select(h => new HourRow
                        {
                            Device = string.IsNullOrWhiteSpace(thisDevice) ? "Цей ПК" : thisDevice,
                            App = h.AppName, Date = from, Hour = h.Hour, Minutes = h.TotalTime.TotalMinutes
                        }));
                    }

                    if (_scope.Kind != StatsScopeKind.ThisDevice)
                    {
                        var names = await db.RemoteDevices.AsNoTracking().ToDictionaryAsync(d => d.DeviceId, d => d.Name);
                        var remote = db.RemoteHourlyUsages.AsNoTracking().Where(h => h.Date == from);
                        if (_scope.Kind == StatsScopeKind.RemoteDevice)
                            remote = remote.Where(h => h.DeviceId == _scope.RemoteDeviceId);
                        var rows = await remote.Select(h => new { h.DeviceId, h.AppName, h.Hour, h.TotalTime }).ToListAsync();
                        result.Hours.AddRange(rows.Select(h => new HourRow
                        {
                            Device = names.TryGetValue(h.DeviceId, out var n) ? n : "Інший пристрій",
                            App = h.AppName, Date = from, Hour = h.Hour, Minutes = h.TotalTime.TotalMinutes
                        }));
                    }
                }
            }

            var length = (to - from).Days + 1;
            var prevFrom = _period == StatsPeriod.Month ? from.AddMonths(-1) : from.AddDays(-length);
            var prevTo = from.AddDays(-1);

            result.Daily = (await _usage.GetStatsInRangeAsync(from, to))
                .Select(s => (s.Date.Date, s.AppName, s.TotalTime.TotalMinutes)).ToList();
            result.PrevDaily = (await _usage.GetStatsInRangeAsync(prevFrom, prevTo))
                .Select(s => (s.Date.Date, s.AppName, s.TotalTime.TotalMinutes)).ToList();
            result.ScreenTime = await _computerTime.GetComputerTimeAsync(from, to);
            result.PrevScreenTime = await _computerTime.GetComputerTimeAsync(prevFrom, prevTo);

            if (_period != StatsPeriod.Day)
            {
                // Серія: скільки днів поспіль (до кінця періоду) продуктивного більше, ніж непродуктивного
                var end = to > DateTime.Today ? DateTime.Today : to;
                var history = (await _usage.GetStatsInRangeAsync(end.AddDays(-90), end))
                    .GroupBy(s => s.Date.Date)
                    .ToDictionary(g => g.Key, g => Split(result.Programs, g.Select(s => (s.AppName, s.TotalTime.TotalMinutes))));
                for (var day = end; day >= end.AddDays(-90); day = day.AddDays(-1))
                {
                    if (!history.TryGetValue(day, out var split) || split.Prod <= split.Unprod)
                    {
                        // Сьогоднішній день ще не закінчився — він серію не обриває
                        if (day == DateTime.Today && result.Streak == 0) continue;
                        break;
                    }
                    result.Streak++;
                }
            }

            // Програми без локального запису (бачили лише на іншому пристрої) — показуємо під своєю назвою, без категорії
            result.Hours.RemoveAll(h => result.Excluded.Contains(h.App));
            result.Daily.RemoveAll(d => result.Excluded.Contains(d.App));
            result.PrevDaily.RemoveAll(d => result.Excluded.Contains(d.App));
            foreach (var app in result.Hours.Select(h => h.App).Concat(result.Daily.Select(d => d.App)).Concat(result.PrevDaily.Select(d => d.App)))
            {
                if (!result.Programs.ContainsKey(app))
                    result.Programs[app] = new ProgramInfo { Title = app, Category = string.Empty };
            }

            return result;
        }

        private async Task<Dictionary<DateOnly, CloudBodyDay>?> LoadBodyAsync(DateTime from, DateTime to)
        {
            var settings = _settings.Current;
            var connection = CloudCredentials.Unprotect(settings.CloudConnectionProtected);
            if (!settings.CloudSyncEnabled || connection == null) return null;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                return await new CloudStore(connection).GetBodyDaysAsync(DateOnly.FromDateTime(from), DateOnly.FromDateTime(to), cts.Token);
            }
            catch
            {
                return null;
            }
        }

        private static (double Prod, double Neu, double Unprod) Split(Dictionary<string, ProgramInfo> programs,
            IEnumerable<(string App, double Minutes)> rows)
        {
            double prod = 0, neu = 0, unprod = 0;
            foreach (var (app, minutes) in rows)
            {
                if (!programs.TryGetValue(app, out var info)) continue;
                switch (info.Category)
                {
                    case Productive: prod += minutes; break;
                    case Neutral: neu += minutes; break;
                    case Unproductive: unprod += minutes; break;
                }
            }
            return (prod, neu, unprod);
        }

        // ---------- Побудова ----------

        private void Clear()
        {
            Tiles.Clear(); Lanes.Clear(); Bars.Clear(); Apps.Clear(); DeviceRows.Clear(); Changes.Clear();
        }

        private void Apply(Loaded data)
        {
            Clear();

            var split = Split(data.Programs, data.Daily.Select(d => (d.App, d.Minutes)));
            var prevSplit = Split(data.Programs, data.PrevDaily.Select(d => (d.App, d.Minutes)));
            var categorized = split.Prod + split.Neu + split.Unprod;
            IsEmpty = categorized < 1 && data.ScreenTime.TotalMinutes < 1;

            BalanceText = categorized < 1 ? string.Empty
                : $"Продуктивні {Duration(split.Prod)} · Суміжні {Duration(split.Neu)} · Непродуктивні {Duration(split.Unprod)}";

            if (_period == StatsPeriod.Day)
                BuildDay(data, split, prevSplit);
            else
                BuildRange(data, split, prevSplit);

            BuildApps(data);
            NotifyLists();
            if (_lastBody != null) ApplyBody(data, _lastBody);
        }

        private void BuildDay(Loaded data, (double Prod, double Neu, double Unprod) split, (double Prod, double Neu, double Unprod) prev)
        {
            var total = split.Prod + split.Neu + split.Unprod;
            var screen = data.ScreenTime.TotalMinutes > 0 ? data.ScreenTime.TotalMinutes : total;
            var prevScreen = data.PrevScreenTime.TotalMinutes > 0 ? data.PrevScreenTime.TotalMinutes : prev.Prod + prev.Neu + prev.Unprod;

            Tiles.Add(new StatTile("Екранний час", Duration(screen), DeltaText(screen - prevScreen, "ніж учора", lowerIsBetter: true), DeltaBrush(screen - prevScreen, lowerIsBetter: true)));
            var share = total > 0 ? split.Prod / total : 0;
            Tiles.Add(new StatTile("Продуктивно", total > 0 ? $"{share:P0}" : "—", total > 0 ? Duration(split.Prod) : "немає даних", Muted));
            Tiles.Add(new StatTile("Сон", "—", "немає даних", Muted));
            Tiles.Add(new StatTile("Кроки", "—", "немає даних", Muted));

            // Стрічка: рядок на пристрій, клітинка на годину кольору переважної категорії
            foreach (var device in data.Hours.GroupBy(h => h.Device).OrderByDescending(g => g.Sum(h => h.Minutes)))
            {
                var cells = new List<TimelineCell>();
                for (int hour = 0; hour < 24; hour++)
                {
                    var rows = device.Where(h => h.Hour == hour).Select(h => (h.App, h.Minutes)).ToList();
                    var minutes = Math.Min(60, rows.Sum(r => r.Minutes));
                    var s = Split(data.Programs, rows);
                    var fill = s.Prod >= s.Neu && s.Prod >= s.Unprod && s.Prod > 0 ? Res("SuccessBrush")
                        : s.Unprod >= s.Neu && s.Unprod > 0 ? Res("DangerBrush")
                        : s.Neu > 0 ? Res("NeutralBrush")
                        : Res("HighlightBrush");
                    var header = $"{device.Key} · {hour:00}:00–{(hour + 1) % 24:00}:00";
                    cells.Add(minutes < 1
                        ? new TimelineCell(Res("NavActiveBrush"), 1, header, new[] { new TipLine("немає активності", string.Empty, Res("NavActiveBrush")) }, hour, hour == _selectedHour)
                        : new TimelineCell(fill, 0.35 + 0.65 * minutes / 60, header + $" · {Duration(minutes)}",
                            TipLines(data, device.Where(h => h.Hour == hour)), hour, hour == _selectedHour));
                }
                Lanes.Add(new TimelineLane(device.Key, cells));
            }

            // Години: складені стовпчики за категоріями
            var byHour = Enumerable.Range(0, 24)
                .Select(hour => Split(data.Programs, data.Hours.Where(h => h.Hour == hour).Select(h => (h.App, h.Minutes))))
                .ToList();
            var max = Math.Max(30, byHour.Max(h => h.Prod + h.Neu + h.Unprod));
            for (int hour = 0; hour < 24; hour++)
            {
                var h = byHour[hour];
                var sum = h.Prod + h.Neu + h.Unprod;
                Bars.Add(new StackBar(hour % 3 == 0 ? hour.ToString("00") : string.Empty, string.Empty,
                    BarArea * h.Prod / max, BarArea * h.Neu / max, BarArea * h.Unprod / max,
                    $"{hour:00}:00–{(hour + 1) % 24:00}:00 · {Duration(sum)}",
                    TipLines(data, data.Hours.Where(x => x.Hour == hour)), hour,
                    false, hour == _selectedHour));
            }
            BarsTitle = "По годинах";

            // Пристрої
            var perDevice = data.Hours.GroupBy(h => h.Device)
                .Select(g => (Name: g.Key, Minutes: g.GroupBy(h => h.Hour).Sum(x => Math.Min(60, x.Sum(r => r.Minutes)))))
                .OrderByDescending(d => d.Minutes).ToList();
            var maxDevice = perDevice.Count > 0 ? perDevice.Max(d => d.Minutes) : 0;
            foreach (var d in perDevice.Where(d => d.Minutes >= 1))
                DeviceRows.Add(Row(d.Name, null, Duration(d.Minutes), d.Minutes, maxDevice, Res("HighlightBrush")));
        }

        private void BuildRange(Loaded data, (double Prod, double Neu, double Unprod) split, (double Prod, double Neu, double Unprod) prev)
        {
            var elapsed = Math.Max(1, (Math.Min(data.To.Ticks, DateTime.Today.Ticks) - data.From.Ticks) / TimeSpan.TicksPerDay + 1);
            var screen = data.ScreenTime.TotalMinutes;
            var prevScreen = data.PrevScreenTime.TotalMinutes;
            var label = _period == StatsPeriod.Week ? "ніж мин. тижня" : "ніж мин. місяця";

            Tiles.Add(new StatTile("Екранний час", Duration(screen), $"≈ {Duration(screen / elapsed)} на день", Muted));
            Tiles.Add(new StatTile("Продуктивно", Duration(split.Prod), DeltaText(split.Prod - prev.Prod, label, lowerIsBetter: false), DeltaBrush(split.Prod - prev.Prod, lowerIsBetter: false)));
            Tiles.Add(new StatTile("Непродуктивно", Duration(split.Unprod), DeltaText(split.Unprod - prev.Unprod, label, lowerIsBetter: true), DeltaBrush(split.Unprod - prev.Unprod, lowerIsBetter: true)));
            Tiles.Add(new StatTile("Серія", data.Streak > 0 ? $"{data.Streak} {DaysWord(data.Streak)}" : "—",
                "продуктивного більше, ніж ігор", Muted));
            Tiles.Add(new StatTile("Сон", "—", "немає даних", Muted));
            Tiles.Add(new StatTile("Кроки", "—", "немає даних", Muted));

            // Дні: складені стовпчики з підписом суми
            var byDay = data.Daily.GroupBy(d => d.Date)
                .ToDictionary(g => g.Key, g => Split(data.Programs, g.Select(x => (x.App, x.Minutes))));
            var max = Math.Max(60, byDay.Values.Select(v => v.Prod + v.Neu + v.Unprod).DefaultIfEmpty(0).Max());
            for (var day = data.From; day <= data.To; day = day.AddDays(1))
            {
                byDay.TryGetValue(day, out var s);
                var sum = s.Prod + s.Neu + s.Unprod;
                var name = _period == StatsPeriod.Week
                    ? Uk.TextInfo.ToTitleCase(day.ToString("ddd", Uk))
                    : (day.Day == 1 || day.Day % 5 == 0 ? day.Day.ToString() : string.Empty);
                var dayRows = data.Daily.Where(d => d.Date == day)
                    .Select(d => new HourRow { App = d.App, Minutes = d.Minutes });
                Bars.Add(new StackBar(name, sum >= 1 && (_period == StatsPeriod.Week) ? ShortDuration(sum) : string.Empty,
                    BarArea * s.Prod / max, BarArea * s.Neu / max, BarArea * s.Unprod / max,
                    $"{day.ToString("dddd, d MMMM", Uk)} · {Duration(sum)}",
                    TipLines(data, dayRows), -1, day == DateTime.Today, false));
            }
            BarsTitle = "По днях";

            // Що змінилось порівняно з попереднім періодом
            var now = data.Daily.GroupBy(d => d.App).ToDictionary(g => g.Key, g => g.Sum(x => x.Minutes));
            var before = data.PrevDaily.GroupBy(d => d.App).ToDictionary(g => g.Key, g => g.Sum(x => x.Minutes));
            var changes = now.Keys.Union(before.Keys)
                .Where(app => data.Programs.ContainsKey(app))
                .Select(app => (App: app, Delta: now.GetValueOrDefault(app) - before.GetValueOrDefault(app)))
                .Where(c => Math.Abs(c.Delta) >= 15)
                .OrderByDescending(c => Math.Abs(c.Delta))
                .Take(6);
            foreach (var (app, delta) in changes)
            {
                var info = data.Programs[app];
                var good = info.Category == Productive ? delta > 0 : info.Category == Unproductive ? delta < 0 : (bool?)null;
                Changes.Add(new ChangeRow(info.Title, Icon(info.Icon), (delta > 0 ? "+" : "−") + Duration(Math.Abs(delta)),
                    good == null ? Muted : good.Value ? Res("SuccessBrush") : Res("DangerBrush")));
            }
        }

        private void BuildApps(Loaded data)
        {
            Apps.Clear();
            var rows = _period == StatsPeriod.Day && _selectedHour >= 0
                ? data.Hours.Where(h => h.Hour == _selectedHour).Select(h => (h.App, h.Minutes))
                : data.Daily.Select(d => (d.App, d.Minutes));
            // Однакова назва — один рядок (наприклад, застосунок Claude і сайт claude.ai); значок і категорія — від більшої частини
            var perApp = rows.GroupBy(r => data.Programs[r.App].Title, StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    var main = g.GroupBy(x => x.App).OrderByDescending(x => x.Sum(y => y.Minutes)).First().Key;
                    return (App: main, Minutes: g.Sum(x => x.Minutes));
                })
                .Where(a => a.Minutes >= 1)
                .OrderByDescending(a => a.Minutes)
                .Take(15)
                .ToList();
            var max = perApp.Count > 0 ? perApp[0].Minutes : 0;
            foreach (var (app, minutes) in perApp)
            {
                var info = data.Programs[app];
                Apps.Add(Row(info.Title, Icon(info.Icon), Duration(minutes), minutes, max, CategoryBrush(info.Category)));
            }
            AppsTitle = _period == StatsPeriod.Day && _selectedHour >= 0
                ? $"Програми й сайти о {_selectedHour:00}:00–{(_selectedHour + 1) % 24:00}:00"
                : "Програми й сайти";
            OnPropertyChanged(nameof(HasHourFilter));
        }

        // Підказка: що саме було в цю годину / цей день, з кольором категорії
        private static IReadOnlyList<TipLine> TipLines(Loaded data, IEnumerable<HourRow> rows)
        {
            var perApp = rows.GroupBy(r => r.App)
                .Select(g => (App: g.Key, Minutes: g.Sum(x => x.Minutes)))
                .Where(a => a.Minutes >= 0.5)
                .OrderByDescending(a => a.Minutes)
                .ToList();
            if (perApp.Count == 0)
                return new[] { new TipLine("немає даних про програми", string.Empty, Res("NavActiveBrush")) };
            var lines = perApp.Take(6)
                .Select(a => new TipLine(data.Programs[a.App].Title, Duration(a.Minutes), CategoryBrush(data.Programs[a.App].Category)))
                .ToList();
            if (perApp.Count > 6)
                lines.Add(new TipLine($"ще {perApp.Count - 6}", Duration(perApp.Skip(6).Sum(a => a.Minutes)), Muted));
            return lines;
        }

        // ---------- Вибір години ----------

        private int _selectedHour = -1;
        private Loaded? _last;
        private Dictionary<DateOnly, CloudBodyDay>? _lastBody;

        public ICommand SelectHourCommand => new RelayCommand(p =>
        {
            if (_last == null || _period != StatsPeriod.Day || p is not int hour || hour < 0) return;
            _selectedHour = _selectedHour == hour ? -1 : hour;
            Apply(_last);
        });

        public ICommand ClearHourCommand => new RelayCommand(_ =>
        {
            if (_last == null || _selectedHour < 0) return;
            _selectedHour = -1;
            Apply(_last);
        });

        public bool HasHourFilter => _period == StatsPeriod.Day && _selectedHour >= 0;

        private string _appsTitle = "Програми й сайти";
        public string AppsTitle { get => _appsTitle; private set { _appsTitle = value; OnPropertyChanged(); } }

        private void ApplyBody(Loaded data, Dictionary<DateOnly, CloudBodyDay> body)
        {
            var days = body.Values.Where(d => d.Date >= DateOnly.FromDateTime(data.From) && d.Date <= DateOnly.FromDateTime(data.To)).ToList();
            var sleep = days.Where(d => d.SleepMinutes is > 0).Select(d => (double)d.SleepMinutes!.Value).ToList();
            var steps = days.Where(d => d.Steps is > 0).Select(d => (double)d.Steps!.Value).ToList();

            var night = days.FirstOrDefault(d => d.SleepMinutes is > 0);
            ReplaceTile("Сон", sleep.Count == 0 ? null
                : _period == StatsPeriod.Day ? new StatTile("Сон", Duration(sleep[0]),
                    night?.SleepRange is { } range ? $"{range} · минула ніч" : "за минулу ніч", Muted)
                : new StatTile("Сон", Duration(sleep.Average()), $"у середньому · {sleep.Count} {NightsWord(sleep.Count)}", Muted));
            ReplaceTile("Кроки", steps.Count == 0 ? null
                : _period == StatsPeriod.Day ? new StatTile("Кроки", steps[0].ToString("N0", Uk), "з телефона", Muted)
                : new StatTile("Кроки", steps.Average().ToString("N0", Uk), "у середньому на день", Muted));
        }

        private void ReplaceTile(string title, StatTile? tile)
        {
            if (tile == null) return;
            for (int i = 0; i < Tiles.Count; i++)
            {
                if (Tiles[i].Title == title)
                {
                    Tiles[i] = tile;
                    return;
                }
            }
        }

        private void NotifyLists()
        {
            OnPropertyChanged(nameof(HasDeviceRows));
            OnPropertyChanged(nameof(HasChanges));
            OnPropertyChanged(nameof(ShowLanes));
        }

        // ---------- Допоміжне ----------

        private static Brush Muted => Res("MutedTextBrush");

        private static Brush Res(string key) =>
            Application.Current.TryFindResource(key) as Brush ?? Brushes.Gray;

        private static Brush CategoryBrush(string category) => category switch
        {
            Productive => Res("SuccessBrush"),
            Neutral => Res("NeutralBrush"),
            Unproductive => Res("DangerBrush"),
            _ => Res("HighlightBrush")
        };

        private static BarRow Row(string title, ImageSource? icon, string value, double minutes, double max, Brush brush)
        {
            var fill = max > 0 ? Math.Max(0.02, minutes / max) : 0;
            return new BarRow(title, icon, value, new GridLength(fill, GridUnitType.Star), new GridLength(1 - fill, GridUnitType.Star), brush);
        }

        private static readonly Dictionary<int, ImageSource?> IconCache = new();

        private static ImageSource? Icon(byte[]? bytes)
        {
            if (bytes == null || bytes.Length == 0) return null;
            var key = HashCode.Combine(bytes.Length, bytes[0], bytes[bytes.Length / 2], bytes[^1]);
            if (IconCache.TryGetValue(key, out var cached)) return cached;
            ImageSource? image = null;
            try
            {
                using var stream = new System.IO.MemoryStream(bytes);
                var bitmap = new System.Windows.Media.Imaging.BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
                image = bitmap;
            }
            catch
            {
            }
            IconCache[key] = image;
            return image;
        }

        private static string Duration(double minutes)
        {
            var total = (int)Math.Round(minutes);
            if (total < 60) return $"{total} хв";
            return total % 60 == 0 ? $"{total / 60} год" : $"{total / 60} год {total % 60} хв";
        }

        private static string ShortDuration(double minutes)
        {
            var total = (int)Math.Round(minutes);
            return total < 60 ? $"{total}хв" : $"{total / 60}г{(total % 60 >= 10 ? (total % 60).ToString() : "")}";
        }

        private static string DeltaText(double delta, string than, bool lowerIsBetter)
        {
            if (Math.Abs(delta) < 1) return "як і раніше";
            return $"на {Duration(Math.Abs(delta))} {(delta > 0 ? "більше" : "менше")} {than}";
        }

        private static Brush DeltaBrush(double delta, bool lowerIsBetter)
        {
            if (Math.Abs(delta) < 1) return Muted;
            var good = lowerIsBetter ? delta < 0 : delta > 0;
            return good ? Res("SuccessBrush") : Res("DangerBrush");
        }

        private static string DaysWord(int n) => Plural(n, "день", "дні", "днів");
        private static string NightsWord(int n) => Plural(n, "ніч", "ночі", "ночей");

        private static string Plural(int n, string one, string few, string many)
        {
            var mod10 = n % 10;
            var mod100 = n % 100;
            if (mod10 == 1 && mod100 != 11) return one;
            if (mod10 is >= 2 and <= 4 && (mod100 < 10 || mod100 >= 20)) return few;
            return many;
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
