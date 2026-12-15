using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace FocusTracker.Domain
{
    // Розібраний мікрофоном ПК текст: чистка від службових міток Whisper, відсів його «галюцинацій»
    // на тиші й шумі та звертання до Коуча («Коуч, що мені робити?»).
    public static class VoicePhrase
    {
        public const string ModeOff = "off";
        public const string ModeWakeWord = "wake";
        public const string ModeEverything = "all";

        // «Коуч», «Коуче», «Коучу», «Кауч», «Коач», «Coach», можна з «Ей/Эй/Hey» попереду
        private static readonly Regex Address = new(
            @"^\W*(?:(?:эй|ей|гей|hey|hi)\W+)?(?:ко[уа]ч[еуа]?|кауч[еуа]?|коч|coach)(?![\p{L}\p{N}])[\s\p{P}]*",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // [музыка], (смех), *аплодисменты* — Whisper так позначає не мову
        private static readonly Regex Tags = new(@"\[[^\]]*\]|\([^)]*\)|\*[^*]*\*|♪+", RegexOptions.CultureInvariant);

        private static readonly Regex Spaces = new(@"\s+", RegexOptions.CultureInvariant);

        // Що Whisper «чує» в тиші чи шумі: титри з навчальних відео
        private static readonly string[] Hallucinations =
        {
            "продолжение следует", "субтитры", "субтитрів", "редактор субтитров", "корректор",
            "спасибо за просмотр", "дякую за перегляд", "подписывайтесь на канал", "підписуйтесь на канал",
            "thank you for watching", "thanks for watching", "amara.org", "dimatorzok", "диматорзок",
        };

        public static string Clean(string? text)
        {
            var cleaned = Tags.Replace(text ?? string.Empty, " ");
            return Spaces.Replace(cleaned, " ").Trim();
        }

        // Порожнє, без жодної літери або типова «галюцинація» — не мова користувача
        public static bool IsNoise(string? text)
        {
            var cleaned = Clean(text);
            if (cleaned.Count(char.IsLetter) < 2) return true;
            var lower = cleaned.ToLowerInvariant();
            return Hallucinations.Any(h => lower.Contains(h));
        }

        // Чи фраза починається зі звертання до Коуча; Rest — решта фрази (може бути порожньою: «Коуч!»)
        public static bool TryAddressed(string? text, out string rest)
        {
            var cleaned = Clean(text);
            var match = Address.Match(cleaned);
            if (!match.Success)
            {
                rest = string.Empty;
                return false;
            }
            rest = cleaned[match.Length..].Trim();
            if (rest.Length > 0)
                rest = char.ToUpper(rest[0]) + rest[1..];
            return true;
        }

        public static string NormalizeMode(string? mode) => mode switch
        {
            ModeWakeWord or ModeEverything => mode,
            _ => ModeOff
        };
    }
}
