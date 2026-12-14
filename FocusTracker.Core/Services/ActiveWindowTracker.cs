using FocusTracker.Domain;
using FocusTracker.Domain.Interfaces;
using FocusTracker.Core.Helpers;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Timers;
using System.Threading.Tasks;

namespace FocusTracker.Core.Services
{
    public class ActiveWindowTracker
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        private readonly System.Timers.Timer _timer;
        private readonly Action<string, TimeSpan> _onTracked;
        private readonly IProgramService _programService;
        private readonly ProgramNameResolverService _resolver;

        private string _currentApp = "Unknown";
        private DateTime _lastCheckTime;

        // Процес, який зараз у фокусі
        public string CurrentApp => _currentApp;

        // Заголовок вікна у фокусі (сайт у браузері, файл у редакторі тощо)
        public string CurrentTitle { get; private set; } = string.Empty;

        // Браузер у фокусі (процес), якщо це браузер; CurrentApp тоді може бути сайтом
        public string? CurrentBrowser { get; private set; }

        // Розширення браузера (необов'язково): дає точний сайт активної вкладки
        public BrowserBridge? Extension { get; set; }

        // Помилки з фонового таймера (інакше вони губляться або валять процес)
        public event Action<Exception>? Error;

        public ActiveWindowTracker(
            Action<string, TimeSpan> onTracked,
            IProgramService programService,
            ProgramNameResolverService resolver,
            double interval = 1000)
        {
            _onTracked = onTracked;
            _programService = programService;
            _resolver = resolver;

            // AutoReset = false: наступний тік запускається лише після завершення поточного,
            // тож обробники не накладаються один на одного
            _timer = new System.Timers.Timer(interval) { AutoReset = false };
            _timer.Elapsed += async (s, e) =>
            {
                try
                {
                    await TimerElapsedAsync();
                }
                catch (Exception ex)
                {
                    Error?.Invoke(ex);
                }
                finally
                {
                    if (_running)
                        _timer.Start();
                }
            };
        }

        private volatile bool _running;

        public void Start()
        {
            _currentApp = GetActiveProcessName();
            _lastCheckTime = DateTime.Now;
            _running = true;
            _timer.Start();
        }

        public void Stop()
        {
            _running = false;
            _timer.Stop();
        }

        private async Task TimerElapsedAsync()
        {
            string activeApp = GetActiveProcessName();
            CurrentTitle = GetActiveWindowTitle();
            // Відомий сайт у браузері рахується окремо від браузера
            var browser = SiteDetector.IsBrowser(activeApp) ? activeApp : null;
            if (browser != null)
            {
                // Точна адреса від розширення браузера, якщо воно є; інакше — здогадка за заголовком
                var (matched, site) = Extension?.Lookup(CurrentTitle) ?? (false, null);
                if (!matched) site = SiteDetector.Detect(CurrentTitle);
                if (site != null) activeApp = site;
            }
            CurrentBrowser = browser;
            DateTime now = DateTime.Now;
            TimeSpan delta = now - _lastCheckTime;
            _lastCheckTime = now;

            _onTracked?.Invoke(_currentApp, delta);

            if (activeApp != _currentApp)
            {
                string exePath = GetActiveProcessPath();
                // У сайту немає свого exe: назва — сам сайт, значок — браузера
                string displayName = browser != null && activeApp != browser ? activeApp : _resolver.Resolve(activeApp, exePath);

                await _programService.UpdateDisplayNameIfNeededAsync(activeApp, displayName);

                var isSite = browser != null && activeApp != browser;
                if (isSite)
                {
                    // Значок сайту (favicon) завантажується у фоні, щоб не гальмувати трекер;
                    // якщо не вийшло — значок браузера, як раніше
                    var site = activeApp;
                    var browserIcon = string.IsNullOrWhiteSpace(exePath) ? null : IconExtractor.GetIconBytes(exePath);
                    var faviconUrl = Extension?.FaviconFor(site);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var icon = await FaviconFetcher.GetAsync(site, faviconUrl) ?? browserIcon;
                            if (icon != null) await _programService.UpdateIconIfNeededAsync(site, icon);
                        }
                        catch
                        {
                        }
                    });
                }
                else if (!string.IsNullOrWhiteSpace(exePath))
                {
                    var iconBytes = IconExtractor.GetIconBytes(exePath);
                    if (iconBytes != null)
                        await _programService.UpdateIconIfNeededAsync(activeApp, iconBytes);
                }

                _currentApp = activeApp;
            }
        }

        private string GetActiveProcessName()
        {
            IntPtr hWnd = GetForegroundWindow();
            GetWindowThreadProcessId(hWnd, out uint pid);

            try
            {
                var process = Process.GetProcessById((int)pid);
                return process.ProcessName;
            }
            catch
            {
                return "Unknown";
            }
        }

        private static string GetActiveWindowTitle()
        {
            var title = new StringBuilder(256);
            return GetWindowText(GetForegroundWindow(), title, title.Capacity) > 0 ? title.ToString() : string.Empty;
        }

        private string? GetActiveProcessPath()
        {
            IntPtr hWnd = GetForegroundWindow();
            GetWindowThreadProcessId(hWnd, out uint pid);

            try
            {
                var process = Process.GetProcessById((int)pid);
                return process.MainModule?.FileName;
            }
            catch
            {
                return null;
            }
        }
    }
}
