using FocusTracker.Domain.Interfaces;
using FocusTracker.Domain.Models;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace FocusTracker.App.ViewModels
{
    // Рядок списку застосунків: сама програма + скільки сьогодні + які обмеження на неї діють
    public class ProgramRow
    {
        public required TrackedProgram Program { get; init; }
        public double TodayMinutes { get; init; }
        public string Today => TodayMinutes < 1 ? "—" : FormatMinutes(TodayMinutes);
        public string Limit { get; init; } = "—";

        public static string FormatMinutes(double minutes)
        {
            var m = (int)Math.Round(minutes);
            return m >= 60 ? $"{m / 60} год {m % 60:00} хв" : $"{m} хв";
        }
    }

    public class ProgramsViewModel : INotifyPropertyChanged
    {
        public static readonly string[] Filters = { "Усі", "Продуктивні", "Суміжні", "Непродуктивні", "Приховані" };

        private readonly IProgramService _programService;
        private readonly IAppUsageStatService _stats;
        private readonly IRestrictionService _restrictions;

        private List<ProgramRow> _all = new();

        public ObservableCollection<ProgramRow> Rows { get; } = new();

        private string _filter = "Усі";
        public string Filter
        {
            get => _filter;
            set { if (_filter != value) { _filter = value; OnPropertyChanged(); Apply(); } }
        }

        private string _search = "";
        public string Search
        {
            get => _search;
            set { if (_search != value) { _search = value; OnPropertyChanged(); Apply(); } }
        }

        private string _summary = "Завантаження…";
        public string Summary
        {
            get => _summary;
            private set { _summary = value; OnPropertyChanged(); }
        }

        public ProgramsViewModel(IProgramService programService, IAppUsageStatService stats, IRestrictionService restrictions)
        {
            _programService = programService;
            _stats = stats;
            _restrictions = restrictions;
        }

        public async Task LoadProgramsAsync()
        {
            var programs = await _programService.GetAllAsync();
            // Час за сьогодні тягнеться й з хмари — запускаємо паралельно й показуємо список, не чекаючи
            var todayTask = _stats.GetStatsForTodayAsync();
            var limitsTask = _restrictions.GetAllAsync();

            foreach (var program in programs)
            {
                var lastCategory = program.Category;
                program.PropertyChanged += async (_, e) =>
                {
                    // Зберігаємо лише те, що змінює користувач на цій сторінці
                    if (e.PropertyName is not (nameof(TrackedProgram.Category) or nameof(TrackedProgram.IsHidden)
                        or nameof(TrackedProgram.IsTracked) or nameof(TrackedProgram.IgnoreIdle)))
                        return;

                    if (e.PropertyName == nameof(TrackedProgram.Category))
                    {
                        // Коли рядок прибирається зі списку, ComboBox скидає прив'язане значення в null.
                        // Не зберігаємо це й повертаємо категорію, інакше перебудова списку зациклюється.
                        if (string.IsNullOrWhiteSpace(program.Category))
                        {
                            program.Category = lastCategory;
                            return;
                        }
                        if (program.Category == lastCategory) return;
                        lastCategory = program.Category;
                    }

                    await _programService.UpdateAsync(program);

                    // Перебудовуємо список лише коли рядок справді має зникнути з поточного фільтра
                    if (e.PropertyName == nameof(TrackedProgram.IsHidden)
                        || (e.PropertyName == nameof(TrackedProgram.Category) && Filter is not ("Усі" or "Приховані")))
                        _ = App.Current.Dispatcher.BeginInvoke(Apply);
                };
            }

            _all = programs.Select(p => new ProgramRow { Program = p }).ToList();
            Apply();

            // Назви й іконки з exe — повільно (перебір процесів), тому у фоні й після показу списку
            _ = FillDisplayInfoAsync(programs);

            try
            {
                var today = (await todayTask)
                    .GroupBy(s => s.AppName)
                    .ToDictionary(g => g.Key, g => g.Sum(s => s.TotalTime.TotalMinutes));
                var limits = LimitsByProgram(await limitsTask);
                _all = programs
                    .Select(p => new ProgramRow
                    {
                        Program = p,
                        TodayMinutes = today.GetValueOrDefault(p.Identifier),
                        Limit = limits.TryGetValue(p.Id, out var l) ? string.Join(", ", l) : "—",
                    })
                    .ToList();
                Apply();
            }
            catch (Exception ex)
            {
                FocusTracker.App.Helpers.AppLog.Error("Застосунки: не вдалося завантажити час і обмеження", ex);
            }
        }

        // Програми, для яких уже шукали exe в цьому запуску: сайти й завершені процеси не мають іконки,
        // і шукати їх при кожному відкритті сторінки немає сенсу
        private static readonly HashSet<string> DisplayInfoTried = new();

        private async Task FillDisplayInfoAsync(List<TrackedProgram> programs)
        {
            List<TrackedProgram> missing;
            lock (DisplayInfoTried)
            {
                missing = programs
                    .Where(p => (string.IsNullOrWhiteSpace(p.DisplayName) || p.IconBytes == null)
                                && DisplayInfoTried.Add(p.Identifier))
                    .ToList();
            }
            if (missing.Count == 0) return;

            await Task.Run(async () =>
            {
                foreach (var program in missing)
                {
                    try { await _programService.UpdateDisplayNameAndIconIfNeededAsync(program); }
                    catch (Exception ex) { FocusTracker.App.Helpers.AppLog.Error($"Іконка для {program.Identifier}", ex); }
                }
            });
        }

        // Короткий опис правил обмежень для кожної програми
        private static Dictionary<int, List<string>> LimitsByProgram(List<Restriction> restrictions)
        {
            var result = new Dictionary<int, List<string>>();
            foreach (var r in restrictions)
            {
                var shared = r.Targets.Count > 1 ? " спільно" : "";
                foreach (var rule in r.Rules)
                {
                    var text = rule.RuleType switch
                    {
                        "max_total_seconds" => $"{rule.Value} хв/день{shared}",
                        "time_interval" => $"не в {rule.Value}",
                        "after_task" => $"після {rule.Value} хв задач",
                        "after_minutes" => $"через {rule.Value} хв після старту",
                        _ => null,
                    };
                    if (text == null) continue;
                    foreach (var t in r.Targets)
                    {
                        if (!result.TryGetValue(t.ProgramId, out var list))
                            result[t.ProgramId] = list = new List<string>();
                        list.Add(text);
                    }
                }
            }
            return result;
        }

        private void Apply()
        {
            IEnumerable<ProgramRow> rows = _all;
            rows = Filter switch
            {
                "Приховані" => rows.Where(r => r.Program.IsHidden),
                "Усі" => rows.Where(r => !r.Program.IsHidden),
                _ => rows.Where(r => !r.Program.IsHidden && r.Program.Category == Filter),
            };
            if (!string.IsNullOrWhiteSpace(Search))
                rows = rows.Where(r => r.Program.Title.Contains(Search, StringComparison.OrdinalIgnoreCase)
                                    || r.Program.Name.Contains(Search, StringComparison.OrdinalIgnoreCase));

            var list = rows
                .OrderByDescending(r => r.TodayMinutes)
                .ThenBy(r => r.Program.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            Rows.Clear();
            foreach (var r in list) Rows.Add(r);
            var hidden = _all.Count(r => r.Program.IsHidden);
            Summary = $"{list.Count} у списку · {hidden} прихованих";
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
