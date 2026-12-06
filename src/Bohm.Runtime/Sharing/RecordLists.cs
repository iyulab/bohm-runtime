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
    /// <summary>
    /// The lists <paramref name="items"/> keep whole, with their records, in key order: a key whose value is such an array, and
    /// each property holding such an array (with at least one record) of a key whose value is an object — <c>{ "items": [ … ] }</c>,
    /// the other common way to keep a list. Each list's records go to a collection named after the key, or after the property
    /// when that name is not taken by another list (otherwise <c>key.property</c>).
    /// </summary>
    public static IReadOnlyList<RecordList> Find(IReadOnlyDictionary<string, string> items)
    {
        var lists = new List<RecordList>();
        foreach (var (key, value) in items.OrderBy(i => i.Key, StringComparer.Ordinal))
        {
            if (key.Length is 0 or > RecordLedger.MaxNameLength || value.Length == 0 || value.TrimStart()[0] is not ('[' or '{')) continue;
            try
            {
                switch (JsonNode.Parse(value))
                {
                    case JsonArray array when Records(array) is { } records:
                        lists.Add(new RecordList(key, records));
                        break;
                    case JsonObject holder:
                        var held = holder.Where(p => p.Value is JsonArray { Count: > 0 } a && Records(a) is not null).ToList();
                        // The key holds nothing but its lists: once they are records, nothing is left to write under it.
                        var whole = held.Count == holder.Count;
                        foreach (var (property, node) in held)
                            lists.Add(new RecordList(key, Records((JsonArray)node!)!, property, whole));
                        break;
                }
            }
            catch (JsonException)
            {
                // Not JSON: not a list.
            }
        }

        // A property's name is the collection's, unless another list has it.
        var taken = lists.Where(l => l.Property is null).Select(l => l.Key).ToList();
        return [.. lists.Select(l => l.Property is null ? l
            : l with { Collection = lists.Count(o => (o.Property ?? o.Key) == l.Property) > 1 || taken.Contains(l.Property) || (l.Key + "." + l.Property).Length > RecordLedger.MaxNameLength
                ? (l.Key + "." + l.Property)[..Math.Min(RecordLedger.MaxNameLength, l.Key.Length + 1 + l.Property.Length)] : l.Property })];
    }

    private static List<JsonObject>? Records(JsonArray array) =>
        array.All(n => n is JsonObject) ? [.. array.Select(n => (JsonObject)n!.DeepClone())] : null;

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
                states.Add(new RecordState(list.Collection, id, rev, rev, at, author, value));
            }

        return new RecordPage(states.Count, states);
    }
}

/// <summary>
/// A list kept whole under storage key <paramref name="Key"/> — as its value, or as its <paramref name="Property"/> when the value is
/// an object (<paramref name="Whole"/>: the object holds nothing but lists).
/// </summary>
public sealed record RecordList(string Key, IReadOnlyList<JsonObject> Records, string? Property = null, bool Whole = true)
{
    /// <summary>The collection its records go to.</summary>
    public string Collection { get; init; } = Property ?? Key;
}
