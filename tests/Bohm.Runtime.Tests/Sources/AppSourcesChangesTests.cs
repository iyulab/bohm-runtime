using Bohm.Runtime.Sources;

namespace Bohm.Runtime.Tests.Sources;

/// <summary>
/// What a source read on a schedule tells the person: what its rows became since they last looked (new rows, changed rows,
/// told apart by the first column) until they say they have seen it — and a schedule set to a local time of day, whose turn
/// missed while the browser was off is read once when it runs again.
/// </summary>
public sealed class AppSourcesChangesTests : IDisposable
{
    private sealed class SeoulClock(DateTimeOffset now) : TimeProvider
    {
        private static readonly TimeZoneInfo Seoul = TimeZoneInfo.CreateCustomTimeZone("test/seoul", TimeSpan.FromHours(9), "Seoul", "Seoul");

        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;

        public override TimeZoneInfo LocalTimeZone => Seoul;
    }

    private static readonly TimeSpan Kst = TimeSpan.FromHours(9);
    private static readonly SourceRule Notices = new("https://bids.example/list", "#notices", ["Title", "Deadline"]);

    private readonly string _folder = Directory.CreateTempSubdirectory("bohm-sources-changes-").FullName;
    private readonly SeoulClock _clock = new(new DateTimeOffset(2026, 12, 4, 9, 0, 30, Kst));

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private AppSources Open() => AppSources.Open(_folder, _clock);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private async Task<AppSources> ReadDailyAtNineAsync()
    {
        var sources = Open();
        await sources.DeclareAsync("notices", Notices, granted: true, Cancel);
        await sources.RecordAsync("notices", Notices.Site, Notices.Columns, [["Smart factory upkeep", "12-10"], ["Road repair", "12-12"]], Cancel);
        Assert.Equal(ScheduleOutcome.Scheduled, (await sources.ScheduleAsync("notices", TimeSpan.FromDays(1), aiRead: false, atMinute: 9 * 60, Cancel)).Outcome);
        return sources;
    }

    [Fact]
    public async Task A_daily_schedule_is_due_at_that_local_time_the_next_day()
    {
        var sources = await ReadDailyAtNineAsync();

        var source = Assert.Single(await sources.ListAsync(Cancel));
        Assert.Equal(540, source.Grant!.AtMinute);
        Assert.Equal(new DateTimeOffset(2026, 12, 5, 9, 0, 0, Kst), source.Watch!.NextAt);
        Assert.Empty(await sources.DueAsync(Cancel));
    }

    [Fact]
    public async Task A_turn_missed_while_the_browser_was_off_is_read_once_then_waits_for_the_next_day()
    {
        var sources = await ReadDailyAtNineAsync();
        _clock.Now = new DateTimeOffset(2026, 12, 7, 14, 0, 0, Kst);   // off for three days

        Assert.Single(await sources.DueAsync(Cancel));
        await sources.RecordScheduledAsync("notices", Notices.Site, Notices.Columns, [["Smart factory upkeep", "12-10"]], Cancel);

        Assert.Empty(await sources.DueAsync(Cancel));
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 9, 0, 0, Kst), Assert.Single(await sources.ListAsync(Cancel)).Watch!.NextAt);
    }

    [Fact]
    public async Task What_changed_since_the_person_last_looked_is_told_until_they_have_seen_it()
    {
        var sources = await ReadDailyAtNineAsync();
        Assert.Null(await sources.ChangesAsync("notices", Cancel));   // one reading: nothing to compare

        _clock.Now = _clock.Now.AddDays(1);
        await sources.RecordScheduledAsync("notices", Notices.Site, Notices.Columns,
            [["Smart factory upkeep", "12-15"], ["Road repair", "12-12"], ["Bridge check", "12-20"], ["Park lights", "12-21"]], Cancel);

        var changes = await sources.ChangesAsync("notices", Cancel);
        Assert.NotNull(changes);
        Assert.Equal(Notices.Columns, changes.Columns);   // cells come in the rule's order, whatever the columns are called
        Assert.Equal([["Bridge check", "12-20"], ["Park lights", "12-21"]], changes.Added);
        var changed = Assert.Single(changes.Changed);
        Assert.Equal(["Smart factory upkeep", "12-10"], changed.Before);
        Assert.Equal(["Smart factory upkeep", "12-15"], changed.After);
        Assert.Equal(3, changes.Count);
        Assert.Equal(0, changes.Removed);

        Assert.True(await sources.SeenAsync("notices", Cancel));
        Assert.Null(await Open().ChangesAsync("notices", Cancel));   // kept: reopening does not bring it back

        _clock.Now = _clock.Now.AddDays(1);
        await sources.RecordScheduledAsync("notices", Notices.Site, Notices.Columns,
            [["Smart factory upkeep", "12-15"], ["Bridge check", "12-20"], ["Park lights", "12-21"]], Cancel);
        var later = await sources.ChangesAsync("notices", Cancel);
        Assert.Equal((0, 1), (later!.Count, later.Removed));   // only what came after: one row gone
    }

    [Fact]
    public async Task Pages_the_person_picks_are_not_compared_with_each_other()
    {
        var sources = Open();
        await sources.DeclareAsync("saved", Notices with { Pick = true }, granted: true, Cancel);
        await sources.RecordAsync("saved", Notices.Site, Notices.Columns, [["Road repair", "12-12"]], Cancel);
        _clock.Now = _clock.Now.AddMinutes(1);
        await sources.RecordAsync("saved", Notices.Site, Notices.Columns, [["Bridge check", "12-20"]], Cancel);

        Assert.Null(await sources.ChangesAsync("saved", Cancel));
        Assert.Equal(2, (await sources.ReadingsAsync("saved", Cancel))!.Count);
    }
}
