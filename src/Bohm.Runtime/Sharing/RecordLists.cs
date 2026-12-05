using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bohm.Runtime.Sharing;

/// <summary>
/// Lists an application keeps whole under one storage key — the way an application written for one person keeps its records,
/// and the way two people's writes replace each other. A key holds such a list when its value is a JSON array whose items are
/// all objects (an empty array counts: it is a list with nothing in it yet).
/// </summary>
public static class RecordLists
{
    /// <summary>The keys of <paramref name="items"/> that hold a whole list, with the list's records, in key order.</summary>
    public static IReadOnlyList<RecordList> Find(IReadOnlyDictionary<string, string> items)
    {
        var lists = new List<RecordList>();
        foreach (var (key, value) in items.OrderBy(i => i.Key, StringComparer.Ordinal))
        {
            if (key.Length is 0 or > RecordLedger.MaxNameLength || value.Length == 0 || value.TrimStart()[0] != '[') continue;
            try
            {
                if (JsonNode.Parse(value) is JsonArray array && array.All(n => n is JsonObject))
                    lists.Add(new RecordList(key, array.Select(n => (JsonObject)n!.DeepClone()).ToList()));
            }
            catch (JsonException)
            {
                // Not JSON: not a list.
            }
        }

        return lists;
    }

    /// <summary>
    /// The records <paramref name="lists"/> would become, as a page would be given them before they are taken in: in order,
    /// keeping a record's own <c>_id</c>, numbered from 1.
    /// </summary>
    public static RecordPage AsPage(IReadOnlyList<RecordList> lists, string author, DateTimeOffset at)
    {
        var states = new List<RecordState>();
        foreach (var list in lists)
            foreach (var record in list.Records)
            {
                var rev = states.Count + 1;
                var id = record["_id"] is JsonValue given && given.TryGetValue<string>(out var text) && text.Length > 0 ? text : "p" + rev;
                var value = new JsonObject();
                foreach (var (name, node) in record)
                    if (!name.StartsWith('_')) value[name] = node?.DeepClone();
                states.Add(new RecordState(list.Key, id, rev, rev, at, author, value));
            }

        return new RecordPage(states.Count, states);
    }
}

/// <summary>A list kept whole under <paramref name="Key"/>.</summary>
public sealed record RecordList(string Key, IReadOnlyList<JsonObject> Records);
