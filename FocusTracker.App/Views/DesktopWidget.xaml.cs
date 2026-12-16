using FocusTracker.App.Helpers;
using FocusTracker.App.Jarvis;
using FocusTracker.App.Services;
using FocusTracker.Data;
using FocusTracker.Domain;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Media;
using System.Windows.Threading;

namespace FocusTracker.App.Views
{
    // Маленьке вікно на робочому столі. П'ять виглядів (налаштування WidgetStyle):
    // compact — час, % продуктивного, фокус і найближчий ліміт; focus — таймер фокус-режиму;
    // coach — задачі на сьогодні й остання порада Коуча; day — день цілком; strip — один рядок.
    public partial class DesktopWidget : Window
    {
        public static readonly string[] Styles = { "compact", "focus", "coach", "day", "strip" };

        public record AppRow(string Name, string Time, double BarWidth, Brush Color);
        public record LimitRow(string Name, string Left, Brush Color);

        private const double DayBarMax = 140;

        private readonly SettingsStore _settings;
        private readonly FocusMode _focus;
        private readonly CloudAssistant _cloud;
        private readonly WidgetDataSource _data = new();
        private readonly DispatcherTimer _dataTimer;
        private readonly DispatcherTimer _clockTimer;
        private readonly DispatcherTimer _placeRetries;
        private int _placeRetryCount;
        private bool _dragging;
        private string _style = "compact";
        private bool _refreshing;
        private readonly DispatcherTimer _hoverTimer;
        private bool _hideOnHover;
        private bool _faded;

        public event Action? OpenRequested;

        public DesktopWidget()
        {
            InitializeComponent();
            _settings = App.Services.GetRequiredService<SettingsStore>();
            _focus = App.Services.GetRequiredService<FocusMode>();
            _cloud = App.Services.GetRequiredService<CloudAssistant>();

            _dataTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _dataTimer.Tick += async (_, _) => await RefreshAsync();
            // Таймер фокусу йде щосекунди лише у вигляді «Фокус-таймер»
            _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _clockTimer.Tick += (_, _) => UpdateFocus();

            // Курсор стежимо самі: коли вікно пропускає кліки, подій миші воно вже не отримує
            _hoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            _hoverTimer.Tick += (_, _) => CheckHover();

            ApplyTopmost(_settings.Current.WidgetTopmost);
            ApplyHideOnHover(_settings.Current.WidgetHideOnHover);
            ApplyStyle(_settings.Current.WidgetStyle);
            _focus.Changed += OnFocusChanged;

            // Ставимо на збережене місце ще до показу, щоб вікно не стрибало
            WindowStartupLocation = WindowStartupLocation.Manual;
            if (_settings.Current is { WidgetLeft: { } x, WidgetTop: { } y })
            {
                Left = x;
                Top = y;
            }

            Loaded += async (_, _) =>
            {
                PlaceOnScreen();
                _dataTimer.Start();
                await RefreshAsync();
            };
            ContentRendered += (_, _) => PlaceOnScreen();

            // Після входу у Windows екрани й масштаб можуть з'явитися пізніше за автозапуск, а при зміні
            // роздільності Windows сама переставляє вікна. Повертаємо віджет на збережене місце.
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
            _placeRetries = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            _placeRetries.Tick += (_, _) =>
            {
                PlaceOnScreen();
                if (++_placeRetryCount >= 6) _placeRetries.Stop();
            };
            _placeRetries.Start();

            Closed += (_, _) =>
            {
                _dataTimer.Stop();
                _clockTimer.Stop();
                _placeRetries.Stop();
                _hoverTimer.Stop();
                _focus.Changed -= OnFocusChanged;
                Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            };
        }

        public void ApplyTopmost(bool topmost)
        {
            Topmost = topmost;
            TopmostItem.IsChecked = topmost;
        }

        public void ApplyHideOnHover(bool enabled)
        {
            _hideOnHover = enabled;
            HideOnHoverItem.IsChecked = enabled;
            if (enabled) _hoverTimer.Start();
            else
            {
                _hoverTimer.Stop();
                SetFaded(false);
            }
        }

        // Курсор над віджетом → плавно зникає і стає «прозорим» для кліків; курсор пішов або
        // натиснуто Ctrl → повертається. Під час перетягування й відкритого меню не зникає.
        private void CheckHover()
        {
            if (!IsLoaded || !IsVisible) return;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero || !GetCursorPos(out var p) || !GetWindowRect(hwnd, out var r)) return;
            var inside = p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom;
            var ctrl = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
            var menuOpen = ContextMenu?.IsOpen == true;
            SetFaded(inside && !ctrl && !_dragging && !menuOpen);
        }

