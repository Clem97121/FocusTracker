using FocusTracker.Domain;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FocusTracker.Core.Services
{
    // Зв'язок із розширенням FocusTracker для Chrome/Edge (папка BrowserExtension).
    // Розширення підключається по WebSocket до ws://localhost:47615/ws і повідомляє адресу
    // й назву активної вкладки; програма у відповідь може попросити закрити вкладку.
    // Приймаємо лише з'єднання від розширень (Origin chrome-extension://): сайти підключитись не можуть.
    public sealed class BrowserBridge : IDisposable
    {
        public const int Port = 47615;

        private sealed record TabInfo(int TabId, string Url, string Title, string? FavIconUrl, DateTime At);

        private sealed class Client
        {
            public required WebSocket Socket { get; init; }
            public TabInfo? Tab { get; set; }
            public SemaphoreSlim SendLock { get; } = new(1, 1);
        }

        private readonly ConcurrentDictionary<Guid, Client> _clients = new();
        private HttpListener? _listener;
        private CancellationTokenSource? _cts;

        // Остання вкладка, яку трекер упізнав через розширення: її й закриваємо при блокуванні
        private (Client Client, int TabId, string Site, DateTime At)? _lastMatch;

        public event Action<Exception>? Error;
        public event Action? StatusChanged;

        // Скільки браузерів з розширенням зараз підключено
        public int ConnectedCount => _clients.Count;

        // Адреса значка сайту з останньої вкладки цього сайту (від розширення), якщо була
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _favicons = new(StringComparer.OrdinalIgnoreCase);

        public string? FaviconFor(string site) => _favicons.TryGetValue(site, out var url) ? url : null;

        public bool IsListening => _listener?.IsListening == true;

        public void Start()
        {
            if (_listener != null) return;
            _cts = new CancellationTokenSource();
            var listener = new HttpListener();
            // localhost (а не 127.0.0.1 чи +) не потребує прав адміністратора
            listener.Prefixes.Add($"http://localhost:{Port}/");
            try
            {
                listener.Start();
            }
            catch (Exception ex)
            {
                Error?.Invoke(new InvalidOperationException($"Не вдалося відкрити порт {Port} для розширення браузера", ex));
                return;
            }
            _listener = listener;
            _ = AcceptLoopAsync(listener, _cts.Token);
        }

        private async Task AcceptLoopAsync(HttpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception) when (ct.IsCancellationRequested || !listener.IsListening)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Error?.Invoke(ex);
                    continue;
                }
                _ = HandleAsync(context, ct);
            }
        }

        private static bool IsExtensionOrigin(string? origin) =>
            origin != null && (origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
                               || origin.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase));

        private async Task HandleAsync(HttpListenerContext context, CancellationToken ct)
        {
            var request = context.Request;
            if (!request.IsWebSocketRequest || request.Url?.AbsolutePath != "/ws" || !IsExtensionOrigin(request.Headers["Origin"]))
            {
                context.Response.StatusCode = 403;
                context.Response.Close();
                return;
            }

            var id = Guid.NewGuid();
            try
            {
                var wsContext = await context.AcceptWebSocketAsync(null);
                var client = new Client { Socket = wsContext.WebSocket };
                _clients[id] = client;
                StatusChanged?.Invoke();
                await ReceiveLoopAsync(client, ct);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or HttpListenerException or ObjectDisposedException)
            {
                // Браузер закрили або перезапустили розширення — це нормально
            }
            catch (Exception ex)
            {
                Error?.Invoke(ex);
            }
            finally
            {
                if (_clients.TryRemove(id, out var removed))
                {
                    removed.Socket.Dispose();
                    StatusChanged?.Invoke();
                }
            }
        }

        private static async Task ReceiveLoopAsync(Client client, CancellationToken ct)
        {
            var buffer = new byte[8192];
            using var message = new MemoryStream();
            while (client.Socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await client.Socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await client.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    return;
                }
                message.Write(buffer, 0, result.Count);
                if (message.Length > 64 * 1024) return; // явно не наше повідомлення
                if (!result.EndOfMessage) continue;

                var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                Apply(client, text);
            }
        }

        private static void Apply(Client client, string text)
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (!root.TryGetProperty("type", out var type) || type.GetString() != "tab") return;
                client.Tab = new TabInfo(
                    root.TryGetProperty("tabId", out var tabId) && tabId.TryGetInt32(out var t) ? t : -1,
                    root.TryGetProperty("url", out var url) ? url.GetString() ?? "" : "",
                    root.TryGetProperty("title", out var title) ? title.GetString() ?? "" : "",
                    root.TryGetProperty("favIconUrl", out var icon) ? icon.GetString() : null,
                    DateTime.Now);
            }
            catch (JsonException)
            {
                // Невідомий формат — ігноруємо
            }
        }

        // Сайт вкладки у вікні браузера у фокусі. Matched = false, якщо жодне розширення не знає
        // цієї вкладки (розширення немає або воно ще не повідомило) — тоді визначаємо за заголовком.
        // Matched = true і Site = null — службова сторінка браузера (нова вкладка, налаштування).
        public (bool Matched, string? Site) Lookup(string windowTitle)
        {
            Client? best = null;
            TabInfo? bestTab = null;
            foreach (var client in _clients.Values)
            {
                var tab = client.Tab;
                if (tab == null || !SiteDetector.TitleMatches(windowTitle, tab.Title)) continue;
                // Кілька браузерів з однаковою вкладкою — беремо найсвіжіше повідомлення
                if (bestTab == null || tab.At > bestTab.At)
                {
                    best = client;
                    bestTab = tab;
                }
            }

            if (best == null || bestTab == null) return (false, null);
            var site = SiteDetector.FromUrl(bestTab.Url);
            if (site != null)
            {
                _lastMatch = (best, bestTab.TabId, site, DateTime.Now);
                if (!string.IsNullOrWhiteSpace(bestTab.FavIconUrl)) _favicons[site] = bestTab.FavIconUrl!;
            }
            return (true, site);
        }

        // Просить розширення закрити вкладку сайту, яку щойно бачив трекер.
        // false — розширення немає чи воно не відповідає: тоді закриваємо по-старому (Ctrl+W).
        public bool TryCloseTab(string site)
        {
            if (_lastMatch is not { } match
                || !string.Equals(match.Site, site, StringComparison.OrdinalIgnoreCase)
                || DateTime.Now - match.At > TimeSpan.FromSeconds(15)
                || match.Client.Socket.State != WebSocketState.Open)
                return false;

            _ = SendAsync(match.Client, JsonSerializer.Serialize(new { type = "close", tabId = match.TabId }));
            return true;
        }

        private async Task SendAsync(Client client, string json)
        {
            await client.SendLock.WaitAsync();
            try
            {
                var bytes = Encoding.UTF8.GetBytes(json);
                await client.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
            }
            catch (Exception ex)
            {
                Error?.Invoke(ex);
            }
            finally
            {
                client.SendLock.Release();
            }
        }

        public void Dispose()
        {
            _cts?.Cancel();
            try { _listener?.Close(); } catch (ObjectDisposedException) { }
            foreach (var client in _clients.Values)
                client.Socket.Abort();
            _clients.Clear();
        }
    }
}
