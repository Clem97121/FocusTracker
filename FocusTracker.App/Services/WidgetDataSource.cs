using FocusTracker.App.Jarvis;
using FocusTracker.Data;
using FocusTracker.Data.Cloud;
using FocusTracker.Domain.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FocusTracker.App.Services
{
    public record WidgetApp(string Name, double Minutes, string? Category);
    public record WidgetLimit(string Name, double LeftMinutes);
    public record WidgetTask(string Title, bool Done);

    // Усе, що показують варіанти віджета. Хмарне (сон, кроки, Коуч) оновлюється рідше за локальне.
    public class WidgetDataSource
    {
        private static readonly TimeSpan CloudInterval = TimeSpan.FromMinutes(5);

        private DateTime _cloudLoadedAt = DateTime.MinValue;

        public double TotalMinutes { get; private set; }
        public double ProductiveMinutes { get; private set; }
        public double NeutralMinutes { get; private set; }
        public double UnproductiveMinutes { get; private set; }
        public List<WidgetApp> TopApps { get; private set; } = new();
        public List<WidgetLimit> Limits { get; private set; } = new();
        public List<WidgetTask> Tasks { get; private set; } = new();
        public int TasksDone { get; private set; }
        public int TasksTotal { get; private set; }
        public int XpToday { get; private set; }
        public int? SleepMinutes { get; private set; }
        public int? Steps { get; private set; }
        public string? CoachText { get; private set; }

        public async Task RefreshAsync(bool needsCloud)
        {
            await LoadUsageAsync();
            await LoadLimitsAsync();
            await LoadTasksAsync();
            if (needsCloud && DateTime.Now - _cloudLoadedAt > CloudInterval)
            {
                _cloudLoadedAt = DateTime.Now;
                await LoadCloudAsync();
            }
        }

        private async Task LoadUsageAsync()
        {
            var stats = await App.Services.GetRequiredService<IAppUsageStatService>().GetStatsForTodayAsync();
            var programs = (await App.Services.GetRequiredService<IProgramService>().GetAllAsync())
                .GroupBy(p => p.Identifier).ToDictionary(g => g.Key, g => g.First());

            double total = 0, prod = 0, neu = 0, unprod = 0;
            var apps = new List<WidgetApp>();
            foreach (var g in stats.GroupBy(s => s.AppName))
            {
                var minutes = TimeSpan.FromTicks(g.Sum(s => s.TotalTime.Ticks)).TotalMinutes;
                if (minutes < 1) continue;
                var program = programs.GetValueOrDefault(g.Key);
                total += minutes;
                switch (program?.Category)
                {
                    case "Продуктивні": prod += minutes; break;
                    case "Суміжні": neu += minutes; break;
                    case "Непродуктивні": unprod += minutes; break;
                }
                apps.Add(new WidgetApp(program?.Title ?? g.Key, minutes, program?.Category));
            }

            TotalMinutes = total;
            ProductiveMinutes = prod;
            NeutralMinutes = neu;
            UnproductiveMinutes = unprod;
            TopApps = apps.OrderByDescending(a => a.Minutes).Take(3).ToList();
        }

        // Ліміти «хв на день» (від пробудження, всі пристрої), від найменшого залишку
        private async Task LoadLimitsAsync()
        {
            var restrictions = await App.Services.GetRequiredService<IRestrictionService>().GetAllAsync();
            var evaluator = App.Services.GetRequiredService<IRestrictionEvaluator>();
            Limits = await Task.Run(() => restrictions
                .SelectMany(r => r.Rules
                    .Where(rule => rule.RuleType == "max_total_seconds")
                    .Select(rule => (Restriction: r, Max: int.TryParse(rule.Value, out var m) ? m : -1)))
                .Where(x => x.Max > 0)
                .Select(x =>
                {
                    var targets = x.Restriction.Targets
                        .Where(t => !string.IsNullOrWhiteSpace(t.Program?.Identifier))
                        .ToList();
                    if (targets.Count == 0) return null;
                    var used = evaluator.GetUsedMinutesToday(targets.Select(t => t.Program!.Identifier));
                    var name = targets[0].Program!.Title + (targets.Count > 1 ? $" +{targets.Count - 1}" : "");
                    return new WidgetLimit(name, x.Max - used);
                })
                .Where(x => x != null)
                .Select(x => x!)
                .OrderBy(x => x.LeftMinutes)
                .ToList());
        }

        // Задачі на сьогодні: виконані сьогодні (за історією XP) і ще не виконані
        private async Task LoadTasksAsync()
        {
            var factory = App.Services.GetRequiredService<IDbContextFactory<FocusTrackerDbContext>>();
            await using var db = await factory.CreateDbContextAsync();
            var today = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var xp = await db.ExperienceHistories.AsNoTracking()
                .Where(h => h.RecordedAt.StartsWith(today))
                .Select(h => new { h.TaskId, h.XpEarned })
                .ToListAsync();
            var doneIds = xp.Select(h => h.TaskId).Distinct().ToList();

            var tasks = await db.TaskItems.AsNoTracking()
                .Where(t => !t.Completed || doneIds.Contains(t.Id))
                .OrderByDescending(t => t.DateCreated)
                .Select(t => new { t.Id, t.Title, t.Completed })
                .ToListAsync();

            XpToday = xp.Sum(h => h.XpEarned);
            TasksDone = tasks.Count(t => t.Completed);
            TasksTotal = tasks.Count;
            var done = tasks.Where(t => t.Completed).Take(2).Select(t => new WidgetTask(t.Title, true));
            var open = tasks.Where(t => !t.Completed).Select(t => new WidgetTask(t.Title, false));
            Tasks = done.Concat(open).Where(t => !string.IsNullOrWhiteSpace(t.Title)).Take(5).ToList();
        }

        private async Task LoadCloudAsync()
        {
            var settings = App.Services.GetRequiredService<SettingsStore>().Current;
            var connection = CloudCredentials.Unprotect(settings.CloudConnectionProtected);
            if (!settings.CloudSyncEnabled || connection == null) return;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var today = DateOnly.FromDateTime(DateTime.Today);
                var days = await new CloudStore(connection).GetBodyDaysAsync(today.AddDays(-1), today, cts.Token);
                var body = days.GetValueOrDefault(today);
                SleepMinutes = body?.SleepMinutes;
                Steps = body?.Steps;
            }
            catch (Exception ex)
            {
                Helpers.AppLog.Error("Віджет: не вдалося взяти сон і кроки", ex);
            }

            var cloud = App.Services.GetRequiredService<CloudAssistant>();
            if (!cloud.IsActive) return;
            try
            {
                var last = (await cloud.LoadHistoryAsync(20)).LastOrDefault(m => m.Role == "assistant");
                CoachText = last?.Text;
            }
            catch (Exception ex)
            {
                Helpers.AppLog.Error("Віджет: не вдалося взяти повідомлення Коуча", ex);
            }
        }
    }
}