        private void SetFaded(bool faded)
        {
            if (faded == _faded) return;
            _faded = faded;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                var ex = GetWindowLong(hwnd, GWL_EXSTYLE);
                SetWindowLong(hwnd, GWL_EXSTYLE, faded ? ex | WS_EX_TRANSPARENT : ex & ~WS_EX_TRANSPARENT);
            }
            var fade = new DoubleAnimation(faded ? 0 : 1, TimeSpan.FromMilliseconds(faded ? 180 : 280))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            BeginAnimation(OpacityProperty, fade);
        }

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x20;
        private const int VK_CONTROL = 0x11;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

        public void ApplyStyle(string? style)
        {
            var next = style != null && Styles.Contains(style) ? style : "compact";
            var changed = next != _style;
            _style = next;

            CompactView.Visibility = Show("compact");
            FocusView.Visibility = Show("focus");
            CoachView.Visibility = Show("coach");
            DayView.Visibility = Show("day");
            StripView.Visibility = Show("strip");
            foreach (var item in StyleMenu.Items.OfType<MenuItem>())
                item.IsChecked = (string)item.Tag == _style;

            if (_style == "focus") _clockTimer.Start(); else _clockTimer.Stop();
            if (changed && IsLoaded) _ = RefreshAsync();
        }

        private Visibility Show(string style) => _style == style ? Visibility.Visible : Visibility.Collapsed;

        private void OnFocusChanged() => Dispatcher.BeginInvoke(new Action(UpdateFocus));

        public async Task RefreshAsync()
        {
            if (_refreshing) return;
            _refreshing = true;
            try
            {
                await _data.RefreshAsync(needsCloud: _style is "compact" or "coach" or "day");
                Render();
            }
            catch (Exception ex)
            {
                AppLog.Error("Віджет: не вдалося оновити дані", ex);
            }
            finally
            {
                _refreshing = false;
            }
        }

        private void Render()
        {
            var total = _data.TotalMinutes;
            var percent = total > 0 ? $"{Math.Round(_data.ProductiveMinutes * 100 / total)}%" : "—";
            var caption = $"активно · {percent} продуктивно";
            var sleep = _data.SleepMinutes is { } sl ? $"{sl / 60} год {sl % 60:00}" : "—";
            var steps = _data.Steps is { } st ? st.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("uk-UA")) : "—";
            UpdatedText.Text = DateTime.Now.ToString("HH:mm");

            CompactTotal.Text = Short(total);
            CompactCaption.Text = caption;
            CompactSleep.Text = sleep;
            CompactSteps.Text = steps;
            // Ліміт на головному вигляді — лише коли він близько
            var nearest = _data.Limits.FirstOrDefault(l => l.LeftMinutes <= 30);
            CompactLimit.Text = nearest == null ? "" : LimitText(nearest);
            CompactLimit.Visibility = nearest == null ? Visibility.Collapsed : Visibility.Visible;

            CoachXp.Text = _data.XpToday > 0 ? $"{_data.TasksDone} / {_data.TasksTotal} · +{_data.XpToday} XP" : $"{_data.TasksDone} / {_data.TasksTotal}";
            CoachTasks.ItemsSource = _data.Tasks;
            CoachNoTasks.Visibility = _data.Tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            CoachNoteText.Text = _data.CoachText != null ? $"{AssistantInfo.Name}: {_data.CoachText}" : "";
            CoachNote.Visibility = _data.CoachText != null ? Visibility.Visible : Visibility.Collapsed;

            DayTotal.Text = Short(total);
            DayCaption.Text = caption;
            FillBar(DayBar);
            DaySleep.Text = sleep;
            DaySteps.Text = steps;
            DayTasks.Text = $"{_data.TasksDone} / {_data.TasksTotal}";
            var top = Math.Max(_data.TopApps.FirstOrDefault()?.Minutes ?? 1, 1);
            DayApps.ItemsSource = _data.TopApps
                .Select(a => new AppRow(a.Name, Short(a.Minutes), Math.Max(4, a.Minutes / top * DayBarMax), CategoryBrush(a.Category)))
                .ToList();
            DayLimits.ItemsSource = _data.Limits.Take(3)
                .Select(l => new LimitRow(l.Name, l.LeftMinutes >= 1 ? Format(Math.Floor(l.LeftMinutes)) : "вичерпано",
                    l.LeftMinutes <= 10 ? Res("WRed") : Brushes.White))
                .ToList();
            DayLimitsPanel.Visibility = _data.Limits.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            StripTotal.Text = $"{(int)total / 60}:{(int)total % 60:00}";
            StripTasks.Text = $"{_data.TasksDone}/{_data.TasksTotal}";
            StripTasksBox.Visibility = _data.TasksTotal > 0 ? Visibility.Visible : Visibility.Collapsed;
            var stripLimit = _data.Limits.Where(l => l.LeftMinutes <= 30).OrderBy(l => l.LeftMinutes).FirstOrDefault();
            StripLimit.Text = stripLimit == null ? "" : $"{Math.Max(0, (int)stripLimit.LeftMinutes)}′";
            StripLimitBox.Visibility = stripLimit == null ? Visibility.Collapsed : Visibility.Visible;

            UpdateFocus();
        }

        private void UpdateFocus()
        {
            var active = _focus.IsActive && _focus.Until is not null;
            var until = _focus.Until ?? DateTime.Now;
            var left = until - DateTime.Now;
            if (left < TimeSpan.Zero) left = TimeSpan.Zero;
            var leftMinutes = (int)Math.Ceiling(left.TotalMinutes);

            CompactFocus.Text = active ? $"Фокус ще {Format(leftMinutes)} · до {until:HH:mm}" : "";
            CompactFocus.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            DayFocus.Text = CompactFocus.Text;
            DayFocus.Visibility = CompactFocus.Visibility;
            StripFocus.Text = left.TotalHours >= 1 ? left.ToString(@"h\:mm\:ss") : left.ToString(@"mm\:ss");
            StripFocusBox.Visibility = active ? Visibility.Visible : Visibility.Collapsed;

            double fraction;
            if (active)
            {
                FocusTimer.Text = left.TotalHours >= 1 ? left.ToString(@"h\:mm\:ss") : left.ToString(@"mm\:ss");
                FocusUntil.Text = $"до {until:HH:mm}";
                FocusReason.Text = string.IsNullOrWhiteSpace(_focus.Reason) ? "Фокус-режим" : _focus.Reason;
                FocusBlocked.Text = $"Заблоковано: {string.Join(", ", _focus.BlockedApps)}";
                FocusBlocked.Visibility = Visibility.Visible;
                AskFocusButton.Visibility = Visibility.Collapsed;
                var started = _focus.Started ?? DateTime.Now;
                var length = (until - started).TotalSeconds;
                fraction = length > 0 ? Math.Clamp(left.TotalSeconds / length, 0, 1) : 0;
            }
            else
            {
                FocusTimer.Text = Short(_data.TotalMinutes);
                FocusUntil.Text = "вимкнено";
                FocusReason.Text = "активно сьогодні";
                FocusBlocked.Visibility = Visibility.Collapsed;
                AskFocusButton.Visibility = _cloud.IsActive ? Visibility.Visible : Visibility.Collapsed;
                fraction = _data.TotalMinutes > 0 ? _data.ProductiveMinutes / _data.TotalMinutes : 0;
            }
            FocusDoneCol.Width = new GridLength(fraction, GridUnitType.Star);
            FocusLeftCol.Width = new GridLength(1 - fraction, GridUnitType.Star);
        }

        private void FillBar(Grid bar)
        {
            bar.Children.Clear();
            bar.ColumnDefinitions.Clear();
            var parts = new[]
            {
                (_data.ProductiveMinutes, "WGreen"),
                (_data.NeutralMinutes, "WYellow"),
                (_data.UnproductiveMinutes, "WRed"),
            };
            var any = parts.Sum(p => p.Item1) > 0;
            for (var i = 0; i < parts.Length; i++)
            {
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(any ? parts[i].Item1 : 1, GridUnitType.Star) });
                var cell = new Border
                {
                    Background = Res(parts[i].Item2),
                    CornerRadius = new CornerRadius(i == 0 ? 3 : 0, i == 2 ? 3 : 0, i == 2 ? 3 : 0, i == 0 ? 3 : 0),
                    Margin = new Thickness(i == 0 ? 0 : 1, 0, i == 2 ? 0 : 1, 0),
                };
                Grid.SetColumn(cell, i);
                bar.Children.Add(cell);
            }
            bar.Opacity = any ? 1 : 0.25;
        }

        private static string LimitText(WidgetLimit limit)
        {
            var left = (int)Math.Floor(limit.LeftMinutes);
            return left > 0 ? $"Ліміт {limit.Name}: залишилось {Format(left)}" : $"Ліміт {limit.Name} вичерпано";
        }

        private Brush Res(string key) => (Brush)FindResource(key);

        private Brush CategoryBrush(string? category) => Res(category switch
        {
            "Продуктивні" => "WGreen",
            "Суміжні" => "WYellow",
            "Непродуктивні" => "WRed",
            _ => "WSoft",
        });

        private static string Format(double minutes)
        {
            var m = (int)Math.Round(Math.Max(minutes, 0));
            return m >= 60 ? $"{m / 60} год {m % 60:00} хв" : $"{m} хв";
        }

        private static string Short(double minutes)
        {
            var m = (int)Math.Round(Math.Max(minutes, 0));
            return $"{m / 60}:{m % 60:00}";
        }

        private void OnDisplayChanged(object? sender, EventArgs e) =>
            Dispatcher.BeginInvoke(new Action(PlaceOnScreen), DispatcherPriority.Background);

        // Збережене місце, якщо воно на якомусь екрані; інакше правий нижній кут. Збережене місце
        // не стираємо: якщо екран ще не готовий (одразу після входу), наступна спроба поверне віджет туди.
        private void PlaceOnScreen()
        {
            if (_dragging) return;
            var s = _settings.Current;
            if (s.WidgetLeft is { } x && s.WidgetTop is { } y && IsOnScreen(x, y))
            {
                if (Math.Abs(Left - x) > 0.5 || Math.Abs(Top - y) > 0.5)
                {
                    Left = x;
                    Top = y;
                }
                return;
            }

            var area = SystemParameters.WorkArea;
            Left = area.Right - Math.Max(ActualWidth, 270) - 24;
            Top = area.Bottom - Math.Max(ActualHeight, 150) - 24;
        }

        // Хоча б кут 40×40 видно на одному з моніторів (координати WPF → пікселі екрана)
        private bool IsOnScreen(double x, double y)
        {
            var source = PresentationSource.FromVisual(this);
            var scaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1;
            var scaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1;
            var corner = new System.Drawing.Rectangle((int)(x * scaleX), (int)(y * scaleY), (int)(40 * scaleX), (int)(40 * scaleY));
            return System.Windows.Forms.Screen.AllScreens.Any(screen => screen.Bounds.Contains(corner));
        }

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount > 1 || e.ButtonState != MouseButtonState.Pressed) return;
            if (IsInsideButton(e.OriginalSource as DependencyObject)) return;
            _dragging = true;
            try { DragMove(); }
            finally { _dragging = false; }
            _placeRetries.Stop();
            // DragMove повертається, коли кнопку відпустили — запам'ятовуємо нове місце
            var (left, top) = (Left, Top);
            if (_settings.Current.WidgetLeft == left && _settings.Current.WidgetTop == top) return;
            try
            {
                _settings.Update(s =>
                {
                    s.WidgetLeft = left;
                    s.WidgetTop = top;
                });
            }
            catch (Exception ex)
            {
                AppLog.Error("Віджет: не вдалося зберегти положення", ex);
            }
        }

        private static bool IsInsideButton(DependencyObject? element)
        {
            while (element != null)
            {
                if (element is Button) return true;
                element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
            }
            return false;
        }

        private void Window_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (!IsInsideButton(e.OriginalSource as DependencyObject)) OpenRequested?.Invoke();
        }

        private void Open_Click(object sender, RoutedEventArgs e) => OpenRequested?.Invoke();

        private void AskFocus_Click(object sender, RoutedEventArgs e)
        {
            OpenRequested?.Invoke();
            (Application.Current.MainWindow as MainWindow)?.OpenCoachWith("Постав мені фокус-режим на 1 годину: ");
        }

        private void Style_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem { Tag: string style })
                _settings.Update(s => s.WidgetStyle = style);
        }

        private void Topmost_Click(object sender, RoutedEventArgs e)
        {
            var topmost = TopmostItem.IsChecked;
            _settings.Update(s => s.WidgetTopmost = topmost);
        }

        private void HideOnHover_Click(object sender, RoutedEventArgs e)
        {
            var enabled = HideOnHoverItem.IsChecked;
            _settings.Update(s => s.WidgetHideOnHover = enabled);
        }

        private void Hide_Click(object sender, RoutedEventArgs e) =>
            _settings.Update(s => s.WidgetEnabled = false);
    }
}
