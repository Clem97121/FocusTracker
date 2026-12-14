using FocusTracker.Domain;
using System.Globalization;
using System.Text.Json;

namespace FocusTracker.Mobile.Services;

// Дані для віджета на домашньому екрані. Рахуються під час синхронізації (раз на 15 хв)
// і зберігаються локально, щоб віджет малювався миттєво й без мережі.
public static class WidgetData
{
    public record AppUsage(string Name, double Seconds, string? Category);
    public record Limit(string Name, double LeftMinutes);
    public record TaskRow(string Title, bool Done);

    public record Summary(
        double TotalSeconds, double ProductiveSeconds, double NeutralSeconds, double UnproductiveSeconds,
        string? LimitName, double? LimitLeftMinutes, DateTime UpdatedAt, DateTime Date)
    {
        public List<AppUsage> TopApps { get; init; } = new();
        public List<Limit> Limits { get; init; } = new();
        public List<TaskRow> Tasks { get; init; } = new();
        public int TasksDone { get; init; }
        public int TasksTotal { get; init; }
        public int XpToday { get; init; }
        public int? SleepMinutes { get; init; }
        public string? CoachText { get; init; }
    }

    public static Summary? Current
    {
        get
        {
            var json = Preferences.Get("widget.summary", null as string);
            if (string.IsNullOrEmpty(json)) return null;
            try { return JsonSerializer.Deserialize<Summary>(json); }
            catch (JsonException) { return null; }
        }
        private set => Preferences.Set("widget.summary", value == null ? null : JsonSerializer.Serialize(value));
    }

