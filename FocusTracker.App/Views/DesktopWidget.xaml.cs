using FocusTracker.App.Helpers;
using FocusTracker.Data;
using FocusTracker.Domain;
using FocusTracker.Domain.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace FocusTracker.App.Views
{
    // Маленьке вікно на робочому столі: час за комп'ютером, частка продуктивного, фокус і найближчий ліміт
    public partial class DesktopWidget : Window
    {
        private readonly SettingsStore _settings;
        private readonly FocusMode _focus;
        private readonly DispatcherTimer _timer;
        private bool _refreshing;

        public event Action? OpenRequested;

        public DesktopWidget()
        {
            InitializeComponent();
            _settings = App.Services.GetRequiredService<SettingsStore>();
            _focus = App.Services.GetRequiredService<FocusMode>();

            ApplyTopmost(_settings.Current.WidgetTopmost);
            _focus.Changed += OnFocusChanged;

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _timer.Tick += async (_, _) => await RefreshAsync();

            Loaded += async (_, _) =>
            {
                PlaceOnScreen();
                _timer.Start();
                await RefreshAsync();
            };
            Closed += (_, _) =>
            {
                _timer.Stop();
                _focus.Changed -= OnFocusChanged;
            };
        }

        public void ApplyTopmost(bool topmost)
        {
            Topmost = topmost;
            TopmostItem.IsChecked = topmost;
        }

        private void OnFocusChanged() => Dispatcher.BeginInvoke(new Action(UpdateFocus));

        public async Task RefreshAsync()
        {
            if (_refreshing) return;
            _refreshing = true;
            try
            {
                UpdateFocus();
                await LoadUsageAsync();
                await LoadNearestLimitAsync();
                UpdatedText.Text = DateTime.Now.ToString("HH:mm");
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

        private void UpdateFocus()
        {
            if (!_focus.IsActive || _focus.Until is not { } until)
            {
                FocusText.Visibility = Visibility.Collapsed;
                return;
            }
            var left = (int)Math.Ceiling((until - DateTime.Now).TotalMinutes);
            FocusText.Text = $"Фокус: залишилось {Format(left)} (до {until:HH:mm})";
            FocusText.Visibility = Visibility.Visible;
        }

        private async Task LoadUsageAsync()
        {
            var stats = await App.Services.GetRequiredService<IAppUsageStatService>().GetStatsForTodayAsync();
            var programs = (await App.Services.GetRequiredService<IProgramService>().GetAllAsync())
                .GroupBy(p => p.Identifier).ToDictionary(g => g.Key, g => g.First());

            double total = 0, prod = 0, neu = 0, unprod = 0;
            foreach (var g in stats.GroupBy(s => s.AppName))
            {
                var minutes = TimeSpan.FromTicks(g.Sum(s => s.TotalTime.Ticks)).TotalMinutes;
                if (minutes < 1) continue;
                total += minutes;
                switch (programs.GetValueOrDefault(g.Key)?.Category)
                {
                    case "Продуктивні": prod += minutes; break;
                    case "Суміжні": neu += minutes; break;
                    case "Непродуктивні": unprod += minutes; break;
                }
            }

            TotalText.Text = Format((int)Math.Round(total));
            ProdPercentText.Text = total > 0 ? $"{Math.Round(prod * 100 / total)}%" : "—";
            ProdPercentText.ToolTip = "Частка продуктивного часу";

            var any = prod + neu + unprod > 0;
            ProdCol.Width = new GridLength(any ? prod : 1, GridUnitType.Star);
            NeuCol.Width = new GridLength(any ? neu : 1, GridUnitType.Star);
            UnprodCol.Width = new GridLength(any ? unprod : 1, GridUnitType.Star);
            BalanceBar.Opacity = any ? 1 : 0.25;
        }

        // Ліміт «хв на день», до якого залишилось найменше (рахується від пробудження, всі пристрої)
        private async Task LoadNearestLimitAsync()
        {
            var restrictions = await App.Services.GetRequiredService<IRestrictionService>().GetAllAsync();
            var evaluator = App.Services.GetRequiredService<IRestrictionEvaluator>();

            var nearest = await Task.Run(() => restrictions
                .SelectMany(r => r.Rules
                    .Where(rule => rule.RuleType == "max_total_seconds")
                    .Select(rule => (Restriction: r, Max: int.TryParse(rule.Value, out var m) ? m : -1)))
                .Where(x => x.Max > 0)
                .Select(x =>
                {
                    var targets = x.Restriction.Targets
                        .Where(t => !string.IsNullOrWhiteSpace(t.Program?.Identifier))
                        .ToList();
                    if (targets.Count == 0) return null;
                    var used = evaluator.GetUsedMinutesToday(targets.Select(t => t.Program!.Identifier));
                    var name = targets[0].Program!.Title + (targets.Count > 1 ? $" +{targets.Count - 1}" : "");
                    return new { Name = name, Left = x.Max - used };
                })
                .Where(x => x != null)
                .OrderBy(x => x!.Left)
                .FirstOrDefault());

            if (nearest == null)
            {
                LimitText.Visibility = Visibility.Collapsed;
                return;
            }

            var left = (int)Math.Floor(nearest.Left);
            LimitText.Text = left > 0 ? $"Ліміт {nearest.Name}: залишилось {Format(left)}" : $"Ліміт {nearest.Name} вичерпано";
            LimitText.Foreground = (System.Windows.Media.Brush)FindResource(left > 10 ? "TextBrush" : "DangerBrush");
            LimitText.Visibility = Visibility.Visible;
        }

        private static string Format(int minutes) =>
            minutes >= 60 ? $"{minutes / 60} год {minutes % 60:00} хв" : $"{Math.Max(minutes, 0)} хв";

        // Збережене місце, якщо воно ще на якомусь екрані; інакше правий нижній кут
        private void PlaceOnScreen()
        {
            var s = _settings.Current;
            var vsLeft = SystemParameters.VirtualScreenLeft;
            var vsTop = SystemParameters.VirtualScreenTop;
            var vsRight = vsLeft + SystemParameters.VirtualScreenWidth;
            var vsBottom = vsTop + SystemParameters.VirtualScreenHeight;

            if (s.WidgetLeft is { } x && s.WidgetTop is { } y
                && x >= vsLeft && x + 40 <= vsRight && y >= vsTop && y + 40 <= vsBottom)
            {
                Left = x;
                Top = y;
                return;
            }

            var area = SystemParameters.WorkArea;
            Left = area.Right - Width - 24;
            Top = area.Bottom - Math.Max(ActualHeight, 150) - 24;
        }

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount > 1 || e.ButtonState != MouseButtonState.Pressed) return;
            DragMove();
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

        private void Window_MouseDoubleClick(object sender, MouseButtonEventArgs e) => OpenRequested?.Invoke();

        private void Open_Click(object sender, RoutedEventArgs e) => OpenRequested?.Invoke();

        private void Topmost_Click(object sender, RoutedEventArgs e)
        {
            var topmost = TopmostItem.IsChecked;
            _settings.Update(s => s.WidgetTopmost = topmost);
        }

        private void Hide_Click(object sender, RoutedEventArgs e) =>
            _settings.Update(s => s.WidgetEnabled = false);
    }
}
