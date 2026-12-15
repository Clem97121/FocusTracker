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

        public static string ModelPath(string model) =>
            Path.Combine(ModelDirectory, model == "base" ? "ggml-base-q5_1.bin" : "ggml-small-q5_1.bin");

        public static bool IsDownloaded(string model) => File.Exists(ModelPath(model));

        public async Task<string> TranscribeAsync(float[] samples, string model, string language, CancellationToken token = default)
        {
            await _gate.WaitAsync(token);
            try
            {
                var factory = await LoadAsync(model, token);
                var builder = factory.CreateBuilder()
                    .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 2, 8))
                    // Підказка, щоб звертання писалось однаково
                    .WithPrompt("Коуч, FocusTracker.");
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
                Directory.CreateDirectory(ModelDirectory);
                Status?.Invoke($"Завантажую модель розпізнавання мови ({(model == "base" ? "~60" : "~190")} МБ, один раз)…");
                AppLog.Info($"Голос: завантаження моделі {model}");
                var type = model == "base" ? GgmlType.Base : GgmlType.Small;
                var temp = path + ".part";
                await using (var source = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(type, QuantizationType.Q5_1, token))
                await using (var file = File.Create(temp))
                    await source.CopyToAsync(file, token);
                File.Move(temp, path, true);
                Status?.Invoke("Модель завантажено.");
            }

            _factory = WhisperFactory.FromPath(path);
            _loadedModel = model;
            return _factory;
        }

        public void Dispose() => _factory?.Dispose();
    }
}
