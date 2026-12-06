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
}
