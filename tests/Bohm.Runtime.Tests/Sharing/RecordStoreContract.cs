using System.Text.Json.Nodes;
using Bohm.Runtime.Sharing;

namespace Bohm.Runtime.Tests.Sharing;

/// <summary>
/// What every place an application's records are kept promises a page — the ledger on this computer and a company server's
/// alike: records are kept one by one, two people's writes both stay, a write made from an older revision of a record is
/// answered as a conflict instead of replacing it, sending the same operations again changes nothing, removal is told to
/// readers, and a reader waiting for news hears of a write at once.
/// </summary>
public abstract class RecordStoreContract
{
    /// <summary>Two writers of the same records — two people, or two pages — whose authors are <see cref="FirstAuthor"/> and <see cref="SecondAuthor"/>.</summary>
    protected abstract Task<(IRecordStore First, IRecordStore Second)> OpenAsync();

    protected abstract string FirstAuthor { get; }

    protected abstract string SecondAuthor { get; }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static JsonObject Book(string title, string who) => new() { ["title"] = title, ["who"] = who };

    [Fact]
    public async Task A_record_written_is_read_back_with_its_author_and_a_revision_the_store_gave()
    {
        var (first, _) = await OpenAsync();
        var result = await first.WriteAsync(new RecordWrite("tab-a", [new RecordOp(1, "loans", "r1", 0, Book("데미안", "이영희"))]), Cancel);

        var state = Assert.Single(result.Applied);
        Assert.Empty(result.Conflicts);
        Assert.Equal(1, result.Ack);
        var page = await first.ReadAsync(0, TimeSpan.Zero, Cancel);
        var read = Assert.Single(page.Changes);
        Assert.Equal(("loans", "r1", "데미안", FirstAuthor, state.Rev), (read.Collection, read.Id, (string?)read.Value!["title"], read.By, read.Rev));
        Assert.True(page.Seq >= read.Rev);
    }

    [Fact]
    public async Task Two_people_adding_at_once_both_keep_their_records()
    {
        var (first, second) = await OpenAsync();
        await Task.WhenAll(
            first.WriteAsync(new RecordWrite("tab-a", [new RecordOp(1, "loans", "a1", 0, Book("데미안", "이영희"))]), Cancel),
            second.WriteAsync(new RecordWrite("tab-b", [new RecordOp(1, "loans", "b1", 0, Book("모모", "한현우"))]), Cancel));

        var page = await second.ReadAsync(0, TimeSpan.Zero, Cancel);
        Assert.Equal(["a1", "b1"], page.Changes.Select(r => r.Id).Order(StringComparer.Ordinal));
        Assert.Equal([FirstAuthor, SecondAuthor], page.Changes.OrderBy(r => r.Id, StringComparer.Ordinal).Select(r => r.By));
    }

    [Fact]
    public async Task A_change_made_from_an_older_revision_is_answered_as_a_conflict_and_replaces_nothing()
    {
        var (first, second) = await OpenAsync();
        var made = Assert.Single((await first.WriteAsync(new RecordWrite("tab-a", [new RecordOp(1, "loans", "r1", 0, Book("데미안", "이영희"))]), Cancel)).Applied);
        // Both start from the same revision; the first change wins the record, the second is told.
        var won = await first.WriteAsync(new RecordWrite("tab-a", [new RecordOp(2, "loans", "r1", made.Rev, Book("데미안", "김철수"))]), Cancel);
        var late = await second.WriteAsync(new RecordWrite("tab-b", [new RecordOp(1, "loans", "r1", made.Rev, Book("데미안", "최다은"))]), Cancel);

        Assert.Single(won.Applied);
        Assert.Empty(late.Applied);
        var conflict = Assert.Single(late.Conflicts);
        Assert.Equal(("r1", "김철수", "최다은"), (conflict.Id, (string?)conflict.Current!.Value!["who"], (string?)conflict.Yours!["who"]));
        var stands = Assert.Single((await second.ReadAsync(0, TimeSpan.Zero, Cancel)).Changes);
        Assert.Equal("김철수", (string?)stands.Value!["who"]);

        // Made again from the revision now standing, the change goes in.
        var chosen = await second.WriteAsync(new RecordWrite("tab-b", [new RecordOp(2, "loans", "r1", conflict.Current.Rev, Book("데미안", "최다은"))]), Cancel);
        Assert.Single(chosen.Applied);
    }

    [Fact]
    public async Task A_record_nobody_has_seen_cannot_be_made_twice_under_one_id()
    {
        var (first, second) = await OpenAsync();
        await first.WriteAsync(new RecordWrite("tab-a", [new RecordOp(1, "loans", "same", 0, Book("데미안", "이영희"))]), Cancel);
        var other = await second.WriteAsync(new RecordWrite("tab-b", [new RecordOp(1, "loans", "same", 0, Book("모모", "한현우"))]), Cancel);

        Assert.Single(other.Conflicts);
    }

