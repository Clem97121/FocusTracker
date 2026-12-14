using Xunit;
using FocusTracker.Domain;

namespace FocusTracker.Tests;

public class SiteDetectorTests
{
    [Theory]
    [InlineData("Lofi beats - YouTube - Google Chrome", "YouTube")]
    [InlineData("(3) YouTube — Mozilla Firefox", "YouTube")]
    [InlineData("Feed | LinkedIn - Personal - Microsoft Edge", "LinkedIn")]
    [InlineData("Clem97121/FocusTracker - GitHub - Google Chrome", "GitHub")]
    [InlineData("Inbox (12) - me@gmail.com - Gmail - Google Chrome", "Gmail")]
    [InlineData("DevOps Engineer - Djinni - Opera", "Djinni")]
    public void Detects_known_sites(string title, string site) =>
        Assert.Equal(site, SiteDetector.Detect(title));

    [Theory]
    [InlineData("New Tab - Google Chrome")]
    [InlineData("How to use YouTube for learning - My blog - Google Chrome")]
    [InlineData("")]
    public void Unknown_titles_stay_with_browser(string title) =>
        Assert.Null(SiteDetector.Detect(title));
}

public class SiteFromUrlTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=abc", "YouTube")]
    [InlineData("https://m.youtube.com/", "YouTube")]
    [InlineData("https://github.com/Clem97121/FocusTracker", "GitHub")]
    [InlineData("https://mail.google.com/mail/u/0/#inbox", "Gmail")]
    [InlineData("https://docs.google.com/spreadsheets/d/1", "Google Sheets")]
    [InlineData("https://www.google.com.ua/search?q=devops", "Google")]
    [InlineData("https://console.aws.amazon.com/ec2", "AWS")]
    [InlineData("https://acme.atlassian.net/wiki/spaces/X", "Confluence")]
    [InlineData("https://news.ycombinator.com/", "ycombinator.com")]
    [InlineData("https://shop.example.com.ua/item", "example.com.ua")]
    public void Maps_url_to_site(string url, string site) =>
        Assert.Equal(site, SiteDetector.FromUrl(url));

    [Theory]
    [InlineData("chrome://newtab/")]
    [InlineData("edge://settings")]
    [InlineData("http://localhost:3000/")]
    [InlineData("http://192.168.0.1/")]
    [InlineData("file:///C:/notes.txt")]
    [InlineData("")]
    public void Browser_pages_have_no_site(string url) =>
        Assert.Null(SiteDetector.FromUrl(url));

    [Theory]
    [InlineData("Lofi beats - YouTube - Google Chrome", "Lofi beats - YouTube", true)]
    [InlineData("Inbox - Gmail and 3 more pages - Personal - Microsoft\u200b Edge", "Inbox - Gmail", true)]
    [InlineData("Other tab - Google Chrome", "Lofi beats - YouTube", false)]
    [InlineData("New Tab - Google Chrome", "", true)]
    public void Matches_tab_to_window(string window, string tab, bool expected) =>
        Assert.Equal(expected, SiteDetector.TitleMatches(window, tab));

    [Fact]
    public void Domains_are_not_hidden_as_services() =>
        Assert.False(ProgramDefaults.LooksLikeService("updates-installer.com"));
}
