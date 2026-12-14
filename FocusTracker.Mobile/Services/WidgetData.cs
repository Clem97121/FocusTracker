using FocusTracker.Domain;
using System.Globalization;
using System.Text.Json;

namespace FocusTracker.Mobile.Services;

// Дані для віджета на домашньому екрані. Рахуються під час синхронізації (раз на 15 хв)
// і зберігаються локально, щоб віджет малювався миттєво й без мережі.
public static class WidgetData
{
    public record Summary(
        double TotalSeconds, double ProductiveSeconds, double NeutralSeconds, double UnproductiveSeconds,
        string? LimitName, double? LimitLeftMinutes, DateTime UpdatedAt, DateTime Date);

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

        string? limitName = null;
        double? limitLeft = null;
        try
        {
            (limitName, limitLeft) = await NearestLimitAsync(api, token, now);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Widget limits: {ex}");
        }

        Current = new Summary(byApp.Values.Sum(), p, n, u, limitName, limitLeft, now, now.Date);
    }

    // Ліміт «хв на день» з найменшим залишком. Як на ПК: рахується від пробудження, за всіма пристроями
    private static async Task<(string? Name, double? Left)> NearestLimitAsync(SupabaseApi api, string token, DateTime now)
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
        if (limits.Count == 0) return (null, null);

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

        var nearest = limits
            .Select(l => (l.Programs, Left: l.Minutes - l.Programs.Distinct(StringComparer.OrdinalIgnoreCase).Sum(id => used.GetValueOrDefault(id))))
            .OrderBy(l => l.Left)
            .First();
        var name = nearest.Programs[0] + (nearest.Programs.Count > 1 ? $" +{nearest.Programs.Count - 1}" : "");
        return (name, nearest.Left);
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
