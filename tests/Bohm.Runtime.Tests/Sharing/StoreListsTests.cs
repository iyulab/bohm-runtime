using System.Text.Json.Nodes;
using Bohm.Runtime.Sharing;

namespace Bohm.Runtime.Tests.Sharing;

public sealed class StoreListsTests
{
    private static StoreLists Find(string stores, string database = "desk", params string[] taken) =>
        StoreLists.Find(JsonNode.Parse($$"""{"databases":[{"name":"{{database}}","version":1,"stores":[{{stores}}]}]}"""), taken);

    private static string Store(string name, string records, string keyPath = "\"id\"") =>
        $$"""{"name":"{{name}}","keyPath":{{keyPath}},"autoIncrement":false,"indexes":[],"records":[{{records}}]}""";

    [Fact]
    public void A_store_of_objects_is_a_list_known_by_its_keys_and_named_apart_from_one_already_there()
    {
        var found = Find(Store("rows", """["k",{"id":"k","n":1}],[7,{"id":7,"n":2}]"""));
        var list = Assert.Single(found.Lists);
        Assert.Equal("rows", list.Collection);
        Assert.Equal(["k", "7"], list.Records.Select(r => (string?)r["_id"]));
        Assert.Equal(["desk"], found.Whole);
        Assert.Equal("desk.rows", Assert.Single(Find(Store("rows", """[1,{"id":1}]"""), "desk", "rows").Lists).Collection);
    }

    [Fact]
    public void A_list_kept_whole_under_a_key_of_a_key_value_store_is_read_as_one_kept_in_storage()
    {
        var found = Find(Store("keyvaluepairs", """["loans",[{"title":"A"},{"title":"B"}]],["theme","dark"]""", "null"));
        Assert.Equal(("loans", 2), (Assert.Single(found.Lists).Collection, found.Lists[0].Records.Count));
        Assert.Equal(["desk"], found.Rest);   // the theme is there too
        Assert.Empty(found.Whole);
    }

    [Theory]
    [InlineData("rows", """[1,{"id":1,"photo":{"$b":"x"}}]""", "desk")]
    [InlineData("rows", """[1,{"id":1,"tags":{"$b":"s","v":["a"]}}]""", "desk")]
    [InlineData("rows", """[[1,2],{"id":1}]""", "desk")]
    [InlineData("settings", """["theme",{"id":"theme","value":"dark"}]""", "desk")]
    [InlineData("by-sequence", """[1,{"title":"A"}]""", "_pouch_loans")]
    public void What_a_record_cannot_carry_whole_is_left_and_said_to_be(string store, string records, string database)
    {
        var found = Find(Store(store, records), database);
        Assert.Empty(found.Lists);
        Assert.Equal([database], found.Rest);
        Assert.False(found.ReadsAll);
    }

    [Fact]
    public void The_database_a_version_that_keeps_records_was_given_is_not_read()
    {
        Assert.Equal(StoreLists.None.Lists, Find(Store("rows", """[1,{"id":1}]"""), StoreLists.AsidePrefix + "desk").Lists);
    }
}