    public static async Task RefreshAsync(SupabaseApi api, string token)
    {
        var now = DateTime.Now;
        var today = now.Date.ToString("yyyy-MM-dd");

        // Час сьогодні на всіх пристроях — як на головній
        using var rows = await api.SelectAsync("ft_hourly_usage", $"select=app_name,total_seconds&date=eq.{today}", token);
        var byApp = rows.RootElement.EnumerateArray()
            .GroupBy(r => r.GetProperty("app_name").GetString()!)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.GetProperty("total_seconds").GetDouble()));

        var categories = await LoadCategoriesAsync(api, token, byApp.Keys);
        double p = 0, n = 0, u = 0;
        foreach (var (app, seconds) in byApp)
        {
            switch (categories.GetValueOrDefault(app))
            {
                case "Продуктивні": p += seconds; break;
                case "Суміжні": n += seconds; break;
                case "Непродуктивні": u += seconds; break;
            }
        }

        var limits = await Optional(() => LimitsAsync(api, token, now), new List<Limit>());
        var (tasks, done, total, xp) = await Optional<(List<TaskRow> Rows, int Done, int Total, int Xp)>(() => TasksAsync(api, token, now), (new List<TaskRow>(), 0, 0, 0));
        var sleep = await Optional<int?>(() => SleepAsync(api, token, now), null);
        var coach = await Optional<string?>(() => CoachAsync(api, token), null);

        var nearest = limits.FirstOrDefault();
        Current = new Summary(byApp.Values.Sum(), p, n, u, nearest?.Name, nearest?.LeftMinutes, now, now.Date)
        {
            TopApps = byApp.OrderByDescending(a => a.Value).Take(3)
                .Select(a => new AppUsage(a.Key, a.Value, categories.GetValueOrDefault(a.Key))).ToList(),
            Limits = limits.Take(3).ToList(),
            Tasks = tasks,
            TasksDone = done,
            TasksTotal = total,
            XpToday = xp,
            SleepMinutes = sleep,
            CoachText = coach,
        };
    }

    // Помилка в одному блоці не ламає решту віджета
    private static async Task<T> Optional<T>(Func<Task<T>> load, T fallback)
    {
        try { return await load(); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Widget: {ex}");
            return fallback;
        }
    }

    // Ліміти «хв на день» від найменшого залишку. Як на ПК: рахується від пробудження, за всіма пристроями
    private static async Task<List<Limit>> LimitsAsync(SupabaseApi api, string token, DateTime now)
    {
        using var entities = await api.SelectAsync("ft_entities", "select=data&kind=eq.restriction&deleted=eq.false", token);
        var limits = new List<(List<string> Programs, int Minutes)>();
        foreach (var e in entities.RootElement.EnumerateArray())
        {
            if (!e.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) continue;
            if (!data.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array) continue;
            if (!data.TryGetProperty("programs", out var programs) || programs.ValueKind != JsonValueKind.Array) continue;

            var ids = programs.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList();
            if (ids.Count == 0) continue;
            foreach (var rule in rules.EnumerateArray())
            {
                if (rule.TryGetProperty("ruleType", out var type) && type.GetString() == "max_total_seconds"
                    && rule.TryGetProperty("value", out var value)
                    && int.TryParse(value.GetString(), out var minutes) && minutes > 0)
                {
                    limits.Add((ids, minutes));
                }
            }
        }
        if (limits.Count == 0) return new();

        var dayStart = await DayStartAsync(api, token, now);
        var apps = limits.SelectMany(l => l.Programs).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(a => "\"" + a.Replace("\"", "\\\"") + "\"");
        var filter = Uri.EscapeDataString($"({string.Join(",", apps)})");
        using var hourly = await api.SelectAsync("ft_hourly_usage",
            $"select=app_name,date,hour,total_seconds&date=gte.{dayStart.Date:yyyy-MM-dd}&app_name=in.{filter}", token);
        var used = hourly.RootElement.EnumerateArray()
            .Where(r => UserDay.HourIsAfter(
                DateTime.ParseExact(r.GetProperty("date").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                r.GetProperty("hour").GetInt32(), dayStart))
            .GroupBy(r => r.GetProperty("app_name").GetString()!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.GetProperty("total_seconds").GetDouble()) / 60, StringComparer.OrdinalIgnoreCase);

        return limits
            .Select(l => new Limit(
                l.Programs[0] + (l.Programs.Count > 1 ? $" +{l.Programs.Count - 1}" : ""),
                l.Minutes - l.Programs.Distinct(StringComparer.OrdinalIgnoreCase).Sum(id => used.GetValueOrDefault(id))))
            .OrderBy(l => l.LeftMinutes)
            .ToList();
    }

    // Задачі зі спільних ft_entities: виконані сьогодні (за записами XP) і ще не виконані
    private static async Task<(List<TaskRow> Rows, int Done, int Total, int Xp)> TasksAsync(SupabaseApi api, string token, DateTime now)
    {
        var today = now.ToString("yyyy-MM-dd");
        using var xpRows = await api.SelectAsync("ft_entities", "select=data&kind=eq.xp&deleted=eq.false&order=updated_at.desc&limit=200", token);
        var doneIds = new HashSet<string>();
        var xp = 0;
        foreach (var r in xpRows.RootElement.EnumerateArray())
        {
            if (!r.TryGetProperty("data", out var d) || d.ValueKind != JsonValueKind.Object) continue;
            if (!(d.TryGetProperty("recordedAt", out var at) && (at.GetString() ?? "").StartsWith(today))) continue;
            if (d.TryGetProperty("xpEarned", out var e) && e.ValueKind == JsonValueKind.Number) xp += e.GetInt32();
            if (d.TryGetProperty("taskId", out var id)) doneIds.Add(id.GetString() ?? "");
        }

        using var taskRows = await api.SelectAsync("ft_entities", "select=sync_id,data&kind=eq.task&deleted=eq.false", token);
        var tasks = taskRows.RootElement.EnumerateArray()
            .Where(r => r.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object)
            .Select(r =>
            {
                var d = r.GetProperty("data");
                var title = d.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                var completed = d.TryGetProperty("completed", out var c) && c.ValueKind == JsonValueKind.True;
                var created = d.TryGetProperty("dateCreated", out var dc) && dc.ValueKind == JsonValueKind.String ? dc.GetDateTime() : DateTime.MinValue;
                return (Id: r.GetProperty("sync_id").GetString() ?? "", Title: title, Completed: completed, Created: created);
            })
            .Where(t => t.Title.Length > 0 && (!t.Completed || doneIds.Contains(t.Id)))
            .OrderByDescending(t => t.Created)
            .ToList();

        var done = tasks.Where(t => t.Completed).Take(2).Select(t => new TaskRow(t.Title, true));
        var open = tasks.Where(t => !t.Completed).Select(t => new TaskRow(t.Title, false));
        return (done.Concat(open).Take(5).ToList(), tasks.Count(t => t.Completed), tasks.Count, xp);
    }

    // Сон минулої ночі: названий у чаті (ft_sleep) важливіший за Health Connect, далі — підсумок дня Коуча
    private static async Task<int?> SleepAsync(SupabaseApi api, string token, DateTime now)
    {
        var today = now.ToString("yyyy-MM-dd");
        using var logged = await api.SelectAsync("ft_sleep", $"select=bed_at,wake_at&date=eq.{today}", token);
        var row = logged.RootElement.EnumerateArray().FirstOrDefault();
        if (row.ValueKind == JsonValueKind.Object
            && row.GetProperty("bed_at").ValueKind == JsonValueKind.String && row.GetProperty("wake_at").ValueKind == JsonValueKind.String)
            return (int)(row.GetProperty("wake_at").GetDateTime() - row.GetProperty("bed_at").GetDateTime()).TotalMinutes;

        var since = now.Date.AddHours(-12).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
        using var health = await api.SelectAsync("ft_health_sleep",
            $"select=asleep_minutes&end_at=gte.{Uri.EscapeDataString(since)}&order=asleep_minutes.desc&limit=1", token);
        var session = health.RootElement.EnumerateArray().FirstOrDefault();
        if (session.ValueKind == JsonValueKind.Object && session.GetProperty("asleep_minutes").ValueKind == JsonValueKind.Number)
            return session.GetProperty("asleep_minutes").GetInt32();

        using var day = await api.SelectAsync("ft_coach_days", $"select=sleep_min&date=eq.{today}", token);
        var summary = day.RootElement.EnumerateArray().FirstOrDefault();
        return summary.ValueKind == JsonValueKind.Object && summary.GetProperty("sleep_min").ValueKind == JsonValueKind.Number
            ? summary.GetProperty("sleep_min").GetInt32()
            : null;
    }

    private static async Task<string?> CoachAsync(SupabaseApi api, string token)
    {
        using var rows = await api.SelectAsync("ft_assistant_messages", "select=text&role=eq.assistant&order=id.desc&limit=1", token);
        var row = rows.RootElement.EnumerateArray().FirstOrDefault();
        return row.ValueKind == JsonValueKind.Object ? row.GetProperty("text").GetString() : null;
    }

    // Початок дня користувача (пробудження) за хвилинами активності всіх пристроїв — той самий UserDay, що на ПК
    private static async Task<DateTime> DayStartAsync(SupabaseApi api, string token, DateTime now)
    {
        using var rows = await api.SelectAsync("ft_activity",
            $"select=date,minutes&date=gte.{now.Date.AddDays(-2):yyyy-MM-dd}", token);
        var bitmaps = new Dictionary<DateTime, byte[]>();
        foreach (var r in rows.RootElement.EnumerateArray())
        {
            var date = DateTime.ParseExact(r.GetProperty("date").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var minutes = SupabaseApi.FromBytea(r.GetProperty("minutes").GetString()!);
            if (bitmaps.TryGetValue(date, out var existing))
            {
                var merged = new byte[Math.Max(existing.Length, minutes.Length)];
                for (var i = 0; i < merged.Length; i++)
                    merged[i] = (byte)((i < existing.Length ? existing[i] : 0) | (i < minutes.Length ? minutes[i] : 0));
                bitmaps[date] = merged;
            }
            else
            {
                bitmaps[date] = minutes;
            }
        }
        return UserDay.Start(now, date => bitmaps.TryGetValue(date, out var b) && b.Length >= 180 ? b : null);
    }

    private static async Task<Dictionary<string, string>> LoadCategoriesAsync(SupabaseApi api, string token, IEnumerable<string> apps)
    {
        var names = apps.Select(a => "\"" + a.Replace("\"", "\\\"") + "\"").ToList();
        if (names.Count == 0) return new();
        var filter = Uri.EscapeDataString($"({string.Join(",", names)})");
        using var rows = await api.SelectAsync("ft_programs", $"select=identifier,category&identifier=in.{filter}", token);
        return rows.RootElement.EnumerateArray().ToDictionary(
            r => r.GetProperty("identifier").GetString()!,
            r => r.GetProperty("category").GetString() ?? "");
    }
}
