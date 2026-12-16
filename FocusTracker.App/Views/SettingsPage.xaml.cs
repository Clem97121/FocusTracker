using FocusTracker.App.Helpers;
using FocusTracker.App.Services;
using FocusTracker.Core.Services;
using FocusTracker.Data;
using FocusTracker.App.Jarvis;
using FocusTracker.Data.Cloud;
using FocusTracker.Domain;
using FocusTracker.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace FocusTracker.App.Views
{
    public partial class SettingsPage : UserControl
    {
        private readonly SettingsStore _settings;

        public SettingsPage()
        {
            InitializeComponent();

            _settings = App.Services.GetRequiredService<SettingsStore>();
            IdleSlider.Minimum = AppSettings.MinIdleThresholdMinutes;
            IdleSlider.Maximum = AppSettings.MaxIdleThresholdMinutes;
            IdleSlider.Value = _settings.Current.IdleThresholdMinutes;
            UpdateIdleText();

            _updates = App.Services.GetRequiredService<UpdateService>();
            VersionText.Text = $"Поточна версія: {_updates.CurrentVersion}";
            if (!_updates.IsInstalled)
            {
                CheckUpdatesButton.IsEnabled = false;
                UpdateStatusText.Text = "Оновлення доступні лише у версії, встановленій через Setup.exe.";
            }
            else if (_updates.AvailableVersion != null)
            {
                ShowAvailable(_updates.AvailableVersion);
            }

            LoadJarvisSettings();
            LoadScreenshotSettings();
            LoadVoiceSettings();
            LoadWidgetSettings();
            LoadOwner();

            _sync = App.Services.GetRequiredService<CloudSyncRunner>();
            LoadSyncSettings();
            _sync.StatusChanged += OnSyncStatusChanged;
            // Налаштування змінили на іншому пристрої — показуємо нові, щоб «Зберегти» не повернуло старі
            var cloud = App.Services.GetRequiredService<CloudAssistant>();
            Action pulled = () => Dispatcher.Invoke(() =>
            {
                LoadJarvisSettings();
                IdleSlider.Value = _settings.Current.IdleThresholdMinutes;
            });
            cloud.SettingsPulled += pulled;

            var bridge = App.Services.GetRequiredService<BrowserBridge>();
            Action extensionChanged = () => Dispatcher.Invoke(() => ShowExtensionStatus(bridge));
            bridge.StatusChanged += extensionChanged;
            ShowExtensionStatus(bridge);

            // Віджет вмикають і з трею чи його власного меню
            Action<AppSettings> settingsChanged = _ => Dispatcher.BeginInvoke(new Action(LoadWidgetSettings));
            _settings.Changed += settingsChanged;

            Unloaded += (_, _) =>
            {
                _settings.Changed -= settingsChanged;
                _sync.StatusChanged -= OnSyncStatusChanged;
                cloud.SettingsPulled -= pulled;
                bridge.StatusChanged -= extensionChanged;
            };
        }

        private void ShowExtensionStatus(BrowserBridge bridge) =>
            ExtensionStatusText.Text = !bridge.IsListening
                ? $"Порт {BrowserBridge.Port} зайнятий, розширення не зможе підключитись (деталі в журналі)."
                : bridge.ConnectedCount switch
                {
                    0 => "Розширення не підключене.",
                    1 => "Підключено: 1 браузер.",
                    var n => $"Підключено браузерів: {n}.",
                };

        private void OpenExtensionFolder_Click(object sender, RoutedEventArgs e)
        {
            BrowserExtensionFiles.Install();
            System.IO.Directory.CreateDirectory(BrowserExtensionFiles.Folder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{BrowserExtensionFiles.Folder}\"") { UseShellExecute = true });
        }

        private readonly CloudSyncRunner _sync;

        private readonly UpdateService _updates;

        private void ShowAvailable(string version)
        {
            UpdateStatusText.Text = $"Доступна нова версія {version}.";
            InstallUpdateButton.Visibility = Visibility.Visible;
        }

        private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
        {
            CheckUpdatesButton.IsEnabled = false;
            UpdateStatusText.Text = "Перевіряю…";
            try
            {
                var version = await _updates.CheckAsync();
                if (version != null)
                    ShowAvailable(version);
                else
                    UpdateStatusText.Text = "У вас остання версія.";
            }
            catch (Exception ex)
            {
                AppLog.Error("Не вдалося перевірити оновлення", ex);
                UpdateStatusText.Text = $"Не вдалося перевірити оновлення: {ex.Message}";
            }
            CheckUpdatesButton.IsEnabled = true;
        }

        private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
        {
            InstallUpdateButton.IsEnabled = false;
            CheckUpdatesButton.IsEnabled = false;
            try
            {
                await ((App)Application.Current).InstallUpdateAsync(
                    percent => Dispatcher.Invoke(() => UpdateStatusText.Text = $"Завантаження оновлення… {percent}%"));
            }
            catch (Exception ex)
            {
                AppLog.Error("Не вдалося встановити оновлення", ex);
                UpdateStatusText.Text = $"Не вдалося оновити: {ex.Message}";
                InstallUpdateButton.IsEnabled = true;
                CheckUpdatesButton.IsEnabled = true;
            }
        }

        private void IdleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (IdleValueText == null) return;
            UpdateIdleText();
            SavedText.Visibility = Visibility.Collapsed;
        }

        private void UpdateIdleText() => IdleValueText.Text = $"{(int)IdleSlider.Value} хв";

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _settings.Update(s =>
                {
                    s.IdleThresholdMinutes = (int)IdleSlider.Value;
                    s.SharedSettingsDirty = true;
                });
                if (_sync.IsConfigured)
                    _ = App.Services.GetRequiredService<CloudAssistant>().UploadSettingsAsync()
                        .ContinueWith(t => AppLog.Error("Не вдалося відправити налаштування в хмару", t.Exception!),
                            TaskContinuationOptions.OnlyOnFaulted);
                SavedText.Text = "Збережено";
            }
            catch (Exception ex)
            {
                AppLog.Error("Не вдалося зберегти налаштування", ex);
                SavedText.Text = "Не вдалося зберегти";
            }
            SavedText.Visibility = Visibility.Visible;
        }

        private void LoadSyncSettings()
        {
            var current = _settings.Current;
            DeviceNameBox.Text = current.DeviceName;
            SyncEnabledBox.IsChecked = current.CloudSyncEnabled;
            ConnectionHint.Text = CloudCredentials.Unprotect(current.CloudConnectionProtected) != null
                ? "Рядок підключення збережено. Залиште поле порожнім, щоб не змінювати його."
                : "Рядок підключення ще не задано.";
            ShowSyncStatus();
        }

        private void ShowSyncStatus()
        {
            if (!_sync.IsConfigured)
            {
                SyncStatusText.Text = "Синхронізацію вимкнено.";
                return;
            }

            if (_sync.LastError != null)
                SyncStatusText.Text = $"Помилка синхронізації: {_sync.LastError}";
            else if (_sync.LastSuccessAt is { } at && _sync.LastResult is { } result)
                SyncStatusText.Text = $"Остання синхронізація: {at:HH:mm:ss}. Відправлено рядків: {result.Uploaded}, отримано: {result.Downloaded}.";
            else
                SyncStatusText.Text = "Очікую першої синхронізації…";
        }

        // Введений рядок підключення, а якщо поле порожнє — збережений
        private string? GetConnectionString() =>
            string.IsNullOrWhiteSpace(ConnectionBox.Password)
                ? CloudCredentials.Unprotect(_settings.Current.CloudConnectionProtected)
                : ConnectionBox.Password.Trim();

        private async void SaveSync_Click(object sender, RoutedEventArgs e)
        {
            SaveSyncButton.IsEnabled = false;
            try
            {
                var newConnection = ConnectionBox.Password.Trim();
                var oldConnection = CloudCredentials.Unprotect(_settings.Current.CloudConnectionProtected);

                // Інша база — інші дані: відправимо все заново й заберемо чужі рядки з нової бази
                if (newConnection.Length > 0 && newConnection != oldConnection)
                    await App.Services.GetRequiredService<CloudSyncService>().ResetAsync();

                _settings.Update(s =>
                {
                    s.DeviceName = DeviceNameBox.Text;
                    s.CloudSyncEnabled = SyncEnabledBox.IsChecked == true;
                    if (newConnection.Length > 0)
                        s.CloudConnectionProtected = CloudCredentials.Protect(newConnection);
                });

                ConnectionBox.Clear();
                LoadSyncSettings();

                if (_sync.IsConfigured)
                {
                    SyncStatusText.Text = "Синхронізую…";
                    await _sync.SyncNowAsync();
                }
                ShowSyncStatus();
            }
            catch (Exception ex)
            {
                AppLog.Error("Не вдалося зберегти налаштування синхронізації", ex);
                SyncStatusText.Text = $"Не вдалося зберегти: {ex.Message}";
            }
            SaveSyncButton.IsEnabled = true;
        }

        private async void TestConnection_Click(object sender, RoutedEventArgs e)
        {
            var connection = GetConnectionString();
            if (connection == null)
            {
                SyncStatusText.Text = "Спершу вставте рядок підключення.";
                return;
            }

            TestConnectionButton.IsEnabled = false;
            SyncStatusText.Text = "Перевіряю підключення…";
            try
            {
                await CloudSyncService.TestConnectionAsync(new CloudStore(connection));
                SyncStatusText.Text = "Підключення працює.";
            }
            catch (Exception ex)
            {
                SyncStatusText.Text = $"Не вдалося підключитися: {ex.Message}";
            }
            TestConnectionButton.IsEnabled = true;
        }

        private void OnSyncStatusChanged() => Dispatcher.Invoke(ShowSyncStatus);

        private async void LoadOwner()
        {
            var connection = CloudCredentials.Unprotect(_settings.Current.CloudConnectionProtected);
            if (connection == null)
            {
                OwnerStatusText.Text = "Спершу налаштуйте синхронізацію вище.";
                BindOwnerButton.IsEnabled = false;
                return;
            }

            try
            {
                var email = await new CloudStore(connection).GetOwnerEmailAsync();
                OwnerStatusText.Text = email == null ? "Телефон ще не прив'язано." : $"Власник: {email}";
                if (email != null) OwnerEmailBox.Text = email;
            }
            catch (Exception ex)
            {
                OwnerStatusText.Text = $"Не вдалося перевірити: {ex.Message}";
            }
        }

        private async void BindOwner_Click(object sender, RoutedEventArgs e)
        {
            var connection = CloudCredentials.Unprotect(_settings.Current.CloudConnectionProtected);
            var email = OwnerEmailBox.Text.Trim();
            if (connection == null || email.Length == 0)
            {
                OwnerStatusText.Text = "Введіть email облікового запису Supabase.";
                return;
            }

            BindOwnerButton.IsEnabled = false;
            OwnerStatusText.Text = "Прив'язую…";
            try
            {
                OwnerStatusText.Text = await new CloudStore(connection).BindOwnerAsync(email)
                    ? $"Власник: {email}. Цим email і паролем входьте в застосунку на телефоні."
                    : "Користувача з таким email у Supabase немає. Створіть його: Authentication → Users → Add user.";
            }
            catch (Exception ex)
            {
                AppLog.Error("Не вдалося прив'язати власника для телефону", ex);
                OwnerStatusText.Text = $"Не вдалося прив'язати: {ex.Message}";
            }
            BindOwnerButton.IsEnabled = true;
        }

        private void LoadWidgetSettings()
        {
            var s = _settings.Current;
            WidgetEnabledBox.IsChecked = s.WidgetEnabled;
            WidgetTopmostBox.IsChecked = s.WidgetTopmost;
            WidgetHideOnHoverBox.IsChecked = s.WidgetHideOnHover;
            _loadingWidget = true;
            WidgetStyleBox.SelectedItem = WidgetStyleBox.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(i => (string)i.Tag == s.WidgetStyle) ?? WidgetStyleBox.Items[0];
            _loadingWidget = false;
        }

        private bool _loadingWidget;

        private void WidgetStyle_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingWidget || _settings == null || WidgetStyleBox.SelectedItem is not ComboBoxItem { Tag: string style }) return;
            if (style == _settings.Current.WidgetStyle) return;
            try
            {
                _settings.Update(s => s.WidgetStyle = style);
            }
            catch (Exception ex)
            {
                AppLog.Error("Не вдалося зберегти вигляд віджета", ex);
            }
        }

        private void Widget_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _settings.Update(s =>
                {
                    s.WidgetEnabled = WidgetEnabledBox.IsChecked == true;
                    s.WidgetTopmost = WidgetTopmostBox.IsChecked == true;
                    s.WidgetHideOnHover = WidgetHideOnHoverBox.IsChecked == true;
                });
            }
            catch (Exception ex)
            {
                AppLog.Error("Не вдалося зберегти налаштування віджета", ex);
                LoadWidgetSettings();
            }
        }

        private void LoadVoiceSettings()
        {
            var s = _settings.Current;
            VoiceModeBox.SelectedValue = VoicePhrase.NormalizeMode(s.VoiceMode);
            VoiceModelBox.SelectedValue = s.VoiceModel;
            if (VoiceModelBox.SelectedIndex < 0) VoiceModelBox.SelectedIndex = 0;
            VoiceLanguageBox.SelectedValue = s.VoiceLanguage;
            if (VoiceLanguageBox.SelectedIndex < 0) VoiceLanguageBox.SelectedIndex = 0;
            VoiceSpeakBox.IsChecked = s.VoiceSpeakReplies;
        }

        private void SaveVoice_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _settings.Update(s =>
                {
                    s.VoiceMode = VoiceModeBox.SelectedValue as string ?? VoicePhrase.ModeOff;
                    s.VoiceModel = VoiceModelBox.SelectedValue as string ?? "small";
                    s.VoiceLanguage = VoiceLanguageBox.SelectedValue as string ?? "ru";
                    s.VoiceSpeakReplies = VoiceSpeakBox.IsChecked == true;
                });
                LoadVoiceSettings();
                var s = _settings.Current;
                var voice = App.Services.GetRequiredService<Voice.VoiceService>();
                VoiceStatusText.Text = s.VoiceMode == VoicePhrase.ModeOff ? "Збережено: мікрофон слухає лише по кнопці 🎤"
                    : !s.JarvisEnabled || !_sync.IsConfigured ? "Збережено, але слухання працює лише з увімкненим Коучем і синхронізацією"
                    : voice.IsListening ? "Збережено: Коуч слухає"
                    : $"Збережено. {voice.Status}";
            }
            catch (Exception ex)
            {
                AppLog.Error("Не вдалося зберегти налаштування голосу", ex);
                VoiceStatusText.Text = "Не вдалося зберегти";
            }
        }

        private void LoadScreenshotSettings()
        {
            var s = _settings.Current;
            ScreenshotsEnabledBox.IsChecked = s.ScreenshotsEnabled;
            ScreenshotMinutesBox.Text = s.ScreenshotMinutes.ToString();
            ScreenshotExcludedBox.Text = s.ScreenshotExcluded;
        }

        private void SaveScreenshots_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(ScreenshotMinutesBox.Text.Trim(), out var minutes))
            {
                ScreenshotsStatusText.Text = "Інтервал — ціле число хвилин";
                return;
            }
            try
            {
                _settings.Update(s =>
                {
                    s.ScreenshotsEnabled = ScreenshotsEnabledBox.IsChecked == true;
                    s.ScreenshotMinutes = minutes;
                    s.ScreenshotExcluded = string.Join(", ", ScreenshotPolicy.ParseExcluded(ScreenshotExcludedBox.Text));
                });
                LoadScreenshotSettings();
                var s = _settings.Current;
                ScreenshotsStatusText.Text = !s.ScreenshotsEnabled ? "Збережено: вимкнено"
                    : s.JarvisEnabled && _sync.IsConfigured ? $"Збережено: кожні {s.ScreenshotMinutes} хв"
                    : "Збережено, але знімки йдуть лише з увімкненим Коучем і синхронізацією";
            }
            catch (Exception ex)
            {
                AppLog.Error("Не вдалося зберегти налаштування знімків", ex);
                ScreenshotsStatusText.Text = "Не вдалося зберегти";
            }
        }

        private void LoadJarvisSettings()
        {
            var s = _settings.Current;
            AssistantHeader.Text = AssistantInfo.Name;
            JarvisEnabledBox.IsChecked = s.JarvisEnabled;
            JarvisModelBox.SelectedValue = s.JarvisModel;
            if (JarvisModelBox.SelectedIndex < 0) JarvisModelBox.SelectedIndex = 0;
            GoalsBox.Text = s.Goals;
            RulesBox.Text = s.JarvisRules;
            CheckMinutesBox.Text = s.JarvisCheckMinutes.ToString();
            MayFocusBox.IsChecked = s.JarvisMayStartFocus;
        }

        private async void SaveJarvis_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(CheckMinutesBox.Text, out var minutes))
            {
                JarvisStatusText.Text = "Перевірте інтервал (хвилини).";
                return;
            }

            try
            {
                _settings.Update(s =>
                {
                    s.JarvisEnabled = JarvisEnabledBox.IsChecked == true;
                    s.JarvisModel = JarvisModelBox.SelectedValue as string ?? AppSettings.DefaultJarvisModel;
                    s.Goals = GoalsBox.Text.Trim();
                    s.JarvisRules = RulesBox.Text.Trim();
                    s.JarvisCheckMinutes = minutes;
                    s.JarvisMayStartFocus = MayFocusBox.IsChecked == true;
                    s.SharedSettingsDirty = true;
                });
                LoadJarvisSettings();
                JarvisStatusText.Text = "Збережено";
            }
            catch (Exception ex)
            {
                AppLog.Error("Не вдалося зберегти налаштування асистента", ex);
                JarvisStatusText.Text = "Не вдалося зберегти";
                return;
            }

            // Асистент працює в хмарі: туди йдуть налаштування (і вимкнення теж), а заодно
            // перевіряється розклад і тригер чату в базі
            if (!_sync.IsConfigured)
            {
                if (_settings.Current.JarvisEnabled)
                    JarvisStatusText.Text = "Збережено. Щоб асистент запрацював, налаштуйте синхронізацію з Supabase вище.";
                return;
            }
            try
            {
                JarvisStatusText.Text = "Відправляю в хмару…";
                await App.Services.GetRequiredService<CloudAssistant>().UploadSettingsAsync();
                JarvisStatusText.Text = "Збережено";
            }
            catch (Exception ex)
            {
                AppLog.Error("Не вдалося відправити налаштування асистента в хмару", ex);
                JarvisStatusText.Text = $"Збережено, але не відправлено в хмару: {ex.Message}";
            }
        }
    }
}
