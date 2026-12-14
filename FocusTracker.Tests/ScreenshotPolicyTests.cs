using FocusTracker.Domain;
using FocusTracker.Domain.Models;
using Xunit;

namespace FocusTracker.Tests;

public class ScreenshotPolicyTests
{
    [Theory]
    [InlineData("KeePassXC", "Database.kdbx")]
    [InlineData("chrome", "Вхід — monobank")]
    [InlineData("msedge", "New InPrivate tab")]
    [InlineData("", "anything")]
    public void ExcludedAppsAndTitlesAreNotCaptured(string app, string title)
    {
        Assert.True(ScreenshotPolicy.IsExcluded(app, title, ScreenshotPolicy.DefaultExcluded));
    }

    [Fact]
    public void OrdinaryWorkIsCaptured()
    {
        Assert.False(ScreenshotPolicy.IsExcluded("devenv", "FocusTracker - Microsoft Visual Studio", ScreenshotPolicy.DefaultExcluded));
        Assert.False(ScreenshotPolicy.IsExcluded("YouTube", "Lo-fi beats - YouTube", ScreenshotPolicy.DefaultExcluded));
    }

    [Fact]
    public void ParsesCommasAndLines()
    {
        Assert.Equal(new[] { "Steam", "Telegram" }, ScreenshotPolicy.ParseExcluded(" Steam,\nTelegram ; steam"));
        Assert.True(ScreenshotPolicy.IsExcluded("Telegram", "", "Steam\nTelegram"));
    }

    [Fact]
    public void DueOnlyWhenUserIsActiveAndIntervalPassed()
    {
        var now = new DateTime(2026, 12, 14, 15, 0, 0);
        Assert.True(ScreenshotPolicy.IsDue(now, now.AddMinutes(-10), now.AddSeconds(-20), 10));
        Assert.False(ScreenshotPolicy.IsDue(now, now.AddMinutes(-4), now.AddSeconds(-20), 10));
        Assert.False(ScreenshotPolicy.IsDue(now, now.AddMinutes(-30), now.AddMinutes(-5), 10));
    }

    [Fact]
    public void OffByDefault()
    {
        var s = new AppSettings().Normalized();
        Assert.False(s.ScreenshotsEnabled);
        Assert.Equal(AppSettings.DefaultScreenshotMinutes, s.ScreenshotMinutes);
    }
}
