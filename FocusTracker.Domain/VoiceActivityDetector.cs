using System;
using System.Collections.Generic;

namespace FocusTracker.Domain
{
    // Простий детектор мови за гучністю: ріже потік з мікрофона (16 кГц, моно, float -1..1) на фрази.
    // Поріг підлаштовується під фоновий шум кімнати; фраза закінчується після паузи EndSilence.
    // Сам звук ніде не зберігається: фраза живе лише до розпізнавання.
    public sealed class VoiceActivityDetector
    {
        public const int SampleRate = 16000;
        private const int FrameSamples = SampleRate * 30 / 1000; // 30 мс
        private const int StartFrames = 3;                        // 90 мс гучного звуку — початок мови
        private const int PreRollFrames = 10;                     // 300 мс до початку, щоб не з'їсти перший склад
        private const float MinThreshold = 0.006f;
        private const float NoiseFactor = 3f;

        private readonly int _endSilenceFrames;
        private readonly int _maxFrames;
        private readonly int _minSpeechFrames;
        private readonly Queue<float[]> _preRoll = new();
        private readonly List<float[]> _speech = new();
        private float[] _partial = new float[FrameSamples];
        private int _partialCount;
        private int _loudRun;
        private int _silentRun;
        private int _voicedFrames;
        private bool _inSpeech;

        public VoiceActivityDetector(TimeSpan endSilence, TimeSpan maxLength, TimeSpan? minSpeech = null)
        {
            _endSilenceFrames = Math.Max(1, (int)(endSilence.TotalMilliseconds / 30));
            _maxFrames = Math.Max(1, (int)(maxLength.TotalMilliseconds / 30));
            _minSpeechFrames = Math.Max(1, (int)((minSpeech ?? TimeSpan.FromMilliseconds(300)).TotalMilliseconds / 30));
        }

        // Рівень фонового шуму (середньоквадратичне), до якого підлаштовано поріг
        public float NoiseFloor { get; private set; } = 0.003f;

        public float Threshold => Math.Max(MinThreshold, NoiseFloor * NoiseFactor);

        public bool InSpeech => _inSpeech;

        // Подає новий шматок звуку; повертає фрази, що закінчилися в ньому
        public List<float[]> Feed(ReadOnlySpan<float> samples)
        {
            var done = new List<float[]>();
            while (samples.Length > 0)
            {
                var take = Math.Min(FrameSamples - _partialCount, samples.Length);
                samples[..take].CopyTo(_partial.AsSpan(_partialCount));
                _partialCount += take;
                samples = samples[take..];
                if (_partialCount < FrameSamples) break;

                var frame = _partial;
                _partial = new float[FrameSamples];
                _partialCount = 0;
                if (OnFrame(frame) is { } phrase)
                    done.Add(phrase);
            }
            return done;
        }

        // Примусово завершує фразу (кнопку диктування відпустили); null — мови не було
        public float[]? Flush()
        {
            var phrase = _inSpeech && _voicedFrames >= _minSpeechFrames ? Join() : null;
            Reset();
            return phrase;
        }

        public void Reset()
        {
            _speech.Clear();
            _preRoll.Clear();
            _inSpeech = false;
            _loudRun = 0;
            _silentRun = 0;
            _voicedFrames = 0;
            _partialCount = 0;
        }

        private float[]? OnFrame(float[] frame)
        {
            var rms = Rms(frame);
            var loud = rms > Threshold;

            if (!_inSpeech)
            {
                _preRoll.Enqueue(frame);
                if (_preRoll.Count > PreRollFrames) _preRoll.Dequeue();
                _loudRun = loud ? _loudRun + 1 : 0;
                if (!loud)
                    NoiseFloor = NoiseFloor * 0.95f + rms * 0.05f;
                if (_loudRun < StartFrames) return null;

                _inSpeech = true;
                _speech.AddRange(_preRoll);
                _preRoll.Clear();
                _voicedFrames = _loudRun;
                _silentRun = 0;
                return null;
            }

            _speech.Add(frame);
            if (loud)
            {
                _voicedFrames++;
                _silentRun = 0;
            }
            else
            {
                _silentRun++;
            }

            if (_silentRun < _endSilenceFrames && _speech.Count < _maxFrames) return null;
            var phrase = _voicedFrames >= _minSpeechFrames ? Join() : null;
            Reset();
            return phrase;
        }

        private float[] Join()
        {
            var result = new float[_speech.Count * FrameSamples];
            for (var i = 0; i < _speech.Count; i++)
                _speech[i].CopyTo(result, i * FrameSamples);
            return result;
        }

        private static float Rms(float[] frame)
        {
            double sum = 0;
            foreach (var s in frame) sum += s * s;
            return (float)Math.Sqrt(sum / frame.Length);
        }
    }
}
