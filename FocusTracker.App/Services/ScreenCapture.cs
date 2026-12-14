using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FocusTracker.App.Services
{
    // Знімок монітора з активним вікном, зменшений до MaxWidth і стиснутий у JPEG (~60–150 КБ).
    // Викликати з UI-потоку: зображення WPF створюються й кодуються там.
    public static class ScreenCapture
    {
        public const int MaxWidth = 1280;
        private const int JpegQuality = 55;

        public static byte[]? CaptureActiveMonitor()
        {
            var window = GetForegroundWindow();
            var monitor = MonitorFromWindow(window, MONITOR_DEFAULTTOPRIMARY);
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(monitor, ref info)) return null;
            var r = info.rcMonitor;
            int width = r.Right - r.Left, height = r.Bottom - r.Top;
            if (width <= 0 || height <= 0) return null;

            var screenDc = GetDC(IntPtr.Zero);
            var memoryDc = CreateCompatibleDC(screenDc);
            var bitmap = CreateCompatibleBitmap(screenDc, width, height);
            var old = SelectObject(memoryDc, bitmap);
            try
            {
                if (!BitBlt(memoryDc, 0, 0, width, height, screenDc, r.Left, r.Top, SRCCOPY | CAPTUREBLT)) return null;
                // Картинку з DC треба вийняти, інакше її не можна прочитати
                SelectObject(memoryDc, old);
                old = IntPtr.Zero;

                var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                BitmapSource scaled = source;
                if (width > MaxWidth)
                {
                    var scale = (double)MaxWidth / width;
                    scaled = new TransformedBitmap(source, new ScaleTransform(scale, scale));
                }

                var encoder = new JpegBitmapEncoder { QualityLevel = JpegQuality };
                encoder.Frames.Add(BitmapFrame.Create(scaled));
                using var stream = new MemoryStream();
                encoder.Save(stream);
                return stream.ToArray();
            }
            finally
            {
                if (old != IntPtr.Zero) SelectObject(memoryDc, old);
                DeleteDC(memoryDc);
                DeleteObject(bitmap);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private const uint MONITOR_DEFAULTTOPRIMARY = 1;
        private const int SRCCOPY = 0x00CC0020;
        private const int CAPTUREBLT = 0x40000000;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dest, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    }
}
