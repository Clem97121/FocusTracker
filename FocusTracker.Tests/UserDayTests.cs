using FocusTracker.Domain;
using FocusTracker.Domain.Models;
using Xunit;

namespace FocusTracker.Tests;

public class UserDayTests
{
    private static byte[] Active(params (int From, int To)[] ranges)
    {
        var bitmap = MinuteBitmap.Create();
        foreach (var (from, to) in ranges)
            for (var m = from; m < to; m++) MinuteBitmap.Set(bitmap, m);
        return bitmap;
    }

    // Грав 14:00–01:00, спав до 13:00
    private static readonly Dictionary<DateTime, byte[]> Night = new()
    {
        [new DateTime(2026, 12, 12)] = Active((14 * 60, 1440)),
        [new DateTime(2026, 12, 13)] = Active((0, 60), (13 * 60, 13 * 60 + 30)),
    };

    private static DateTime Start(DateTime now) =>
        UserDay.Start(now, d => Night.TryGetValue(d, out var b) ? b : null);

    [Fact]
    public void Day_starts_at_wake_and_night_play_belongs_to_yesterday()
    {
        var start = Start(new DateTime(2026, 12, 13, 13, 30, 0));
        Assert.Equal(new DateTime(2026, 12, 13, 13, 0, 0), start);
        Assert.False(UserDay.HourIsAfter(new DateTime(2026, 12, 13), 0, start));
        Assert.True(UserDay.HourIsAfter(new DateTime(2026, 12, 13), 13, start));
    }

    [Fact]
    public void While_asleep_yesterday_continues()
    {
        var start = Start(new DateTime(2026, 12, 13, 10, 0, 0));
        Assert.Equal(new DateTime(2026, 12, 12, UserDay.FallbackHour, 0, 0), start);
        Assert.True(UserDay.HourIsAfter(new DateTime(2026, 12, 13), 0, start));
    }

    [Fact]
    public void Without_sleep_new_day_starts_at_fallback_hour()
    {
        var start = UserDay.Start(new DateTime(2026, 12, 13, 15, 0, 0), _ => null);
        Assert.Equal(new DateTime(2026, 12, 13, UserDay.FallbackHour, 0, 0), start);
    }
}
