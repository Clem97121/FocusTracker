using FocusTracker.App.Helpers;
using FocusTracker.App.Services;
using FocusTracker.Data;
using FocusTracker.Data.Cloud;
using FocusTracker.Domain;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FocusTracker.App.Jarvis
{
    // Асистент у хмарі: перевірки й чат виконує функція Supabase (supabase/functions/assistant).
    // Застосунок відправляє їй присутність і недавню активність, показує її повідомлення
    // й застосовує спільний для всіх пристроїв фокус-режим.
    public class CloudAssistant
    {
        public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);
        public static readonly TimeSpan UploadInterval = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan ReplyPollInterval = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(90);
        // Втручання, які прийшли, поки застосунок був вимкнений, у кутку вже не показуємо
        private static readonly TimeSpan PopupMaxAge = TimeSpan.FromMinutes(15);

        private const string LastSeenKey = "assistant.last_seen_message_id";

        private readonly SettingsStore _settings;
        private readonly CloudSyncService _sync;
        private readonly RecentActivityLog _recent;
        private readonly FocusMode _focus;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private DateTime _lastUploadAt = DateTime.MinValue;
        private DateTime _recentWatermark = DateTime.MinValue;
        private DateTime? _appliedFocusUpdatedAt;
        private bool _focusFromCloud;
        private string? _lastLoggedError;
        private DateTime _lastScreenshotAt = DateTime.MinValue;

        // Знімок активного монітора для Коуча: (програма, заголовок, JPEG) або null, якщо знімати не можна.
        // Задає застосунок; перевірку виключень робить сам.
        public Func<Task<(string App, string Title, byte[] Jpeg)?>>? CaptureScreen { get; set; }

        public CloudAssistant(SettingsStore settings, CloudSyncService sync, RecentActivityLog recent, FocusMode focus)
        {
            _settings = settings;
            _sync = sync;
            _recent = recent;
            _focus = focus;
        }

        // Нове повідомлення в спільному чаті (будь-яке, і від користувача теж). Викликається не з UI-потоку.
        public event Action<CloudAssistantMessage>? MessageReceived;

        // Втручання асистента для цього пристрою: показати в кутку. Викликається не з UI-потоку.
        public event Action<JarvisNote>? NoteAdded;

        // Помилка зв'язку з хмарою (не самої функції)
        public string? LastError { get; private set; }

        // Стан функції в хмарі: коли запускалась і чи була помилка
        public CloudAssistantState? State { get; private set; }

        // Асистент живе лише в хмарі: працює, коли його увімкнено й налаштовано синхронізацію
        public bool IsActive => _settings.Current is { JarvisEnabled: true, CloudSyncEnabled: true } s
            && CloudCredentials.Unprotect(s.CloudConnectionProtected) != null;

        // Для якого рядка підключення вже налаштовано розклад, тригер чату й налаштування в хмарі
        private string? _setupDoneFor;

        // Розклад pg_cron, тригер чату й налаштування асистента в базі. Ідемпотентно, тож робимо
        // при першому обміні після запуску, після зміни бази та після збереження налаштувань.
        private async Task EnsureSetupAsync(CloudStore store, string connection, CancellationToken token)
        {
            if (_setupDoneFor == connection) return;

            var functionUrl = SupabaseProject.GetFunctionUrl(connection)
                ?? throw new InvalidOperationException("Не вдалося визначити проєкт Supabase з рядка підключення. Потрібен Session pooler (користувач postgres.<ref>).");
            await store.SetupAssistantAsync(functionUrl, token);
            _setupDoneFor = connection;
            AppLog.Info($"{AssistantInfo.Name}: хмару налаштовано ({functionUrl})");
        }

        public void Start(Func<(DateTime LastInput, string App)> presence, CancellationToken token)
        {
            Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(PollInterval);
                try
                {
                    // Спільні налаштування підтягуємо одразу після запуску, не чекаючи таймера
                    await SyncSettingsSafeAsync(token);
                    while (await timer.WaitForNextTickAsync(token))
                    {
                        // Навіть із вимкненим тут Коучем: його могли увімкнути на іншому пристрої
                        await SyncSettingsSafeAsync(token);
                        if (!IsActive) continue;
                        await TickAsync(presence(), token);
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });
        }

        private async Task TickAsync((DateTime LastInput, string App) presence, CancellationToken token)
        {
            await _gate.WaitAsync(token);
            try
            {
                var store = Store();
                if (store == null) return;
                await EnsureSetupAsync(store, Connection()!, token);

                if (DateTime.Now - _lastUploadAt >= UploadInterval - TimeSpan.FromSeconds(5))
                {
                    await UploadActivityAsync(store, presence, token);
                    _lastUploadAt = DateTime.Now;
                }
                await UploadScreenshotAsync(store, presence.LastInput, token);
                await PollMessagesAsync(store, token);
                await ApplyFocusAsync(store, token);
                State = await store.GetAssistantStateAsync(token);

                LastError = null;
                _lastLoggedError = null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                // Без інтернету помилка повторюється щоразу — пишемо в лог лише нову
                if (_lastLoggedError != ex.Message)
                {
                    _lastLoggedError = ex.Message;
                    AppLog.Error("Помилка зв'язку з асистентом у хмарі", ex);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task SyncSettingsSafeAsync(CancellationToken token)
        {
            await _gate.WaitAsync(token);
            try
            {
                if (Store() is { } store)
                    await SyncSettingsAsync(store, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (_lastLoggedError != ex.Message)
                {
                    _lastLoggedError = ex.Message;
                    AppLog.Error("Не вдалося синхронізувати налаштування з хмарою", ex);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        // Хмара — джерело правди для спільних налаштувань (Коуч, поріг простою). Локальні зміни,
        // ще не відправлені в хмару, перемагають; інакше новіша хмарна версія замінює локальну.
        // Порівнюємо лише час сервера, тож розбіжність годинників пристроїв не заважає.
        private async Task SyncSettingsAsync(CloudStore store, CancellationToken token)
        {
            var local = _settings.Current;
            var cloud = await store.GetAssistantSettingsAsync(token);

            // Пристрій, який ще жодного разу не отримав хмарні налаштування (новий ПК, синхронізацію
            // щойно ввімкнули), не може їх перезаписати: його «зміни» зроблені поверх порожніх полів
            if (cloud != null && local.SharedSettingsDirty && local.SharedSettingsSyncedAtUtc == null)
            {
                _settings.Update(s => s.SharedSettingsDirty = false);
                local = _settings.Current;
                AppLog.Info("Перша синхронізація пристрою: беремо спільні налаштування з хмари");
            }

            if (local.SharedSettingsDirty || cloud == null)
            {
                // Порожні цілі чи правила не затирають хмарні: так їх уже раз втратили
                var outgoing = AssistantCloudSettings.ToJson(local, TimeZoneInfo.Local);
                if (cloud != null) outgoing = AssistantCloudSettings.KeepCloudTextIfBlank(outgoing, cloud.Value.Json);

                var updatedAt = await store.UploadAssistantSettingsAsync(outgoing, token);
                _settings.Update(s =>
                {
                    AssistantCloudSettings.Apply(s, outgoing);
                    s.SharedSettingsDirty = false;
                    s.SharedSettingsSyncedAtUtc = updatedAt;
                });
                AppLog.Info("Спільні налаштування відправлено в хмару");
                SettingsPulled?.Invoke();
                return;
            }

            var (json, cloudUpdatedAt) = cloud.Value;
            if (local.SharedSettingsSyncedAtUtc is { } synced && synced >= cloudUpdatedAt) return;

            _settings.Update(s =>
            {
                AssistantCloudSettings.Apply(s, json);
                s.SharedSettingsSyncedAtUtc = cloudUpdatedAt;
            });
            AppLog.Info("Спільні налаштування оновлено з хмари");
            SettingsPulled?.Invoke();
        }

        // Налаштування прийшли з хмари (змінили на іншому пристрої). Викликається не з UI-потоку.
        public event Action? SettingsPulled;

        // Присутність і що було у фокусі — те, з чого функція дізнається про активний пристрій
        private async Task UploadActivityAsync(CloudStore store, (DateTime LastInput, string App) presence, CancellationToken token)
        {
            var s = _settings.Current;
            await store.UpsertPresenceAsync(s.DeviceId, s.DeviceName, presence.LastInput.ToUniversalTime(),
                string.IsNullOrWhiteSpace(presence.App) ? null : presence.App, token);

            // Мітку беремо з запасом: подовжений запис перезапишеться, а не задублюється
            var startedAt = DateTime.Now;
            var items = _recent.ChangedSince(_recentWatermark)
                .Select(i => new CloudRecentActivity(i.At.ToUniversalTime(), i.Duration.TotalSeconds, i.App, i.Title))
                .ToList();
            await store.UploadRecentActivityAsync(s.DeviceId, items, token);
            _recentWatermark = startedAt - TimeSpan.FromSeconds(5);
        }

        // Раз на ScreenshotMinutes, лише коли користувач за цим ПК. Помилка знімка не ламає решту обміну.
        private async Task UploadScreenshotAsync(CloudStore store, DateTime lastInput, CancellationToken token)
        {
            var s = _settings.Current;
            if (!s.ScreenshotsEnabled || CaptureScreen == null) return;
            if (!ScreenshotPolicy.IsDue(DateTime.Now, _lastScreenshotAt, lastInput, s.ScreenshotMinutes)) return;
            _lastScreenshotAt = DateTime.Now;

            (string App, string Title, byte[] Jpeg)? shot;
            try
            {
                shot = await CaptureScreen();
            }
            catch (Exception ex)
            {
                AppLog.Error("Не вдалося зробити знімок екрана", ex);
                return;
            }
            if (shot is not { } value) return;
            await store.InsertScreenshotAsync(s.DeviceId, value.App, value.Title, value.Jpeg, token);
        }

        private async Task PollMessagesAsync(CloudStore store, CancellationToken token)
        {
            // Уперше (або після зміни бази) не показуємо стару історію, лише нові повідомлення
            if (!long.TryParse(await _sync.GetStateAsync(LastSeenKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var lastSeen))
            {
                await _sync.SetStateAsync(LastSeenKey, (await store.GetLastMessageIdAsync(token)).ToString(CultureInfo.InvariantCulture));
                return;
            }

            var messages = await store.GetMessagesAfterAsync(lastSeen, token);
            if (messages.Count == 0) return;
            await _sync.SetStateAsync(LastSeenKey, messages[^1].Id.ToString(CultureInfo.InvariantCulture));

            var deviceId = _settings.Current.DeviceId;
            foreach (var message in messages)
            {
                MessageReceived?.Invoke(message);

                if (message.Role == "assistant" && message.Kind != "chat"
                    && (message.TargetDeviceId == null || message.TargetDeviceId == deviceId)
                    && DateTime.UtcNow - message.CreatedAtUtc < PopupMaxAge)
                {
                    NoteAdded?.Invoke(ToNote(message));
                }
            }
        }

        // Один фокус-режим на всі пристрої: вмикаємо локально те, що в хмарі, і вимикаємо, коли там його зняли
        private async Task ApplyFocusAsync(CloudStore store, CancellationToken token)
        {
            var focus = await store.GetFocusAsync(token);
            if (focus == null) return;

            var apps = focus.Apps
                .Where(a => !a.Equals("FocusTracker.App", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (focus.UntilUtc is { } until && until > DateTime.UtcNow && apps.Count > 0)
            {
                if (_appliedFocusUpdatedAt == focus.UpdatedAtUtc) return;
                _focus.Start(until - DateTime.UtcNow, apps, focus.Reason, focus.UpdatedAtUtc.ToLocalTime());
                _appliedFocusUpdatedAt = focus.UpdatedAtUtc;
                _focusFromCloud = true;
            }
            else if (_focusFromCloud)
            {
                if (_focus.IsActive) _focus.Stop();
                _focusFromCloud = false;
                _appliedFocusUpdatedAt = null;
            }
        }

        public static readonly TimeSpan EmergencyDelay = TimeSpan.FromMinutes(10);

        // Екстрене зняття фокус-режиму: він закінчиться через EmergencyDelay на всіх пристроях, а Коуч одразу про це дізнається
        public async Task<DateTime?> EmergencyStopAsync()
        {
            var store = RequireStore();
            var until = await store.ShortenFocusAsync(EmergencyDelay);
            if (until != null)
                await store.InsertEventAsync(_settings.Current.DeviceId,
                    $"Користувач натиснув екстрене зняття фокус-режиму на ПК: він закінчиться о {until.Value.ToLocalTime():HH:mm}.");
            await PollNowAsync();
            return until;
        }

        // Почута мікрофоном фраза без звертання (режим «усе»): Коуч бачить її в контексті, але не відповідає на неї
        public async Task SendHeardAsync(string text)
        {
            if (!IsActive) return;
            await RequireStore().InsertHeardAsync(_settings.Current.DeviceId, text);
        }

        // Сигнал Коучу від застосунку (обхід фокус-режиму)
        public async Task ReportEventAsync(string text)
        {
            if (!IsActive) return;
            await RequireStore().InsertEventAsync(_settings.Current.DeviceId, text);
        }

        // Отримати нові повідомлення зараз, не чекаючи таймера
        public async Task PollNowAsync()
        {
            await _gate.WaitAsync();
            try
            {
                if (Store() is { } store)
                    await PollMessagesAsync(store, CancellationToken.None);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<List<CloudAssistantMessage>> LoadHistoryAsync(int count = 50)
        {
            var store = Store() ?? throw new InvalidOperationException("Синхронізацію з хмарою не налаштовано.");
            return await store.GetRecentMessagesAsync(count);
        }

        // Для сторінки пам'яті Коуча
        public CloudStore RequireStore() =>
            Store() ?? throw new InvalidOperationException("Синхронізацію з хмарою не налаштовано.");

        // Повідомлення в чат; відповідь пише функція, яку будить тригер у базі
        public async Task<long> SendAsync(string text)
        {
            var store = Store() ?? throw new InvalidOperationException("Синхронізацію з хмарою не налаштовано.");
            return await store.InsertUserMessageAsync(_settings.Current.DeviceId, text);
        }

        // Чекає, поки функція обробить повідомлення; null — не дочекались
        public async Task<CloudAssistantMessage?> WaitForReplyAsync(long messageId, CancellationToken token = default)
        {
            var store = Store() ?? throw new InvalidOperationException("Синхронізацію з хмарою не налаштовано.");
            var deadline = DateTime.UtcNow + ReplyTimeout;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(ReplyPollInterval, token);
                var message = await store.GetMessageAsync(messageId, token);
                if (message != null && message.Status != "pending")
                    return message;
            }
            return null;
        }

        // Після «Зберегти»: налаштування в хмару і розклад там (на випадок нової бази)
        public async Task UploadSettingsAsync()
        {
            var store = Store() ?? throw new InvalidOperationException("Синхронізацію з хмарою не налаштовано.");
            await _gate.WaitAsync();
            try
            {
                await SyncSettingsAsync(store, CancellationToken.None);
                if (_settings.Current.JarvisEnabled)
                {
                    _setupDoneFor = null;
                    await EnsureSetupAsync(store, Connection()!, CancellationToken.None);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        public static JarvisNote ToNote(CloudAssistantMessage message) =>
            new(message.CreatedAtUtc.ToLocalTime(), message.Kind, message.Text);

        private string? Connection() => CloudCredentials.Unprotect(_settings.Current.CloudConnectionProtected);

        private CloudStore? Store()
        {
            var connection = Connection();
            return _settings.Current.CloudSyncEnabled && connection != null ? new CloudStore(connection) : null;
        }
    }
}
