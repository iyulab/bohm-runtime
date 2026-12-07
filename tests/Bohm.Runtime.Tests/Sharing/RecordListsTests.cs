using Bohm.Runtime.Sharing;

namespace Bohm.Runtime.Tests.Sharing;

public sealed class RecordListsTests
{
    [Fact]
    public void A_list_kept_as_a_key_s_value_or_inside_an_object_under_it_is_found_and_named_for_its_records()
    {
        var lists = RecordLists.Find(new Dictionary<string, string>
        {
            ["loans"] = """[{"title":"모모"}]""",
            ["library"] = """{"items":[{"title":"어린 왕자"},{"title":"코스모스"}],"theme":"dark"}""",
            ["shop"] = """{"loans":[{"title":"겹침"}]}""",
            ["settings"] = """{"columns":[],"theme":"dark"}""",
            ["note"] = "hello",
        });

        Assert.Equal([("library", "items", false, 2), ("loans", "loans", true, 1), ("shop", "shop.loans", true, 1)],
            lists.Select(l => (l.Key, l.Collection, l.Whole, l.Records.Count)));
    }

    [Fact]
    public void Records_kept_as_an_object_keyed_by_id_are_a_list_and_each_key_becomes_the_record_s_id_but_settings_grouped_by_topic_are_not()
    {
        var lists = RecordLists.Find(new Dictionary<string, string>
        {
            ["loanMap"] = """{"l1":{"book":"모모","who":"김철수"},"l2":{"book":"코스모스","who":"이영희"}}""",
            ["app"] = """{"data":{"rooms":{"r-1":{"name":"1번"},"r-2":{"name":"2번"}}},"view":"week"}""",
            ["prefs"] = """{"colors":{"bg":"#fff","fg":"#000"},"font":{"size":14}}""",
        });

        Assert.Equal([("app", "rooms", false, true), ("loanMap", "loanMap", true, true)], lists.Select(l => (l.Key, l.Collection, l.Whole, l.Keyed)));
        Assert.Equal(["l1", "l2"], lists[1].Records.Select(r => (string?)r["_id"]));
        Assert.Equal("data.rooms", lists[0].Property);
    }

    [Fact]
    public void Settings_named_by_topic_are_not_taken_for_records_and_what_is_not_recognised_is_named()
    {
        var items = new Dictionary<string, string>
        {
            ["visits"] = """[{"name":"김","org":"A"}]""",
            ["theme"] = """{"light":{"bg":"#fff","fg":"#000"},"dark":{"bg":"#000","fg":"#fff"}}""",
            ["rental:1"] = """{"item":"모니터"}""",
            ["edu"] = """{"app":{"data":{"signups":[{"name":"이"}]}}}""",
            ["view"] = "week",
        };
        var lists = RecordLists.Find(items);

        Assert.Equal(["visits"], lists.Select(l => l.Collection));
        Assert.Equal(["edu", "rental:1", "theme"], RecordLists.Unrecognized(items, lists));
    }

    [Fact]
    public void Text_of_more_than_one_line_or_longer_than_a_setting_may_hold_records_and_is_named()
    {
        var items = new Dictionary<string, string>
        {
            ["ledgerText"] = "노트북\t김\n모니터\t이",
            ["memo"] = new string('가', RecordLists.TextLength + 1),
            ["quoted"] = "\"a\\nb\"",
            ["view"] = "week",
            ["count"] = "12",
        };

        Assert.Equal(["ledgerText", "memo", "quoted"], RecordLists.Unrecognized(items, RecordLists.Find(items)));
    }

    [Fact]
    public void A_page_keeping_things_only_in_a_store_the_runtime_does_not_read_keeps_things_in_storage()
    {
        Assert.True(RecordLists.KeepsInStorage("<script>indexedDB.open('a', 1)</script>"));
        Assert.True(RecordLists.KeepsInStorage("<script>caches.open('v1')</script>"));
        Assert.False(RecordLists.KeepsInStorage("<p>1 + 1</p>"));
    }

    [Fact]
    public void Without_takes_a_whole_list_key_away_and_a_held_list_out_of_its_object()
    {
        var items = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["loans"] = """[{"title":"A"},{"title":"B"}]""",
            ["state"] = """{"theme":"dark","rows":[{"name":"x"}]}""",
            ["only"] = """{"rows":[{"name":"y"}]}""",
            ["theme"] = "dark",
        };
        var left = RecordLists.Without(items, RecordLists.Find(items));
        Assert.Equal(["state", "theme"], left.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("""{"theme":"dark"}""", left["state"]);
    }

    [Fact]
    public void Records_alike_in_everything_are_told_apart_and_one_changed_is_not_the_one_carried()
    {
        static IReadOnlyList<string> Marks(string value) => RecordLists.Fingerprints(RecordLists.Find(new Dictionary<string, string> { ["loans"] = value })[0]);

        var carried = Marks("""[{"t":"A"},{"t":"A"}]""").ToHashSet();
        Assert.Equal(2, carried.Count);
        Assert.Single(Marks("""[{"t":"A"},{"t":"A"},{"t":"A"}]"""), m => !carried.Contains(m));
        Assert.Equal(Marks("""[{"id":1,"t":"A"}]"""), Marks("""[{"t":"A","id":1}]"""));
        Assert.NotEqual(Marks("""[{"id":1,"t":"A"}]"""), Marks("""[{"id":1,"t":"B"}]"""));
        Assert.Equal("1", (string?)RecordLists.Find(new Dictionary<string, string> { ["loans"] = """[{"id":1,"t":"A"}]""" })[0].Records[0]["_id"]);
    }
}
