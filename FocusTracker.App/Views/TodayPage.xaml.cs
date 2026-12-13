using FocusTracker.App.Helpers;
using FocusTracker.App.Jarvis;
using FocusTracker.Domain;
using FocusTracker.Domain.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FocusTracker.App.Views
{
    // Головна: як минає день — фокус, баланс категорій, останнє від Коуча, задачі, топ програм
    public partial class TodayPage : UserControl
    {
        public record AppRow(string Name, string Time, Brush Color);

        private static readonly CultureInfo Uk = CultureInfo.GetCultureInfo("uk-UA");

        private readonly FocusMode _focus;
        private readonly CloudAssistant _cloud;

        public TodayPage()
        {
            InitializeComponent();
            _focus = App.Services.GetRequiredService<FocusMode>();
            _cloud = App.Services.GetRequiredService<CloudAssistant>();
            CoachTitle.Text = AssistantInfo.Name;

            _focus.Changed += OnFocusChanged;
            Unloaded += (_, _) => _focus.Changed -= OnFocusChanged;
            Loaded += async (_, _) => await LoadAsync();
        }

        private void OnFocusChanged() => Dispatcher.BeginInvoke(new Action(UpdateFocus));

        private async Task LoadAsync()
        {
            var date = DateTime.Now.ToString("dddd, d MMMM", Uk);
            DateText.Text = char.ToUpper(date[0]) + date[1..];
            UpdateFocus();
            LoadTasks();
            try { await LoadUsageAsync(); }
            catch (Exception ex) { AppLog.Error("Головна: не вдалося порахувати день", ex); }
            await LoadCoachAsync();
        }

        private void UpdateFocus()
        {
            if (_focus.IsActive)
            {
                FocusText.Text = $"Фокус до {_focus.Until:HH:mm}: заблоковано {string.Join(", ", _focus.BlockedApps)}";
                FocusText.Visibility = Visibility.Visible;
                FocusButton.Visibility = Visibility.Collapsed;
            }
            else
            {
                FocusText.Visibility = Visibility.Collapsed;
                FocusButton.Visibility = _cloud.IsActive ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private async Task LoadUsageAsync()
        {
            var stats = await App.Services.GetRequiredService<IAppUsageStatService>().GetStatsForTodayAsync();
            var programs = (await App.Services.GetRequiredService<IProgramService>().GetAllAsync())
                .GroupBy(p => p.Identifier).ToDictionary(g => g.Key, g => g.First());

            double prod = 0, neu = 0, unprod = 0;
            var rows = stats
                .GroupBy(s => s.AppName)
                .Select(g => (App: g.Key, Time: TimeSpan.FromTicks(g.Sum(s => s.TotalTime.Ticks))))
                .Where(x => x.Time.TotalMinutes >= 1)
                .ToList();

            foreach (var (app, time) in rows)
            {
                switch (programs.GetValueOrDefault(app)?.Category)
                {
                    case "Продуктивні": prod += time.TotalMinutes; break;
                    case "Суміжні": neu += time.TotalMinutes; break;
                    case "Непродуктивні": unprod += time.TotalMinutes; break;
                }
            }

            ProdText.Text = Format(prod);
            NeuText.Text = Format(neu);
            UnprodText.Text = Format(unprod);
            TotalText.Text = $"{Format(rows.Sum(r => r.Time.TotalMinutes))} за комп'ютером";

            var any = prod + neu + unprod > 0;
            ProdCol.Width = new GridLength(any ? prod : 1, GridUnitType.Star);
            NeuCol.Width = new GridLength(any ? neu : 1, GridUnitType.Star);
            UnprodCol.Width = new GridLength(any ? unprod : 1, GridUnitType.Star);
            BalanceBar.Opacity = any ? 1 : 0.25;

            TopApps.ItemsSource = rows
                .OrderByDescending(r => r.Time)
                .Take(5)
                .Select(r =>
                {
                    var program = programs.GetValueOrDefault(r.App);
                    return new AppRow(program?.Title ?? r.App, Format(r.Time.TotalMinutes), CategoryBrush(program?.Category));
                })
                .ToList();
        }

        private void LoadTasks()
        {
            var tasks = App.Services.GetRequiredService<ITaskItemService>().GetAll()
                .Where(t => !t.Completed)
                .OrderByDescending(t => t.DateCreated)
                .Take(5)
                .Select(t => t.Title)
                .ToList();
            TaskList.ItemsSource = tasks;
            NoTasksText.Visibility = tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private async Task LoadCoachAsync()
        {
            if (!_cloud.IsActive)
            {
                CoachText.Text = "Коуч вимкнений. Увімкніть хмарну синхронізацію й Коуча в налаштуваннях.";
                return;
            }
            try
            {
                var last = (await _cloud.LoadHistoryAsync(20)).LastOrDefault(m => m.Role == "assistant");
                if (last == null)
                {
                    CoachText.Text = "Поки що без повідомлень.";
                    return;
                }
                CoachText.Text = last.Text;
                var local = last.CreatedAtUtc.ToLocalTime();
                CoachTime.Text = local.Date == DateTime.Today ? local.ToString("HH:mm") : local.ToString("d MMM, HH:mm", Uk);
            }
            catch (Exception ex)
            {
                AppLog.Error("Головна: не вдалося завантажити повідомлення Коуча", ex);
                CoachText.Text = "Не вдалося завантажити повідомлення.";
            }
        }

        private static string Format(double minutes)
        {
            var m = (int)Math.Round(minutes);
            return m >= 60 ? $"{m / 60} год {m % 60:00} хв" : $"{m} хв";
        }

        private Brush CategoryBrush(string? category) => (Brush)FindResource(category switch
        {
            "Продуктивні" => "SuccessBrush",
            "Суміжні" => "NeutralBrush",
            "Непродуктивні" => "DangerBrush",
            _ => "MutedTextBrush",
        });

        private static MainWindow? Main => Application.Current.MainWindow as MainWindow;

        private void Focus_Click(object sender, RoutedEventArgs e) =>
            Main?.OpenCoachWith("Постав мені фокус-режим на 1 годину: ");

        private void OpenChat_Click(object sender, RoutedEventArgs e) => Main?.Navigate("coach");

        private void OpenTasks_Click(object sender, RoutedEventArgs e) => Main?.Navigate("tasks");
    }
}
