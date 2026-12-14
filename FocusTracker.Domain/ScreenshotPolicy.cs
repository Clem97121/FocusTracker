using System;
using System.Linq;

namespace FocusTracker.Domain
{
    // Коли знімок екрана для Коуча робити не можна: виключені програми й сайти (банки, менеджери паролів,
    // приватні вкладки) порівнюються з назвою програми й заголовком вікна без урахування регістру.
    public static class ScreenshotPolicy
    {
        public const string DefaultExcluded =
            "KeePass, 1Password, Bitwarden, LastPass, Dashlane, " +
            "monobank, Privat24, ПриватБанк, банк, bank, PayPal, Revolut, " +
            "пароль, password, InPrivate, Incognito, інкогніто, інкогнито";

        // Після стількох хвилин без введення користувача за екраном немає — знімати нічого
        public static readonly TimeSpan MaxIdle = TimeSpan.FromMinutes(2);

        public static string[] ParseExcluded(string? text) =>
            (text ?? string.Empty)
                .Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

        public static bool IsExcluded(string? app, string? title, string? excluded)
        {
            // Без програми у фокусі (заблокований екран, робочий стіл входу) не знімаємо
            if (string.IsNullOrWhiteSpace(app)) return true;
            var words = ParseExcluded(excluded);
            return words.Any(w =>
                app.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                (title?.Contains(w, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        // Чи пора робити наступний знімок
        public static bool IsDue(DateTime now, DateTime lastShotAt, DateTime lastInput, int minutes) =>
            now - lastInput <= MaxIdle && now - lastShotAt >= TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(15);
    }
}
