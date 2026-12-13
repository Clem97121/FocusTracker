using Xunit;
using FocusTracker.Data;
using FocusTracker.Data.Cloud;
using FocusTracker.Data.Services;
using FocusTracker.Domain;
using FocusTracker.Domain.Models;
using Microsoft.EntityFrameworkCore;

namespace FocusTracker.Tests;

public class CloudSyncTests
{
    private static readonly Guid Laptop = Guid.NewGuid();
    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Today);

    private static CloudHourlyRow Row(string app, int hour, double totalSeconds, DateOnly? date = null) =>
        new(Laptop, app, date ?? Today, hour, totalSeconds, totalSeconds / 2, DateTime.UtcNow);

    [Fact]
    public async Task Remote_rows_are_inserted_then_overwritten_and_programs_added()
    {
        using var db = new TestDb();
        var sync = new CloudSyncService(db);

        await sync.ApplyRemoteRowsAsync(new[] { Row("chrome", 10, 600), Row("code", 10, 300) });
        await sync.ApplyRemoteRowsAsync(new[] { Row("chrome", 10, 900) });

        using var ctx = db.CreateDbContext();
        var rows = await ctx.RemoteHourlyUsages.OrderBy(r => r.AppName).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal(TimeSpan.FromSeconds(900), rows[0].TotalTime);
        Assert.Equal(TimeSpan.FromSeconds(450), rows[0].ActiveTime);
        Assert.Equal(new[] { "chrome", "code" }, await ctx.TrackedPrograms.Select(p => p.Identifier).OrderBy(n => n).ToListAsync());
    }

    [Fact]
    public async Task Combined_stats_follow_selected_device()
    {
        using var db = new TestDb();
        var local = new AppUsageStatService(db);
        await local.AddOrUpdateUsageAsync("chrome", TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
        await new CloudSyncService(db).ApplyRemoteRowsAsync(new[] { Row("chrome", 10, 120), Row("code", 11, 30) });

        var scope = new StatsScope();
        var combined = new CombinedAppUsageStatService(local, db, scope);

        var all = await combined.GetStatsForTodayAsync();
        Assert.Equal(TimeSpan.FromSeconds(180), all.Single(s => s.AppName == "chrome").TotalTime);
        Assert.Equal(TimeSpan.FromSeconds(30), all.Single(s => s.AppName == "code").TotalTime);

        scope.SetThisDevice();
        Assert.Equal(TimeSpan.FromSeconds(60), Assert.Single(await combined.GetStatsForTodayAsync()).TotalTime);

        scope.SetRemoteDevice(Laptop);
        var laptop = await combined.GetStatsForTodayAsync();
        Assert.Equal(TimeSpan.FromSeconds(120), laptop.Single(s => s.AppName == "chrome").TotalTime);
        Assert.Equal(2, laptop.Count);

        scope.SetAllDevices();
        var hourly = await combined.GetHourlyStatsAsync(DateTime.Today);
        Assert.Contains(hourly, h => h.AppName == "code" && h.Hour == 11);
    }

    [Fact]
    public async Task Daily_limit_counts_time_from_all_devices()
    {
        using var db = new TestDb();
        var program = new TrackedProgram { Name = "game", Identifier = "game", Category = "Непродуктивні" };
        new TrackedProgramService(db).Add(program);
        await new RestrictionService(db).CreateAsync(new Restriction
        {
            Note = "limit",
            Rules = new List<RestrictionRule> { new() { RuleType = "max_total_seconds", Value = "1" } },
            Targets = new List<RestrictionToProgram> { new() { ProgramId = program.Id } }
        });

        var evaluator = new RestrictionEvaluator(db);
        await new AppUsageStatService(db).AddOrUpdateUsageAsync("game", TimeSpan.FromSeconds(40), TimeSpan.Zero);
        Assert.False(evaluator.TryGetViolatedRestrictions("game", TimeSpan.Zero, out _));

        // 40 с тут + 40 с на ноутбуці > 1 хв (у поточну годину: ліміт рахується від початку дня користувача)
        await new CloudSyncService(db).ApplyRemoteRowsAsync(new[] { Row("game", DateTime.Now.Hour, 40) });
        Assert.True(evaluator.TryGetViolatedRestrictions("game", TimeSpan.Zero, out _));
    }

    [Fact]
    public async Task Newer_program_settings_from_other_device_win()
    {
        using var db = new TestDb();
        var programs = new TrackedProgramService(db);
        programs.Add(new TrackedProgram { Name = "steam", Identifier = "steam", Category = "Суміжні", IsTracked = true });
        var sync = new CloudSyncService(db);
        var now = DateTime.UtcNow;

        // Нічого не змінювалось локально — беремо налаштування з хмари; нова програма додається
        await sync.ApplyRemoteProgramsAsync(new[]
        {
            new CloudProgramSettings("steam", "Непродуктивні", true, true, false, now.AddMinutes(-10), Laptop),
            new CloudProgramSettings("vlc", "Суміжні", true, false, true, now.AddMinutes(-10), Laptop)
        });
        var steam = programs.GetAll().Single(p => p.Identifier == "steam");
        Assert.Equal("Непродуктивні", steam.Category);
        Assert.True(steam.IsHidden);
        Assert.True(programs.GetAll().Single(p => p.Identifier == "vlc").IgnoreIdle);

        // Користувач змінив категорію тут — старіша хмарна зміна її не перетирає
        steam.Category = "Продуктивні";
        await new ProgramService(db, programs).UpdateAsync(steam);
        await sync.ApplyRemoteProgramsAsync(new[]
        {
            new CloudProgramSettings("steam", "Непродуктивні", true, false, false, now.AddMinutes(-5), Laptop)
        });
        Assert.Equal("Продуктивні", programs.GetAll().Single(p => p.Identifier == "steam").Category);

        // А новіша — перетирає
        await sync.ApplyRemoteProgramsAsync(new[]
        {
            new CloudProgramSettings("steam", "Суміжні", true, false, false, DateTime.UtcNow.AddMinutes(1), Laptop)
        });
        Assert.Equal("Суміжні", programs.GetAll().Single(p => p.Identifier == "steam").Category);
    }

    [Fact]
    public async Task Devices_removed_from_cloud_are_removed_locally()
    {
        using var db = new TestDb();
        var sync = new CloudSyncService(db);
        await sync.ApplyRemoteRowsAsync(new[] { Row("youtube", 10, 600) });
        await sync.ApplyRemoteActivityAsync(new[] { (Laptop, Today, new byte[180]) });

        await sync.RemoveGoneDevicesAsync(new HashSet<Guid> { Guid.NewGuid() });

        using var ctx = db.CreateDbContext();
        Assert.Empty(ctx.RemoteHourlyUsages);
        Assert.Empty(ctx.RemoteActivityDays);
    }

    [Fact]
    public async Task Devices_still_in_cloud_are_kept()
    {
        using var db = new TestDb();
        var sync = new CloudSyncService(db);
        await sync.ApplyRemoteRowsAsync(new[] { Row("youtube", 10, 600) });

        await sync.RemoveGoneDevicesAsync(new HashSet<Guid> { Laptop });

        using var ctx = db.CreateDbContext();
        Assert.Single(ctx.RemoteHourlyUsages);
    }

    [Fact]
    public async Task Local_usage_marks_rows_as_changed()
    {
        using var db = new TestDb();
        var before = DateTime.Now;

        await new AppUsageStatService(db).AddOrUpdateUsageAsync("code", TimeSpan.FromSeconds(5), TimeSpan.Zero);

        using var ctx = db.CreateDbContext();
        Assert.True((await ctx.HourlyAppUsageLogs.SingleAsync()).UpdatedAt >= before);
    }
}

public sealed class DeviceSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"focustracker-device-{Guid.NewGuid():N}");
    private string SettingsPath => Path.Combine(_dir, "settings.json");

    [Fact]
    public void Device_id_is_created_once_and_kept()
    {
        var first = new SettingsStore(SettingsPath).Current;

        Assert.NotEqual(Guid.Empty, first.DeviceId);
        Assert.Equal(Environment.MachineName, first.DeviceName);
        Assert.Equal(first.DeviceId, new SettingsStore(SettingsPath).Current.DeviceId);
    }

    [Fact]
    public void Update_keeps_other_fields()
    {
        var store = new SettingsStore(SettingsPath);
        store.Update(s => s.CloudSyncEnabled = true);
        store.Update(s => s.IdleThresholdMinutes = 9);

        var reloaded = new SettingsStore(SettingsPath).Current;
        Assert.True(reloaded.CloudSyncEnabled);
        Assert.Equal(9, reloaded.IdleThresholdMinutes);
        Assert.Equal(store.Current.DeviceId, reloaded.DeviceId);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }
}
