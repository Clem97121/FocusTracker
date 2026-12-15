using FocusTracker.App.Helpers;
using FocusTracker.App.Jarvis;
using FocusTracker.App.Views;
using FocusTracker.Data;
using FocusTracker.Data.Cloud;
using FocusTracker.Domain;
using NAudio.Wave;
using System;
using System.Linq;
using System.Media;
using System.Speech.Synthesis;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;

namespace FocusTracker.App.Voice
{
    // Голос Коучу з мікрофона ПК. Два способи:
    //  - кнопка 🎤 у чаті: одна фраза → текст у поле введення;
    //  - режим «без рук» (Налаштування, лише цей ПК): «Коуч, …» іде в чат, а в режимі «усе» решта почутого —
    //    Коучу як контекст. Розпізнавання локальне (Whisper), звук живе в пам'яті лише до розпізнавання.
    public sealed class VoiceService : IDisposable
    {
        // Після голого «Коуч!» стільки чекаємо на саму команду
        private static readonly TimeSpan WakeWindow = TimeSpan.FromSeconds(8);
        // Скільки чекаємо на відповідь Коуча, щоб показати/прочитати її
        private static readonly TimeSpan ReplyWindow = TimeSpan.FromMinutes(3);
        // Без голосу стільки часу — вивантажуємо модель з пам'яті
        private static readonly TimeSpan UnloadAfter = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan DictationNoSpeech = TimeSpan.FromSeconds(10);

        private readonly SettingsStore _settings;
        private readonly CloudAssistant _cloud;
        private readonly SpeechToText _stt = new();
        private readonly object _lock = new();
        private readonly Channel<(float[] Samples, bool Dictation)> _phrases =
            Channel.CreateBounded<(float[], bool)>(new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.DropOldest });
        private readonly CancellationTokenSource _cts = new();

        private WaveInEvent? _mic;
        private VoiceActivityDetector? _continuous;
        private VoiceActivityDetector? _dictation;
        private DateTime _dictationStartedAt;
        private DateTime _wakeUntil = DateTime.MinValue;
        private DateTime _lastVoiceAt = DateTime.Now;
        private long _replyAfterId = long.MaxValue;
        private DateTime _replyUntil = DateTime.MinValue;
        private SpeechSynthesizer? _tts;
        private volatile bool _speaking;
        private string _lastMode = VoicePhrase.ModeWakeWord;
        private string _status = string.Empty;

        public VoiceService(SettingsStore settings, CloudAssistant cloud)
        {
            _settings = settings;
            _cloud = cloud;
            _stt.Status += SetStatus;
            _cloud.MessageReceived += OnCloudMessage;
            _settings.Changed += _ => Apply();
            _ = Task.Run(WorkerAsync);
            _ = Task.Run(IdleUnloadLoopAsync);
        }

        // Розпізнаний текст кнопки 🎤 (null — нічого не почуто). Викликається не з UI-потоку.
        public event Action<string?>? DictationCompleted;

        // Стан для підпису в чаті й налаштуваннях. Викликається не з UI-потоку.
        public event Action<string>? StatusChanged;

        public string Status => _status;

        public bool IsDictating { get { lock (_lock) return _dictation != null; } }

        public bool IsListening { get { lock (_lock) return _continuous != null; } }

        public string Mode => VoicePhrase.NormalizeMode(_settings.Current.VoiceMode);

        // Увімкнути/вимкнути режим «без рук» з трею; повертає попередній режим, коли вмикаємо знову
        public void ToggleHandsFree()
        {
            var mode = Mode;
            if (mode != VoicePhrase.ModeOff) _lastMode = mode;
            _settings.Update(s => s.VoiceMode = mode == VoicePhrase.ModeOff ? _lastMode : VoicePhrase.ModeOff);
        }

        // Запуск із застосунку та після зміни налаштувань: вмикає чи вимикає постійне слухання
        public void Apply()
        {
            var want = Mode != VoicePhrase.ModeOff && _cloud.IsActive;
            lock (_lock)
            {
                if (want && _continuous == null)
                {
                    _continuous = new VoiceActivityDetector(TimeSpan.FromMilliseconds(800), TimeSpan.FromSeconds(30));
                    if (!EnsureMic()) { _continuous = null; return; }
                    AppLog.Info($"Голос: слухаю мікрофон ({Mode})");
                }
                else if (!want && _continuous != null)
                {
                    _continuous = null;
                    StopMicIfIdle();
                    AppLog.Info("Голос: постійне слухання вимкнено");
                }
            }
            SetStatus(DescribeState());
        }

