using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Net.Http;
using FocusTracker.Domain;

namespace FocusTracker.Core.Helpers
{
    // Значок сайту (favicon) замість значка браузера. Береться адреса значка від розширення браузера,
    // а якщо її немає — /favicon.ico самого сайту. Завантажується прямо з сайту, раз на сайт за запуск.
    public static class FaviconFetcher
    {
        private const int Size = 32;
        private static readonly HttpClient Http = CreateClient();
        private static readonly ConcurrentDictionary<string, Task<byte[]?>> Cache = new(StringComparer.OrdinalIgnoreCase);

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) FocusTracker");
            return client;
        }

        public static Task<byte[]?> GetAsync(string site, string? faviconUrl) =>
            Cache.GetOrAdd(site + "|" + faviconUrl, _ => LoadAsync(site, faviconUrl));

        private static async Task<byte[]?> LoadAsync(string site, string? faviconUrl)
        {
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(faviconUrl)) candidates.Add(faviconUrl);
            var host = SiteDetector.HostFor(site);
            if (host != null)
            {
                candidates.Add($"https://{host}/favicon.ico");
                if (!host.StartsWith("www.", StringComparison.Ordinal) && host.Count(c => c == '.') == 1)
                    candidates.Add($"https://www.{host}/favicon.ico");
            }

            foreach (var url in candidates)
            {
                try
                {
                    var bytes = await DownloadAsync(url);
                    var png = bytes == null ? null : ToPng(bytes);
                    if (png != null) return png;
                }
                catch
                {
                    // Наступний варіант
                }
            }
            return null;
        }

        private static async Task<byte[]?> DownloadAsync(string url)
        {
            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var comma = url.IndexOf(',');
                return comma > 0 && url[..comma].Contains(";base64", StringComparison.OrdinalIgnoreCase)
                    ? Convert.FromBase64String(url[(comma + 1)..])
                    : null;
            }
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
            using var response = await Http.GetAsync(uri);
            if (!response.IsSuccessStatusCode) return null;
            var bytes = await response.Content.ReadAsByteArrayAsync();
            return bytes.Length is > 0 and < 512 * 1024 ? bytes : null;
        }

        // ICO, PNG, GIF, JPEG → PNG 32×32. SVG не підтримується — тоді null.
        private static byte[]? ToPng(byte[] data)
        {
            try
            {
                using var input = new MemoryStream(data);
                Image source;
                if (data.Length > 4 && data[0] == 0 && data[1] == 0 && data[2] == 1 && data[3] == 0)
                {
                    using var icon = new Icon(input, Size, Size);
                    source = icon.ToBitmap();
                }
                else
                {
                    source = Image.FromStream(input);
                }

                using (source)
                using (var bitmap = new Bitmap(Size, Size, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(bitmap))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.SmoothingMode = SmoothingMode.HighQuality;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(source, 0, 0, Size, Size);
                    }
                    using var output = new MemoryStream();
                    bitmap.Save(output, ImageFormat.Png);
                    return output.ToArray();
                }
            }
            catch
            {
                return null;
            }
        }
    }
}
