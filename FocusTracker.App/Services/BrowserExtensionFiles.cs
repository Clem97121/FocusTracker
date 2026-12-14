using FocusTracker.App.Helpers;
using System;
using System.IO;
using System.Linq;

namespace FocusTracker.App.Services
{
    // Файли розширення браузера лежать поруч із програмою, але папка програми змінюється
    // з кожним оновленням. Браузер тримає розпаковане розширення за шляхом, тож копіюємо його
    // в постійну папку даних і звідти встановлюємо («Завантажити розпаковане»).
    public static class BrowserExtensionFiles
    {
        public static string Folder { get; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FocusTracker", "BrowserExtension");

        private static string Source => Path.Combine(AppContext.BaseDirectory, "BrowserExtension");

        // Оновлює копію розширення, якщо в новій версії програми воно змінилось
        public static void Install()
        {
            try
            {
                if (!Directory.Exists(Source)) return;
                foreach (var file in Directory.EnumerateFiles(Source, "*", SearchOption.AllDirectories))
                {
                    var target = Path.Combine(Folder, Path.GetRelativePath(Source, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    if (File.Exists(target) && File.ReadAllBytes(target).SequenceEqual(File.ReadAllBytes(file))) continue;
                    File.Copy(file, target, overwrite: true);
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("Не вдалося скопіювати розширення браузера", ex);
            }
        }
    }
}