        // Кнопка 🎤: перше натискання починає фразу, друге — закінчує (або сама закінчиться після паузи)
        public void ToggleDictation()
        {
            lock (_lock)
            {
                if (_dictation != null)
                {
                    var phrase = _dictation.Flush();
                    _dictation = null;
                    StopMicIfIdle();
                    if (phrase != null) _phrases.Writer.TryWrite((phrase, true));
                    else Raise(null);
                    return;
                }
                _dictation = new VoiceActivityDetector(TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(60));
                _dictationStartedAt = DateTime.Now;
                if (!EnsureMic()) { _dictation = null; Raise(null); return; }
            }
            SetStatus("Слухаю… Говоріть, а потім натисніть 🎤 ще раз або просто замовкніть.");
        }

        private bool EnsureMic()
        {
            if (_mic != null) return true;
            try
            {
                // -1 — мікрофон, вибраний у Windows за замовчуванням
                var mic = new WaveInEvent
                {
                    DeviceNumber = -1,
                    WaveFormat = new WaveFormat(VoiceActivityDetector.SampleRate, 16, 1),
                    BufferMilliseconds = 100
                };
                mic.DataAvailable += OnAudio;
                mic.RecordingStopped += (_, e) =>
                {
                    if (e.Exception != null)
                    {
                        AppLog.Error("Голос: мікрофон зупинився", e.Exception);
                        SetStatus($"Мікрофон зупинився: {e.Exception.Message}");
                    }
                };
                mic.StartRecording();
                _mic = mic;
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Error("Голос: не вдалося відкрити мікрофон", ex);
                SetStatus("Не вдалося відкрити мікрофон. Перевірте, що він підключений і в Windows увімкнено " +
                          "«Параметри → Конфіденційність → Мікрофон → Дозволити класичним програмам».");
                return false;
            }
        }

        private void StopMicIfIdle()
        {
            if (_mic == null || _continuous != null || _dictation != null) return;
            var mic = _mic;
            _mic = null;
            mic.DataAvailable -= OnAudio;
            // Не з потоку запису (сюди приходимо і з OnAudio): закриваємо мікрофон окремо
            Task.Run(() =>
            {
                try
                {
                    mic.StopRecording();
                    mic.Dispose();
                }
                catch (Exception ex)
                {
                    AppLog.Error("Голос: не вдалося закрити мікрофон", ex);
                }
            });
        }

        private void OnAudio(object? sender, WaveInEventArgs e)
        {
            var count = e.BytesRecorded / 2;
            var samples = new float[count];
            for (var i = 0; i < count; i++)
                samples[i] = BitConverter.ToInt16(e.Buffer, i * 2) / 32768f;

            lock (_lock)
            {
                if (_dictation != null)
                {
                    foreach (var phrase in _dictation.Feed(samples))
                    {
                        _dictation = null;
                        _phrases.Writer.TryWrite((phrase, true));
                        break;
                    }
                    if (_dictation != null && !_dictation.InSpeech && DateTime.Now - _dictationStartedAt > DictationNoSpeech)
                    {
                        _dictation = null;
                        Raise(null);
                    }
                    if (_dictation == null) StopMicIfIdle();
                    // Поки диктуємо, постійне слухання цей звук не отримує
                    return;
                }

                // Власна озвучка відповіді не має потрапити назад у мікрофон
                if (_continuous == null || _speaking) return;
                foreach (var phrase in _continuous.Feed(samples))
                    _phrases.Writer.TryWrite((phrase, false));
            }
        }

