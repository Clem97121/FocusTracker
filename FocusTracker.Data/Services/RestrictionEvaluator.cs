using FocusTracker.Domain;
using FocusTracker.Domain.Interfaces;
using FocusTracker.Domain.Models;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FocusTracker.Data.Services
{
    public class RestrictionEvaluator : IRestrictionEvaluator
    {
        private readonly IDbContextFactory<FocusTrackerDbContext> _dbFactory;

        public RestrictionEvaluator(IDbContextFactory<FocusTrackerDbContext> dbFactory)
        {
            _dbFactory = dbFactory;
        }

        public bool IsViolated(string appName, TimeSpan activeTime, out string violatedNote)
        {
            violatedNote = null;
            if (TryGetViolatedRestrictions(appName, activeTime, out var notes) && notes.Any())
            {
                violatedNote = notes.First();
                return true;
            }
            return false;
        }

        public double GetUsedMinutesToday(IEnumerable<string> programIdentifiers)
        {
            using var db = _dbFactory.CreateDbContext();
            return UsedSeconds(db, programIdentifiers, CurrentDayStart(db, DateTime.Now)) / 60.0;
        }

        // Початок дня користувача за хвилинами активності цього ПК та інших пристроїв (телефон теж)
        public static DateTime CurrentDayStart(FocusTrackerDbContext db, DateTime now)
        {
            var from = now.Date.AddDays(-2);
            var bitmaps = db.ActivityDays.Where(a => a.Date >= from).Select(a => new { a.Date, a.Minutes }).ToList()
                .Concat(db.RemoteActivityDays.Where(a => a.Date >= from).Select(a => new { a.Date, a.Minutes }).ToList())
                .GroupBy(a => a.Date.Date)
                .ToDictionary(g => g.Key, g => MinuteBitmap.Or(g.Select(a => a.Minutes)));
            return UserDay.Start(now, date => bitmaps.TryGetValue(date, out var b) ? b : null);
        }

        private static double UsedSeconds(FocusTrackerDbContext db, IEnumerable<string> programIdentifiers, DateTime since)
        {
            var ids = programIdentifiers.Distinct().ToList();
            var from = since.Date;
            var local = db.HourlyAppUsageLogs
                .Where(h => ids.Contains(h.AppName) && h.Date >= from)
                .AsEnumerable()
                .Where(h => UserDay.HourIsAfter(h.Date, h.Hour, since))
                .Sum(h => h.TotalTime.TotalSeconds);
            var remote = db.RemoteHourlyUsages
                .Where(h => ids.Contains(h.AppName) && h.Date >= from)
                .AsEnumerable()
                .Where(h => UserDay.HourIsAfter(h.Date, h.Hour, since))
                .Sum(h => h.TotalTime.TotalSeconds);
            return local + remote;
        }

        public bool TryGetViolatedRestrictions(string appName, TimeSpan activeTime, out List<string> violatedNotes)
        {
            using var db = _dbFactory.CreateDbContext();
            violatedNotes = new List<string>();
            var now = DateTime.Now;
            DateTime? dayStart = null;

            var restrictions = db.Restrictions
                .Include(r => r.Rules)
                .Include(r => r.Targets)
                    .ThenInclude(link => link.Program)
                .ToList();

            foreach (var restriction in restrictions)
            {
                bool appliesToApp = restriction.Targets
                    .Any(p => p.Program.Identifier == appName);

                if (!appliesToApp)
                    continue;

                foreach (var rule in restriction.Rules)
                {
                    switch (rule.RuleType)
                    {
                        case "max_total_seconds":
                            {
                                if (!int.TryParse(rule.Value, out int maxMinutes))
                                    break;

                                // Ліміт рахується від пробудження (див. UserDay) за сумою всіх пристроїв
                                dayStart ??= CurrentDayStart(db, now);
                                double totalSeconds = UsedSeconds(db, restriction.Targets
                                    .Select(t => t.Program?.Identifier)
                                    .Where(id => !string.IsNullOrWhiteSpace(id))
                                    .Select(id => id!), dayStart.Value);

                                if ((totalSeconds / 60.0) > maxMinutes)
                                {
                                    violatedNotes.Add(restriction.Note + $" (загальний час: {(totalSeconds / 60.0):F1} хв)");
                                }
                                break;
                            }

                        case "time_interval":
                            {
                                var parts = rule.Value.Split('–');
                                if (parts.Length == 2 &&
                                    TimeSpan.TryParse(parts[0], out TimeSpan from) &&
                                    TimeSpan.TryParse(parts[1], out TimeSpan to))
                                {
                                    var currentTime = now.TimeOfDay;
                                    bool inRange = from < to
                                        ? currentTime >= from && currentTime <= to
                                        : currentTime >= from || currentTime <= to; // Перехід через північ
                                    if (inRange)
                                    {
                                        violatedNotes.Add(restriction.Note);
                                    }
                                }
                                break;
                            }

                        case "after_task":
                            {
                                if (int.TryParse(rule.Value, out int requiredMinutes))
                                {
                                    dayStart ??= CurrentDayStart(db, now);
                                    var since = dayStart.Value;

                                    var usedSeconds = db.TaskProgramUsages
                                        .Include(x => x.Task)
                                        .Where(x => x.Task.Completed && x.RecordedAt.HasValue && x.RecordedAt.Value >= since)
                                        .Sum(x => x.CountedActiveSeconds);

                                    var usedMinutes = usedSeconds / 60.0;

                                    if (usedMinutes < requiredMinutes)
                                    {
                                        violatedNotes.Add(restriction.Note +
                                            $" (потрібно {requiredMinutes} хв активного часу у завершених завданнях, зараз: {usedMinutes:F1} хв)");
                                    }
                                }
                                break;
                            }

                        case "after_minutes":
                            {
                                if (int.TryParse(rule.Value, out int minutes))
                                {
                                    var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
                                    if (uptime.TotalMinutes < minutes)
                                    {
                                        violatedNotes.Add(restriction.Note + $" (нельзя запускать до {minutes} мин)");
                                    }
                                }
                                break;
                            }
                    }
                }
            }

            return violatedNotes.Any();
        }
    }
}