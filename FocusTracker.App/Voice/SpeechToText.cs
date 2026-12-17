using FocusTracker.App.Helpers;
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Whisper.net;
using Whisper.net.Ggml;

namespace FocusTracker.App.Voice
{
    // Локальне розпізнавання мови (whisper.cpp через Whisper.net). Модель качається один раз
    // у %LOCALAPPDATA%\FocusTracker\models; звук нікуди не відправляється.
    public sealed class SpeechToText : IDisposable
    {
        private static readonly string ModelDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FocusTracker", "models");

        private readonly SemaphoreSlim _gate = new(1, 1);
        private WhisperFactory? _factory;
        private string? _loadedModel;

        // Модель качається (перший запуск) — показати користувачу
        public event Action<string>? Status;

        // turbo — Whisper large-v3-turbo (q8_0): найточніша для російської/української, рахується на відеокарті
        // через Vulkan (досить драйвера NVIDIA/AMD), без GPU — на процесорі (повільніше, але працює)
        private static (string File, GgmlType Type, QuantizationType Quant, int SizeMb) Spec(string model) => model switch
        {
            "base" => ("ggml-base-q5_1.bin", GgmlType.Base, QuantizationType.Q5_1, 60),
            "turbo" => ("ggml-large-v3-turbo-q8_0.bin", GgmlType.LargeV3Turbo, QuantizationType.Q8_0, 880),
            _ => ("ggml-small-q5_1.bin", GgmlType.Small, QuantizationType.Q5_1, 190),
        };

        public static string ModelPath(string model) => Path.Combine(ModelDirectory, Spec(model).File);

        public static bool IsDownloaded(string model) => File.Exists(ModelPath(model));

        public async Task<string> TranscribeAsync(float[] samples, string model, string language, CancellationToken token = default)
        {
            await _gate.WaitAsync(token);
            try
            {
                var factory = await LoadAsync(model, token);
                var builder = factory.CreateBuilder()
                    .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 2, 8))
                    // Підказка зі словами, які часто звучать: звертання й назви пишуться однаково
                    .WithPrompt("Коуч, привет. Я работаю над FocusTracker, дипломом и задачами на сегодня.");
                builder = language == "auto" ? builder.WithLanguageDetection() : builder.WithLanguage(language);
                await using var processor = builder.Build();

                var text = new StringBuilder();
                await foreach (var segment in processor.ProcessAsync(samples, token))
                    text.Append(segment.Text);
                return text.ToString().Trim();
            }
            finally
            {
                _gate.Release();
            }
        }

        // Звільнити пам'ять (модель small займає ~300 МБ), коли голос довго не потрібен
        public void Unload()
        {
            _gate.Wait();
            try
            {
                _factory?.Dispose();
                _factory = null;
                _loadedModel = null;
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<WhisperFactory> LoadAsync(string model, CancellationToken token)
        {
            if (_factory != null && _loadedModel == model) return _factory;
            _factory?.Dispose();
            _factory = null;

            var path = ModelPath(model);
            if (!File.Exists(path))
            {
                var spec = Spec(model);
                Directory.CreateDirectory(ModelDirectory);
                var freeMb = new DriveInfo(Path.GetPathRoot(ModelDirectory)!).AvailableFreeSpace / (1024 * 1024);
                if (freeMb < spec.SizeMb + 500)
                {
                    var message = $"Мало місця на диску для моделі ({spec.SizeMb} МБ, вільно {freeMb} МБ).";
                    Status?.Invoke(message);
                    throw new IOException(message);
                }
                Status?.Invoke($"Завантажую модель розпізнавання мови (~{spec.SizeMb} МБ, один раз)…");
                AppLog.Info($"Голос: завантаження моделі {model}");
                var temp = path + ".part";
                await using (var source = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(spec.Type, spec.Quant, token))
                await using (var file = File.Create(temp))
                    await source.CopyToAsync(file, token);
                File.Move(temp, path, true);
                Status?.Invoke("Модель завантажено.");
            }

            _factory = WhisperFactory.FromPath(path);
            _loadedModel = model;
            // Яка бібліотека реально завантажилась (vulkan = відеокарта, cpu = процесор)
            AppLog.Info($"Голос: модель {model}, бекенд {Whisper.net.LibraryLoader.RuntimeOptions.LoadedLibrary}; {WhisperFactory.GetRuntimeInfo()}");
            return _factory;
        }

        public void Dispose() => _factory?.Dispose();
    }
}