    [Fact]
    public async Task Operations_sent_again_are_applied_once()
    {
        var (first, _) = await OpenAsync();
        var write = new RecordWrite("tab-a", [new RecordOp(1, "loans", "r1", 0, Book("데미안", "이영희")), new RecordOp(2, "loans", "r2", 0, Book("모모", "이영희"))]);
        var once = await first.WriteAsync(write, Cancel);
        var again = await first.WriteAsync(write, Cancel);

        Assert.Equal(2, once.Applied.Count);
        Assert.Empty(again.Applied);
        Assert.Empty(again.Conflicts);
        Assert.Equal(2, again.Ack);
        Assert.Equal(once.Seq, again.Seq);
    }

    [Fact]
    public async Task A_removed_record_is_told_to_readers_and_no_longer_listed()
    {
        var (first, second) = await OpenAsync();
        var made = Assert.Single((await first.WriteAsync(new RecordWrite("tab-a", [new RecordOp(1, "loans", "r1", 0, Book("데미안", "이영희"))]), Cancel)).Applied);
        var removed = await second.WriteAsync(new RecordWrite("tab-b", [new RecordOp(1, "loans", "r1", made.Rev, null)]), Cancel);

        Assert.Null(Assert.Single(removed.Applied).Value);
        var news = await first.ReadAsync(made.Rev, TimeSpan.Zero, Cancel);
        Assert.Null(Assert.Single(news.Changes).Value);
        Assert.Empty((await first.ReadAsync(0, TimeSpan.Zero, Cancel)).Changes);
    }

    [Fact]
    public async Task A_reader_waiting_for_news_hears_of_a_write_at_once()
    {
        var (first, second) = await OpenAsync();
        var seq = (await first.ReadAsync(0, TimeSpan.Zero, Cancel)).Seq;
        var waiting = first.ReadAsync(seq, TimeSpan.FromSeconds(20), Cancel);
        await Task.Delay(200, Cancel);
        Assert.False(waiting.IsCompleted);

        var started = DateTimeOffset.UtcNow;
        await second.WriteAsync(new RecordWrite("tab-b", [new RecordOp(1, "loans", "r1", 0, Book("모모", "한현우"))]), Cancel);
        var page = await waiting;

        Assert.Equal("r1", Assert.Single(page.Changes).Id);
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task What_the_ledger_says_about_a_record_cannot_be_written_by_the_page()
    {
        var (first, _) = await OpenAsync();
        var sent = Book("데미안", "이영희");
        sent["_changedBy"] = "someone else";
        sent["_rev"] = 99;
        await first.WriteAsync(new RecordWrite("tab-a", [new RecordOp(1, "loans", "r1", 0, sent)]), Cancel);

        var read = Assert.Single((await first.ReadAsync(0, TimeSpan.Zero, Cancel)).Changes);
        Assert.Equal(FirstAuthor, read.By);
        Assert.False(read.Value!.ContainsKey("_changedBy"));
        Assert.False(read.Value.ContainsKey("_rev"));
    }
}

/// <summary>The contract, for the ledger on this computer.</summary>
public sealed class LocalRecordLedgerTests : RecordStoreContract, IAsyncDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("bohm-records-").FullName;
    private RecordLedger? _ledger;

    protected override string FirstAuthor => "나";

    protected override string SecondAuthor => "나";

    protected override async Task<(IRecordStore First, IRecordStore Second)> OpenAsync()
    {
        _ledger = await RecordLedger.OpenAsync(_folder);
        return (new AuthoredLedger(_ledger, FirstAuthor), new AuthoredLedger(_ledger, SecondAuthor));
    }

    public async ValueTask DisposeAsync()
    {
        if (_ledger is not null) await _ledger.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task Records_and_the_operations_already_handled_outlast_a_restart()
    {
        var write = new RecordWrite("tab-a", [new RecordOp(1, "loans", "r1", 0, new JsonObject { ["title"] = "데미안" })]);
        await using (var ledger = await RecordLedger.OpenAsync(_folder))
            await ledger.WriteAsync(write, "나", TestContext.Current.CancellationToken);

        await using var reopened = await RecordLedger.OpenAsync(_folder);
        var again = await reopened.WriteAsync(write, "나", TestContext.Current.CancellationToken);
        Assert.Empty(again.Applied);
        Assert.Equal("데미안", (string?)Assert.Single(reopened.List("loans")).Value!["title"]);
    }

    [Fact]
    public async Task Records_kept_another_way_come_in_keeping_their_ids_and_order()
    {
        await using var ledger = await RecordLedger.OpenAsync(_folder);
        var imported = await ledger.ImportAsync("loans", [new JsonObject { ["title"] = "어린 왕자" }, new JsonObject { ["_id"] = "kept", ["title"] = "코스모스" }, new JsonObject { ["title"] = "모모" }],
            "나", TestContext.Current.CancellationToken);

        Assert.Equal(3, imported.Count);
        Assert.Equal(["어린 왕자", "코스모스", "모모"], ledger.List("loans").Select(r => (string?)r.Value!["title"]));
        Assert.Equal("kept", ledger.List("loans")[1].Id);
    }
}
