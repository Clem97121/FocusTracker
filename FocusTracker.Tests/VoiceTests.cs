using System;
using System.Linq;
using FocusTracker.Domain;
using Xunit;

namespace FocusTracker.Tests;

public class VoiceTests
{
    [Theory]
    [InlineData("Коуч, что мне сейчас делать?", "Что мне сейчас делать?")]
    [InlineData("коуче скільки я сьогодні грав", "Скільки я сьогодні грав")]
    [InlineData("Эй, коуч! Запиши, что я поел", "Запиши, что я поел")]
    [InlineData("Coach, start focus", "Start focus")]
    [InlineData("Кауч. Я проснулся.", "Я проснулся.")]
    [InlineData("Коуч!", "")]
    public void RecognizesAddressToCoach(string heard, string rest)
    {
        Assert.True(VoicePhrase.TryAddressed(heard, out var actual));
        Assert.Equal(rest, actual);
    }

    [Theory]
    [InlineData("Мне надо купить хлеб")]
    [InlineData("Кочка на дороге")]
    [InlineData("Я сказал коучу, что устал")]
    public void IgnoresPhrasesNotAddressedToCoach(string heard)
    {
        Assert.False(VoicePhrase.TryAddressed(heard, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[музыка]")]
    [InlineData(" (смех) ... ")]
    [InlineData("Продолжение следует...")]
    [InlineData("Субтитры сделал DimaTorzok")]
    [InlineData("Дякую за перегляд!")]
    public void FiltersWhisperNoise(string heard)
    {
        Assert.True(VoicePhrase.IsNoise(heard));
    }

    [Fact]
    public void KeepsRealSpeech()
    {
        Assert.False(VoicePhrase.IsNoise("Я пошёл в магазин"));
        Assert.Equal("Привет мир", VoicePhrase.Clean(" [шум] Привет   мир (смех)"));
    }

    [Theory]
    [InlineData(null, "off")]
    [InlineData("wake", "wake")]
    [InlineData("all", "all")]
    [InlineData("garbage", "off")]
    public void NormalizesMode(string? mode, string expected)
    {
        Assert.Equal(expected, VoicePhrase.NormalizeMode(mode));
    }

    private static float[] Tone(double seconds, float amplitude) =>
        Enumerable.Range(0, (int)(seconds * VoiceActivityDetector.SampleRate))
            .Select(i => amplitude * (float)Math.Sin(i * 2 * Math.PI * 220 / VoiceActivityDetector.SampleRate))
            .ToArray();

    [Fact]
    public void CutsSpeechIntoPhrasesAfterPause()
    {
        var vad = new VoiceActivityDetector(TimeSpan.FromMilliseconds(600), TimeSpan.FromSeconds(30));
        Assert.Empty(vad.Feed(Tone(1, 0.001f)));      // тиша кімнати
        Assert.Empty(vad.Feed(Tone(1.2, 0.2f)));      // мова
        Assert.True(vad.InSpeech);
        var phrases = vad.Feed(Tone(1, 0.001f));      // пауза
        var phrase = Assert.Single(phrases);
        // Уся мова плюс шматок тиші до й після
        Assert.InRange(phrase.Length / (double)VoiceActivityDetector.SampleRate, 1.2, 2.4);
        Assert.False(vad.InSpeech);
    }

    [Fact]
    public void IgnoresShortClicksAndSteadyNoise()
    {
        var vad = new VoiceActivityDetector(TimeSpan.FromMilliseconds(600), TimeSpan.FromSeconds(30));
        Assert.Empty(vad.Feed(Tone(0.06, 0.3f)));     // клацання клавіатури
        Assert.Empty(vad.Feed(Tone(3, 0.002f)));
        Assert.Empty(vad.Feed(Tone(2, 0.002f)));
        Assert.False(vad.InSpeech);
    }

    [Fact]
    public void FlushReturnsUnfinishedPhrase()
    {
        var vad = new VoiceActivityDetector(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30));
        vad.Feed(Tone(0.5, 0.001f));
        vad.Feed(Tone(1, 0.2f));
        Assert.NotNull(vad.Flush());
        Assert.Null(vad.Flush());
    }

    [Fact]
    public void LongSpeechIsCutAtMaxLength()
    {
        var vad = new VoiceActivityDetector(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        var phrases = vad.Feed(Tone(5, 0.2f));
        Assert.NotEmpty(phrases);
    }
}
