using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace FocusTracker.Domain
{
    // Сайти в браузері як окремі «програми»: за заголовком вікна браузера визначаємо відомий сайт
    // («Відео - YouTube - Google Chrome» → YouTube). Назва сайту — як у статистиці телефона,
    // тож обмеження й фокус-режим для «YouTube» діють і на телефоні, і на сайт у браузері.
    public static class SiteDetector
    {
        public static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase)
        {
            "chrome", "msedge", "firefox", "opera", "opera_gx", "brave", "vivaldi", "yandex", "browser", "arc", "zen",
        };

        // Як сайт підписує вкладку → назва в статистиці
        private static readonly (string Marker, string Site)[] Known =
        {
            ("YouTube", "YouTube"),
            ("Twitch", "Twitch"),
            ("Netflix", "Netflix"),
            ("Instagram", "Instagram"),
            ("Facebook", "Facebook"),
            ("TikTok", "TikTok"),
            ("Reddit", "Reddit"),
            ("X", "X"),
            ("Twitter", "X"),
            ("Discord", "Discord"),
            ("Telegram", "Telegram"),
            ("Telegram Web", "Telegram"),
            ("WhatsApp", "WhatsApp"),
            ("Pinterest", "Pinterest"),
            ("Steam", "Steam"),
            ("Kick", "Kick"),
            ("LinkedIn", "LinkedIn"),
            ("Djinni", "Djinni"),
            ("DOU", "DOU"),
            ("Work.ua", "Work.ua"),
            ("robota.ua", "robota.ua"),
            ("Indeed", "Indeed"),
            ("Glassdoor", "Glassdoor"),
            ("GitHub", "GitHub"),
            ("GitLab", "GitLab"),
            ("Stack Overflow", "Stack Overflow"),
            ("Habr", "Habr"),
            ("Хабр", "Habr"),
            ("Medium", "Medium"),
            ("Wikipedia", "Wikipedia"),
            ("Вікіпедія", "Wikipedia"),
            ("Википедия", "Wikipedia"),
            ("Gmail", "Gmail"),
            ("Google Docs", "Google Docs"),
            ("Google Документи", "Google Docs"),
            ("Google Sheets", "Google Sheets"),
            ("Google Таблиці", "Google Sheets"),
            ("Google Drive", "Google Drive"),
            ("Google Диск", "Google Drive"),
            ("Google Calendar", "Google Calendar"),
            ("Google Search", "Google"),
            ("Пошук Google", "Google"),
            ("Поиск в Google", "Google"),
            ("ChatGPT", "ChatGPT"),
            ("Claude", "Claude"),
            ("Gemini", "Gemini"),
            ("Notion", "Notion"),
            ("Coursera", "Coursera"),
            ("Udemy", "Udemy"),
            ("KodeKloud", "KodeKloud"),
            ("Microsoft Learn", "Microsoft Learn"),
            ("AWS", "AWS"),
            ("Azure", "Azure"),
            ("Docker Hub", "Docker Hub"),
            ("Kubernetes", "Kubernetes"),
            ("Jira", "Jira"),
            ("Confluence", "Confluence"),
            ("Supabase", "Supabase"),
        };

        private static readonly Regex Counter = new(@"^\(\d+\+?\)\s*|\s*\(\d+\+?\)$", RegexOptions.Compiled);

        private static readonly string[] Separators = { " - ", " – ", " — ", " | ", " · " };

        public static bool IsBrowser(string processName) => Browsers.Contains(processName);

        public static readonly HashSet<string> SiteNames = new(Known.Select(k => k.Site), StringComparer.OrdinalIgnoreCase);

        public static bool IsSite(string appName) => SiteNames.Contains(appName);

        // Адреси відомих сайтів → та сама назва, що й за заголовком (і на телефоні)
        private static readonly (string Host, string Site)[] KnownHosts =
        {
            ("youtube.com", "YouTube"), ("youtu.be", "YouTube"),
            ("twitch.tv", "Twitch"),
            ("netflix.com", "Netflix"),
            ("instagram.com", "Instagram"),
            ("facebook.com", "Facebook"),
            ("tiktok.com", "TikTok"),
            ("reddit.com", "Reddit"),
            ("x.com", "X"), ("twitter.com", "X"),
            ("discord.com", "Discord"),
            ("web.telegram.org", "Telegram"),
            ("web.whatsapp.com", "WhatsApp"),
            ("pinterest.com", "Pinterest"),
            ("store.steampowered.com", "Steam"), ("steamcommunity.com", "Steam"),
            ("kick.com", "Kick"),
            ("9gag.com", "9GAG"),
            ("threads.net", "Threads"), ("threads.com", "Threads"),
            ("megogo.net", "Megogo"),
            ("sweet.tv", "Sweet.tv"),
            ("linkedin.com", "LinkedIn"),
            ("djinni.co", "Djinni"),
            ("dou.ua", "DOU"),
            ("work.ua", "Work.ua"),
            ("robota.ua", "robota.ua"),
            ("indeed.com", "Indeed"),
            ("glassdoor.com", "Glassdoor"),
            ("github.com", "GitHub"),
            ("gitlab.com", "GitLab"),
            ("stackoverflow.com", "Stack Overflow"),
            ("habr.com", "Habr"),
            ("medium.com", "Medium"),
            ("wikipedia.org", "Wikipedia"),
            ("mail.google.com", "Gmail"),
            ("drive.google.com", "Google Drive"),
            ("calendar.google.com", "Google Calendar"),
            ("gemini.google.com", "Gemini"),
            ("chatgpt.com", "ChatGPT"), ("chat.openai.com", "ChatGPT"),
            ("claude.ai", "Claude"),
            ("notion.so", "Notion"), ("notion.site", "Notion"),
            ("coursera.org", "Coursera"),
            ("udemy.com", "Udemy"),
            ("kodekloud.com", "KodeKloud"),
            ("learn.microsoft.com", "Microsoft Learn"),
            ("aws.amazon.com", "AWS"),
            ("portal.azure.com", "Azure"), ("azure.microsoft.com", "Azure"),
            ("hub.docker.com", "Docker Hub"),
            ("kubernetes.io", "Kubernetes"),
            ("supabase.com", "Supabase"),
        };

        // Адреса сайту за його назвою — для значка сайту (favicon), коли розширення браузера його не передало
        public static string? HostFor(string site)
        {
            foreach (var (host, name) in KnownHosts)
                if (string.Equals(name, site, StringComparison.OrdinalIgnoreCase)) return host;
            return site switch
            {
                "Google" => "www.google.com",
                "Google Docs" or "Google Sheets" => "docs.google.com",
                _ => LooksLikeDomain(site) ? site.ToLowerInvariant() : null
            };
        }

        // Другорівневі зони, як-от com.ua чи co.uk: сайт тоді — три останні частини адреси
        private static readonly HashSet<string> SecondLevelZones = new(StringComparer.OrdinalIgnoreCase)
        {
            "com", "co", "org", "net", "gov", "edu", "ac", "in", "biz", "ltd", "kiev", "kyiv", "kharkov", "kharkiv", "lviv", "od", "dp",
        };

        private static readonly Regex DomainLike = new(@"^[a-z0-9-]+(\.[a-z0-9-]+)+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Назва, схожа на адресу сайту (example.com) — так рахуються сайти, невідомі за списком
        public static bool LooksLikeDomain(string name) => DomainLike.IsMatch(name) && name.Any(char.IsLetter);

        // Сайт за адресою вкладки (з розширення браузера): відомий сайт — під своєю назвою,
        // інший — під доменом (example.com). null для службових сторінок браузера та локальних адрес.
        public static string? FromUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
            if (uri.HostNameType != UriHostNameType.Dns || uri.IsLoopback) return null;

            var host = uri.Host.ToLowerInvariant().TrimEnd('.');
            if (!host.Contains('.')) return null;

            foreach (var (known, site) in KnownHosts)
                if (host == known || host.EndsWith("." + known, StringComparison.Ordinal))
                    return site;

            var path = uri.AbsolutePath;
            if (host == "docs.google.com")
                return path.StartsWith("/spreadsheets") ? "Google Sheets" : "Google Docs";
            if (host.EndsWith(".atlassian.net", StringComparison.Ordinal))
                return path.StartsWith("/wiki") ? "Confluence" : "Jira";

            var domain = RegistrableDomain(host);
            if (domain.StartsWith("google.", StringComparison.Ordinal)) return "Google";
            return domain;
        }

        private static string RegistrableDomain(string host)
        {
            var labels = host.Split('.');
            var take = labels.Length >= 3 && labels[^1].Length == 2 && SecondLevelZones.Contains(labels[^2]) ? 3 : 2;
            return string.Join('.', labels[^Math.Min(take, labels.Length)..]);
        }

        // Чи вкладка, про яку повідомило розширення, — та, що зараз у вікні браузера у фокусі.
        // Заголовок вікна починається з назви вкладки («Назва - Google Chrome»); GetWindowText
        // обрізає довгі заголовки, тому порівнюємо лише початок.
        public static bool TitleMatches(string windowTitle, string tabTitle)
        {
            if (string.IsNullOrWhiteSpace(windowTitle)) return false;
            if (string.IsNullOrWhiteSpace(tabTitle)) return true;
            var prefix = tabTitle.Trim();
            if (prefix.Length > 80) prefix = prefix[..80];
            return windowTitle.TrimStart().StartsWith(prefix, StringComparison.Ordinal);
        }

        // Назва сайту з заголовка вікна браузера або null, якщо сайт невідомий
        public static string? Detect(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return null;

            // Частини заголовка; остання зазвичай — назва браузера, передостання — сайт.
            // Лічильники сповіщень на кшталт «(3) YouTube» відкидаємо.
            var parts = title.Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (var i = parts.Length - 1; i >= 0; i--)
            {
                var part = Counter.Replace(parts[i], "");
                foreach (var (marker, site) in Known)
                    if (string.Equals(part, marker, StringComparison.OrdinalIgnoreCase))
                        return site;
            }
            return null;
        }
    }
}
