using System;
using System.Collections.Generic;
using System.Linq;
using FocusTracker.Domain.Models;

namespace FocusTracker.Domain
{
    // Початкові налаштування для щойно знайденої програми: очевидні випадки розкладаємо одразу,
    // без мережі й моделі. Решту (і все, що залежить від цілей) потім розкладає Коуч у хмарі —
    // його рішення приходять із синхронізацією й перемагають, поки користувач сам нічого не змінив.
    public static class ProgramDefaults
    {
        public const string Productive = "Продуктивні";
        public const string Unproductive = "Непродуктивні";
        public const string Neutral = "Суміжні";

        // Службові процеси Windows і фонові помічники: у «Застосунках» вони лише заважають
        private static readonly HashSet<string> ServiceProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "Idle", "LockApp", "LogonUI", "SearchHost", "SearchApp", "SearchUI", "ShellExperienceHost",
            "StartMenuExperienceHost", "TextInputHost", "ApplicationFrameHost", "dwm", "csrss", "winlogon",
            "rundll32", "dllhost", "consent", "sihost", "ctfmon", "RuntimeBroker", "SystemSettingsBroker",
            "ShellHost", "Widgets", "WidgetBoard", "PickerHost", "CredentialUIBroker", "OpenWith",
            "WerFault", "WerFaultSecure", "msiexec", "MoUsoCoreWorker", "TrustedInstaller", "UserOOBEBroker",
            "SecurityHealthSystray", "smartscreen", "conhost", "backgroundTaskHost", "ScreenClippingHost",
            "QuickAssist", "GameBarFTServer", "GameBar", "CrossDeviceResume", "unsecapp", "taskhostw",
        };

        // Частини назви, за якими видно інсталятор, оновлювач чи звіт про збій
        private static readonly string[] ServiceMarkers =
        {
            "setup", "installer", "uninstall", "updater", "update", "crashreport", "crashhandler", "bugreport", "helper",
        };

        private static readonly HashSet<string> ProductiveApps = new(StringComparer.OrdinalIgnoreCase)
        {
            // ПК
            "code", "devenv", "rider64", "idea64", "pycharm64", "webstorm64", "goland64", "clion64", "datagrip64",
            "WindowsTerminal", "powershell", "pwsh", "cmd", "wsl", "Docker Desktop", "lens", "postman", "insomnia",
            "dbeaver", "ssms", "notepad++", "sublime_text", "obsidian", "zed", "cursor", "windsurf", "mobaxterm",
            "putty", "winscp", "filezilla", "GitHubDesktop", "sourcetree", "fork", "anki",
            // Сайти й програми телефона
            "GitHub", "GitLab", "Stack Overflow", "Habr", "KodeKloud", "Microsoft Learn", "Coursera", "Udemy",
            "AWS", "Azure", "Docker Hub", "Kubernetes", "Jira", "Confluence", "Supabase", "Google Docs", "Google Sheets",
            "Notion", "Termux", "Duolingo",
        };

        private static readonly HashSet<string> UnproductiveApps = new(StringComparer.OrdinalIgnoreCase)
        {
            // ПК: ігри й лаунчери
            "steam", "steamwebhelper", "EpicGamesLauncher", "Battle.net", "RiotClientServices", "LeagueClient",
            "dota2", "cs2", "csgo", "valorant", "VALORANT-Win64-Shipping", "GTA5", "Minecraft",
            "OxygenNotIncluded", "Terraria", "RobloxPlayerBeta", "FortniteClient-Win64-Shipping", "Overwatch",
            "r5apex", "PUBG", "TslGame", "eldenring", "Cyberpunk2077", "witcher3", "Factorio", "RimWorldWin64",
            "Stardew Valley", "Hearthstone", "GenshinImpact", "Wow", "osu!",
            // Сайти й програми телефона
            "YouTube", "Twitch", "Netflix", "Instagram", "Facebook", "TikTok", "Reddit", "X", "Pinterest", "Steam",
            "Kick", "9GAG", "Snapchat", "Threads", "Megogo", "Sweet.tv",
        };

        public static bool LooksLikeService(string identifier)
        {
            if (string.IsNullOrWhiteSpace(identifier)) return false;
            if (ServiceProcesses.Contains(identifier)) return true;
            // Сайт з розширення браузера (example.com) — не службовий процес
            if (SiteDetector.LooksLikeDomain(identifier)) return false;
            var lower = identifier.ToLowerInvariant();
            // «Steam» та ігри не чіпаємо, навіть якщо в назві є «helper»: steamwebhelper — вікно самого Steam
            if (UnproductiveApps.Contains(identifier) || ProductiveApps.Contains(identifier)) return false;
            return ServiceMarkers.Any(lower.Contains);
        }

        public static string CategoryFor(string identifier)
        {
            if (ProductiveApps.Contains(identifier)) return Productive;
            if (UnproductiveApps.Contains(identifier)) return Unproductive;
            return Neutral;
        }

        // Нова програма з початковою категорією й прихованістю. SettingsUpdatedAt лишається null:
        // так налаштування з хмари (Коуч чи інший пристрій) перемагають цю здогадку.
        public static TrackedProgram Create(string identifier) => new()
        {
            Name = identifier,
            Identifier = identifier,
            Category = CategoryFor(identifier),
            IsTracked = true,
            IsHidden = LooksLikeService(identifier),
        };
    }
}
