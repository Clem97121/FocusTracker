using System;
using System.Runtime.InteropServices;
using Velopack;

namespace FocusTracker.App
{
    public static class Program
    {
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern void SetCurrentProcessExplicitAppUserModelID(string appId);

        [STAThread]
        public static void Main(string[] args)
        {
            // Має бути найпершим: під час встановлення, оновлення й видалення Velopack
            // запускає exe з особливими аргументами й завершує процес тут
            VelopackApp.Build()
                .OnBeforeUninstallFastCallback(_ => App.RemoveFromStartup())
                .Run();

            // Сторож фокус-режиму — та сама програма в окремому процесі, без вікон
            if (args.Length > 0 && args[0] == Services.FocusWatchdog.WatchArg)
            {
                Services.FocusWatchdog.Run(args);
                return;
            }

            // Власний AppUserModelID: інакше панель задач бере іконку зі старого закешованого
            // ярлика Velopack і показує стару іконку замість іконки вікна
            try { SetCurrentProcessExplicitAppUserModelID("FocusTracker.App.v2"); } catch { }

            var app = new App();
            app.InitializeComponent();
            app.Run();
        }
    }
}
