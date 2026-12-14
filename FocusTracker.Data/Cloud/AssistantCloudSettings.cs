using System.Text.Json;
using FocusTracker.Domain;
using FocusTracker.Domain.Models;

namespace FocusTracker.Data.Cloud
{
    // Налаштування асистента, які читає хмарна функція (рядок id = 1 у ft_assistant_settings).
    // Назви полів — ті самі, що в supabase/functions/assistant/index.ts.
    public static class AssistantCloudSettings
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public static string ToJson(AppSettings s, TimeZoneInfo timeZone) => JsonSerializer.Serialize(new
        {
            goals = s.Goals,
            rules = s.JarvisRules,
            fromHour = s.ProductiveFromHour,
            toHour = s.ProductiveToHour,
            checkMinutes = s.JarvisCheckMinutes,
            mayStartFocus = s.JarvisMayStartFocus,
            model = s.JarvisModel,
            // Асистент живе лише в хмарі; вимкнений тут — вимкнений і там
            enabled = s.JarvisEnabled,
            timeZone = IanaId(timeZone),
            name = AssistantInfo.Name,
            // Не потрібне функції, але спільне для всіх ПК
            idleMinutes = s.IdleThresholdMinutes,
        }, Json);

        // Зворотне до ToJson: переносить спільні налаштування з хмари в локальні.
        // Відсутні в JSON поля (старіші версії) лишає як є.
        public static void Apply(AppSettings s, string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            string? Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            int? Int(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
            bool? Bool(string name) => root.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

            s.Goals = Str("goals") ?? s.Goals;
            s.JarvisRules = Str("rules") ?? s.JarvisRules;
            s.ProductiveFromHour = Int("fromHour") ?? s.ProductiveFromHour;
            s.ProductiveToHour = Int("toHour") ?? s.ProductiveToHour;
            s.JarvisCheckMinutes = Int("checkMinutes") ?? s.JarvisCheckMinutes;
            s.JarvisMayStartFocus = Bool("mayStartFocus") ?? s.JarvisMayStartFocus;
            s.JarvisModel = Str("model") is { Length: > 0 } model ? model : s.JarvisModel;
            s.JarvisEnabled = Bool("enabled") ?? s.JarvisEnabled;
            s.IdleThresholdMinutes = Int("idleMinutes") ?? s.IdleThresholdMinutes;
        }

        // Перед відправкою: якщо локально цілі чи правила порожні, а в хмарі є — лишаємо хмарні
        public static string KeepCloudTextIfBlank(string localJson, string cloudJson)
        {
            var local = System.Text.Json.Nodes.JsonNode.Parse(localJson)!.AsObject();
            using var cloud = JsonDocument.Parse(cloudJson);
            if (cloud.RootElement.ValueKind != JsonValueKind.Object) return localJson;
            foreach (var name in new[] { "goals", "rules" })
            {
                var mine = local[name]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(mine)) continue;
                if (cloud.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(v.GetString()))
                    local[name] = v.GetString();
            }
            return local.ToJsonString(Json);
        }

        // Функція працює з IANA-зонами (Europe/Kyiv), а Windows дає свої (FLE Standard Time)
        public static string IanaId(TimeZoneInfo timeZone)
        {
            if (timeZone.HasIanaId) return timeZone.Id;
            return TimeZoneInfo.TryConvertWindowsIdToIanaId(timeZone.Id, out var iana) ? iana : "UTC";
        }
    }
}
