using System.Text.Json.Nodes;
using Bohm.Runtime.Sharing;

namespace Bohm.Runtime.Tests.Sharing;

/// <summary>What was done in an earlier version's list since it was carried, done to the records.</summary>
public sealed class CarriedListsTests
{
    private readonly Dictionary<string, RecordState> _records = [];
    private long _seq;
    private int _ids;

    private static RecordList List(string json) => RecordLists.Find(new Dictionary<string, string> { ["loans"] = json })[0];

    private CarriedList Bring(CarriedList? before, string json) => Bring(before, List(json));

    private CarriedList Bring(CarriedList? before, RecordList list)
    {
        var ops = new List<RecordOp>();
        var after = CarriedLists.Bring(before, list, (_, id) => _records.GetValueOrDefault(id), _ => "n" + ++_ids, ops);
        foreach (var op in ops)
        {
            Assert.Equal(_records.GetValueOrDefault(op.Id)?.Rev ?? 0, op.Base);
            Set(op.Id, op.Value);
        }

        return after;
    }

    private void Set(string id, JsonObject? value) =>
        _records[id] = new RecordState("loans", id, ++_seq, _records.GetValueOrDefault(id)?.Created ?? _seq, DateTimeOffset.UnixEpoch, "me", (JsonObject?)value?.DeepClone());

    private void Set(string id, string json) => Set(id, (JsonObject)JsonNode.Parse(json)!);

    private string Live() => string.Join(" ", _records.Values.Where(r => r.Value is not null).OrderBy(r => r.Created).Select(r => string.Join("/", r.Value!.Select(f => f.Value?.ToString()))));

    [Theory]
    // Without ids: changed in place, removed, added before, removed and added, all the same, one of those alike removed.
    [InlineData("""[{"t":"A","n":1},{"t":"B","n":2}]""", """[{"t":"A","n":5},{"t":"B","n":2}]""", "A/5 B/2", 2)]
    [InlineData("""[{"t":"A","n":1},{"t":"B","n":2}]""", """[{"t":"B","n":2}]""", "B/2", 2)]
    [InlineData("""[{"t":"A","n":1}]""", """[{"t":"N","n":9},{"t":"A","n":1}]""", "A/1 N/9", 2)]
    [InlineData("""[{"t":"A","n":1}]""", """[{"t":"Z","n":9}]""", "Z/9", 2)]
    [InlineData("""[{"t":"A"},{"t":"A"}]""", """[{"t":"A"},{"t":"A"},{"t":"A"}]""", "A A A", 3)]
    [InlineData("""[{"t":"A"},{"t":"A"}]""", """[{"t":"A"}]""", "A", 2)]
    [InlineData("""[{"t":"A"},{"t":"B"}]""", "[]", "", 2)]
    // With ids.
    [InlineData("""[{"id":1,"t":"A"},{"id":2,"t":"B"}]""", """[{"id":2,"t":"C"}]""", "2/C", 2)]
    [InlineData("""[{"id":1,"t":"A"}]""", """[{"t":"A","id":1}]""", "1/A", 1)]
    public void What_was_done_in_the_list_is_done_to_the_records(string carried, string now, string expected, int everHeld)
    {
        var after = Bring(Bring(null, carried), now);
        Assert.Equal(expected, Live());
        Assert.Equal(everHeld, _records.Count);

        // Once: the same list again writes nothing.
        var seq = _seq;
        Bring(after, now);
        Assert.Equal(seq, _seq);
    }

    [Fact]
    public void What_was_changed_in_both_is_merged_by_field_and_kept_twice_when_it_is_the_same_field()
    {
        var carried = Bring(null, """[{"id":"a","t":"A","n":1},{"id":"b","t":"B","n":1},{"id":"c","t":"C","n":1}]""");
        Set("a", """{"id":"a","t":"A","n":2,"done":true}""");
        Set("b", """{"id":"b","t":"here","n":1}""");
        Set("c", (JsonObject?)null);
        Bring(carried, """[{"id":"a","t":"A2","n":1},{"id":"b","t":"there","n":1},{"id":"c","t":"C","n":1}]""");
        Assert.Equal("a/A2/2/True b/here/1 b/there/1", Live().Replace("true", "True", StringComparison.Ordinal));
    }

    [Fact]
    public void One_removed_from_the_list_stays_when_its_record_was_changed_and_goes_when_fields_were_only_added()
    {
        var carried = Bring(null, """[{"id":"a","t":"A"},{"id":"b","t":"B"}]""");
        Set("a", """{"id":"a","t":"changed"}""");
        Set("b", """{"id":"b","t":"B","done":false}""");
        Bring(carried, "[]");
        Assert.Equal("a/changed", Live());
    }

    [Fact]
    public void One_not_in_the_list_when_the_earlier_version_came_back_was_not_removed_there()
    {
        var carried = CarriedLists.MarkAway(Bring(null, """[{"id":"a","t":"A"},{"id":"b","t":"B"}]"""), List("""[{"id":"b","t":"B"}]"""));
        carried = Bring(carried, "[]");
        Assert.Equal("a/A", Live());
        carried = Bring(CarriedLists.MarkAway(carried, List("[]")), """[{"id":"c","t":"C"}]""");
        Assert.Equal("a/A c/C", Live());
        Assert.False(CarriedLists.Holds(carried, List("""[{"id":"x","t":"X"}]""")));
        Assert.True(CarriedLists.Holds(carried, List("""[{"id":"c","t":"C"},{"id":"x","t":"X"}]""")));
    }

    [Theory]
    [InlineData("loans", null, null, true)]
    [InlineData("loans", null, "[]", true)]
    [InlineData("loans", null, "not a list", false)]
    [InlineData("loans", null, "[1]", false)]
    [InlineData("state", "rows", """{"rows":[],"view":"all"}""", true)]
    [InlineData("state", "rows", """{"rows":{}}""", true)]
    [InlineData("state", "data.rows", """{"data":{"rows":[]}}""", true)]
    [InlineData("state", "rows", """{"rows":"packed"}""", false)]
    public void A_list_is_emptied_when_nothing_is_left_in_its_place_and_not_when_something_else_is(string key, string? property, string? value, bool emptied)
    {
        var items = value is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [key] = value };
        Assert.Equal(emptied, new CarriedList(key, property, null, null, "rows", []).Emptied(items, null) is not null);
    }

    [Theory]
    [InlineData("keys", "keys", "[]", true)]
    [InlineData("keys", "keys", "[[1,5]]", false)]
    [InlineData("rows", "box", """[["rows",[]]]""", true)]
    [InlineData("rows", "box", """[["other",1]]""", true)]
    [InlineData("rows", "box", """[["rows","packed"]]""", false)]
    public void A_store_is_emptied_when_its_mirror_says_so(string key, string store, string records, bool emptied)
    {
        var carried = new CarriedList(key, null, "desk", store, "keys", []);
        var mirror = JsonNode.Parse($$"""{"databases":[{"name":"desk","stores":[{"name":"{{store}}","records":{{records}}}]}]}""");
        Assert.Equal(emptied, carried.Emptied(new Dictionary<string, string>(), mirror) is not null);
        Assert.Null(carried.Emptied(new Dictionary<string, string>(), null));
    }
}
