using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FocusTracker.App.Views;
using FocusTracker.Domain;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Interop;


namespace FocusTracker.App
{
    public partial class MainWindow : Window
    {
        // Розділ меню: заголовок і вкладки (назва + як створити сторінку)
        private record Section(string Title, (string Tab, Func<UserControl> Create)[] Tabs);

        private static Section S(string title, params (string Tab, Func<UserControl> Create)[] tabs) => new(title, tabs);

        private readonly Dictionary<RadioButton, Section> _sections;
        private Section? _current;

        public MainWindow()
        {
            InitializeComponent();

            _sections = new()
            {
                [NavToday] = S("Сьогодні", ("", () => new TodayPage())),
                [NavStats] = S("Статистика", ("", () => new StatsPage())),
                [NavApps] = S("Застосунки", ("Програми", () => new ProgramsPage()), ("Обмеження", () => new RestrictionsPage())),
                [NavTasks] = S("Задачі й навички", ("Задачі", () => new TasksPage()), ("Навички", () => new SkillsPage())),
                [NavCoach] = S(AssistantInfo.Name, ("Чат", () => new JarvisPage()), ("Що я про тебе знаю", () => new CoachMemoryPage())),
                [NavSettings] = S("Налаштування", ("", () => new SettingsPage())),
            };
            NavCoach.Content = AssistantInfo.Name;

            SourceInitialized += (s, e) =>
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                HwndSource.FromHwnd(hwnd).AddHook(WindowProc);
            };

            NavToday.IsChecked = true;

            SizeChanged += (s, e) =>
            {
                MainBorder.Clip = new RectangleGeometry
                {
                    Rect = new Rect(0, 0, ActualWidth, ActualHeight),
                    RadiusX = 20,
                    RadiusY = 20
                };
            };
        }

        private void Nav_Checked(object sender, RoutedEventArgs e)
        {
            if (_sections != null && sender is RadioButton nav && _sections.TryGetValue(nav, out var section))
                ShowSection(section, 0);
        }

        private void ShowSection(Section section, int tab)
        {
            _current = section;
            PageTitleTextBlock.Text = section.Title;
            SectionTabs.Children.Clear();
            if (section.Tabs.Length > 1)
            {
                for (var i = 0; i < section.Tabs.Length; i++)
                {
                    var index = i;
                    var button = new RadioButton
                    {
                        Content = section.Tabs[i].Tab,
                        Style = (Style)FindResource("SectionTabStyle"),
                        IsChecked = i == tab,
                    };
                    button.Checked += (_, _) => { if (_current == section) MainContent.Content = section.Tabs[index].Create(); };
                    SectionTabs.Children.Add(button);
                }
            }
            MainContent.Content = section.Tabs[tab].Create();
        }

        // Перейти до розділу з коду (з головної, з повідомлення Коуча)
        public void Navigate(string section, int tab = 0)
        {
            var nav = section switch
            {
                "stats" => NavStats,
                "apps" => NavApps,
                "tasks" => NavTasks,
                "coach" => NavCoach,
                "settings" => NavSettings,
                _ => NavToday,
            };
            if (nav.IsChecked == true && _sections[nav] == _current)
                ShowSection(_current, tab);
            else
            {
                nav.IsChecked = true; // Nav_Checked покаже вкладку 0
                if (tab != 0) ShowSection(_sections[nav], tab);
            }
        }

        private void Minimize_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void ToggleMaximize_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Normal ? WindowState.Maximized : WindowState.Normal;
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);

            // Прячем окно вместо выхода, если не запрошено завершение явно
            if (!(Application.Current as App)?.IsExitRequested ?? false)
            {
                e.Cancel = true;
                Hide();
            }
        }

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
                DragMove();
        }

        public void ShowUpdateBanner(string version)
        {
            UpdateBannerText.Text = $"Доступна нова версія {version}. Застосунок перезапуститься на кілька секунд.";
            UpdateButton.IsEnabled = true;
            UpdateBanner.Visibility = Visibility.Visible;
        }

        private async void UpdateButton_Click(object sender, RoutedEventArgs e)
        {
            UpdateButton.IsEnabled = false;
            try
            {
                await ((App)Application.Current).InstallUpdateAsync(
                    percent => Dispatcher.Invoke(() => UpdateBannerText.Text = $"Завантаження оновлення… {percent}%"));
            }
            catch (Exception ex)
            {
                FocusTracker.App.Helpers.AppLog.Error("Не вдалося встановити оновлення", ex);
                UpdateBannerText.Text = $"Не вдалося оновити: {ex.Message}";
                UpdateButton.IsEnabled = true;
            }
        }

        // Відкрити чат Коуча з готовим текстом у полі введення
        public void OpenCoachWith(string text)
        {
            Navigate("coach");
            (MainContent.Content as JarvisPage)?.Prefill(text);
        }

        // Відкрити вікно на сторінці асистента (з повідомлення в кутку)
        public void ShowJarvis()
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
            Navigate("coach");
        }

        private const int WM_NCHITTEST = 0x0084;
        private const int HTLEFT = 10;
        private const int HTRIGHT = 11;
        private const int HTTOP = 12;
        private const int HTTOPLEFT = 13;
        private const int HTTOPRIGHT = 14;
        private const int HTBOTTOM = 15;
        private const int HTBOTTOMLEFT = 16;
        private const int HTBOTTOMRIGHT = 17;
        private const int HTCLIENT = 1;

        private IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_NCHITTEST)
            {
                Point mousePos = GetMousePosition(lParam);
                double edge = 8; // ширина зоны для resize

                if (mousePos.Y <= edge)
                {
                    if (mousePos.X <= edge)
                    {
                        handled = true;
                        return (IntPtr)HTTOPLEFT;
                    }
                    else if (mousePos.X >= ActualWidth - edge)
                    {
                        handled = true;
                        return (IntPtr)HTTOPRIGHT;
                    }
                    else
                    {
                        handled = true;
                        return (IntPtr)HTTOP;
                    }
                }
                else if (mousePos.Y >= ActualHeight - edge)
                {
                    if (mousePos.X <= edge)
                    {
                        handled = true;
                        return (IntPtr)HTBOTTOMLEFT;
                    }
                    else if (mousePos.X >= ActualWidth - edge)
                    {
                        handled = true;
                        return (IntPtr)HTBOTTOMRIGHT;
                    }
                    else
                    {
                        handled = true;
                        return (IntPtr)HTBOTTOM;
                    }
                }
                else if (mousePos.X <= edge)
                {
                    handled = true;
                    return (IntPtr)HTLEFT;
                }
                else if (mousePos.X >= ActualWidth - edge)
                {
                    handled = true;
                    return (IntPtr)HTRIGHT;
                }
            }

            return IntPtr.Zero;
        }

        private Point GetMousePosition(IntPtr lParam)
        {
            int x = (short)((uint)lParam & 0xFFFF);
            int y = (short)(((uint)lParam >> 16) & 0xFFFF);
            return PointFromScreen(new Point(x, y));
        }

    }
}