        private async Task WorkerAsync()
        {
            await foreach (var (samples, dictation) in _phrases.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                _lastVoiceAt = DateTime.Now;
                string text;
                try
                {
                    if (dictation) SetStatus("Розпізнаю…");
                    var s = _settings.Current;
                    text = await _stt.TranscribeAsync(samples, s.VoiceModel, s.VoiceLanguage, _cts.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    AppLog.Error("Голос: не вдалося розпізнати", ex);
                    SetStatus($"Не вдалося розпізнати мову: {ex.Message}");
                    if (dictation) Raise(null);
                    continue;
                }

                if (dictation)
                {
                    Raise(VoicePhrase.IsNoise(text) ? null : VoicePhrase.Clean(text));
                    continue;
                }
                if (VoicePhrase.IsNoise(text)) continue;
                try
                {
                    await HandleHeardAsync(VoicePhrase.Clean(text));
                }
                catch (Exception ex)
                {
                    AppLog.Error("Голос: не вдалося передати Коучу", ex);
                    SetStatus($"Не вдалося передати Коучу: {ex.Message}");
                }
            }
        }

        private async Task HandleHeardAsync(string text)
        {
            string? command = null;
            if (VoicePhrase.TryAddressed(text, out var rest))
            {
                if (rest.Length == 0)
                {
                    // Просто «Коуч!» — чекаємо на саму команду наступною фразою
                    _wakeUntil = DateTime.Now + WakeWindow;
                    SystemSounds.Asterisk.Play();
                    SetStatus("Слухаю команду…");
                    return;
                }
                command = rest;
            }
            else if (DateTime.Now < _wakeUntil)
            {
                command = text;
            }

            if (command != null)
            {
                _wakeUntil = DateTime.MinValue;
                SystemSounds.Asterisk.Play();
                var id = await _cloud.SendAsync("🎤 " + command);
                _replyAfterId = id;
                _replyUntil = DateTime.Now + ReplyWindow;
                SetStatus($"Передав Коучу: «{command}»");
                // Відповідь прийде через MessageReceived; підганяємо опитування, щоб не чекати таймера
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _cloud.WaitForReplyAsync(id);
                        await _cloud.PollNowAsync();
                    }
                    catch (Exception ex)
                    {
                        AppLog.Error("Голос: не дочекався відповіді", ex);
                    }
                });
                return;
            }

            if (Mode == VoicePhrase.ModeEverything)
                await _cloud.SendHeardAsync(text);
        }

        // Відповідь на голосове звертання: показуємо в кутку (якщо вікно не відкрите) і читаємо вголос
        private void OnCloudMessage(CloudAssistantMessage message)
        {
            if (message.Role != "assistant" || message.Id <= _replyAfterId || DateTime.Now > _replyUntil) return;
            _replyUntil = DateTime.MinValue;

            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (Application.Current.MainWindow is not { IsActive: true })
                    JarvisPopup.Show(new JarvisNote(message.CreatedAtUtc.ToLocalTime(), message.Kind, message.Text));
            });
            if (_settings.Current.VoiceSpeakReplies)
                Speak(message.Text);
        }

        private void Speak(string text)
        {
            try
            {
                if (_tts == null)
                {
                    var tts = new SpeechSynthesizer();
                    var lang = _settings.Current.VoiceLanguage == "uk" ? "uk" : "ru";
                    var voice = tts.GetInstalledVoices()
                        .Where(v => v.Enabled)
                        .OrderByDescending(v => v.VoiceInfo.Culture.TwoLetterISOLanguageName == lang)
                        .ThenByDescending(v => v.VoiceInfo.Culture.TwoLetterISOLanguageName is "ru" or "uk")
                        .FirstOrDefault();
                    if (voice == null || voice.VoiceInfo.Culture.TwoLetterISOLanguageName is not ("ru" or "uk"))
                    {
                        tts.Dispose();
                        SetStatus("У Windows немає російського чи українського голосу для читання вголос. " +
                                  "Додайте його: Параметри → Час і мова → Мова → Русский → Голос.");
                        return;
                    }
                    tts.SelectVoice(voice.VoiceInfo.Name);
                    tts.SetOutputToDefaultAudioDevice();
                    tts.SpeakCompleted += (_, _) => _speaking = false;
                    _tts = tts;
                }
                _speaking = true;
                _tts.SpeakAsyncCancelAll();
                _tts.SpeakAsync(text);
            }
            catch (Exception ex)
            {
                _speaking = false;
                AppLog.Error("Голос: не вдалося прочитати відповідь", ex);
            }
        }

        private async Task IdleUnloadLoopAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            try
            {
                while (await timer.WaitForNextTickAsync(_cts.Token))
                {
                    if (!IsListening && !IsDictating && DateTime.Now - _lastVoiceAt > UnloadAfter)
                        _stt.Unload();
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private void Raise(string? text)
        {
            SetStatus(text == null ? "Нічого не почув." : DescribeState());
            DictationCompleted?.Invoke(text);
        }

        private string DescribeState()
        {
            if (!IsListening)
                return Mode != VoicePhrase.ModeOff && !_cloud.IsActive ? "Голос: Коуч вимкнений або немає синхронізації." : string.Empty;
            return Mode == VoicePhrase.ModeEverything
                ? "🎤 Коуч слухає: «Коуч, …» — у чат, решта — йому як контекст."
                : "🎤 Коуч слухає: скажіть «Коуч, …».";
        }

        private void SetStatus(string text)
        {
            _status = text;
            StatusChanged?.Invoke(text);
        }

        public void Dispose()
        {
            _cts.Cancel();
            lock (_lock)
            {
                _continuous = null;
                _dictation = null;
                StopMicIfIdle();
            }
            _tts?.Dispose();
            _stt.Dispose();
        }
    }
}
