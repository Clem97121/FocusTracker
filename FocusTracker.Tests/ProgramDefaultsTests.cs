using FocusTracker.Domain;
using Xunit;

namespace FocusTracker.Tests;

public class ProgramDefaultsTests
{
    [Theory]
    [InlineData("code", ProgramDefaults.Productive)]
    [InlineData("GitHub", ProgramDefaults.Productive)]
    [InlineData("dota2", ProgramDefaults.Unproductive)]
    [InlineData("YouTube", ProgramDefaults.Unproductive)]
    [InlineData("Telegram", ProgramDefaults.Neutral)]
    [InlineData("something_unknown", ProgramDefaults.Neutral)]
    public void CategoryForKnownApps(string app, string expected) =>
        Assert.Equal(expected, ProgramDefaults.CategoryFor(app));

    [Theory]
    [InlineData("SearchHost", true)]
    [InlineData("ShellExperienceHost", true)]
    [InlineData("GoogleUpdate", true)]
    [InlineData("DiscordSetup", true)]
    [InlineData("steamwebhelper", false)]
    [InlineData("chrome", false)]
    [InlineData("Telegram", false)]
    public void HidesServiceProcesses(string app, bool hidden) =>
        Assert.Equal(hidden, ProgramDefaults.LooksLikeService(app));

    [Fact]
    public void NewProgramKeepsCloudPriority()
    {
        var program = ProgramDefaults.Create("SearchHost");
        Assert.True(program.IsHidden);
        Assert.True(program.IsTracked);
        Assert.Null(program.SettingsUpdatedAt);
    }
}
