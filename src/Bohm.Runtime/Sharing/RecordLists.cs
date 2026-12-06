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
    /// The lists <paramref name="items"/> keep whole, with their records, in key order. A list is a collection of records written
    /// back all at once: an array of objects, or an object whose every value is an object (records keyed by their id — the key
    /// becomes the record's <c>_id</c>). It is the key's value, or a property of an object kept under the key (two levels deep at
    /// most) — <c>{ "items": [ … ], "view": "all" }</c>. Each list's records go to a collection named after the key, or after the
    /// property when that name is not taken by another list (otherwise <c>key.property</c>).
    /// </summary>
    public static IReadOnlyList<RecordList> Find(IReadOnlyDictionary<string, string> items)
    {
        var lists = new List<RecordList>();
        foreach (var (key, value) in items.OrderBy(i => i.Key, StringComparer.Ordinal))
        {
            if (key.Length is 0 or > RecordLedger.MaxNameLength || value.Length == 0 || value.TrimStart()[0] is not ('[' or '{')) continue;
            JsonNode? root;
            try
            {
                root = JsonNode.Parse(value);
            }
            catch (JsonException)
            {
                continue;   // Not JSON: not a list.
            }

            if (Records(root, top: true) is { } records)
            {
                lists.Add(new RecordList(key, records) { Keyed = root is JsonObject });
                continue;
            }

            if (root is not JsonObject holder) continue;
            foreach (var (property, records2, whole, keyed) in Held(holder, depth: 0))
                lists.Add(new RecordList(key, records2, property, whole) { Keyed = keyed });
        }

        // A property's name is the collection's, unless another list has it.
        var taken = lists.Where(l => l.Property is null).Select(l => l.Key).ToList();
        static string Name(RecordList l) => l.Property is null ? l.Key : l.Property[(l.Property.LastIndexOf('.') + 1)..];
        return [.. lists.Select(l => l.Property is null ? l
            : l with { Collection = lists.Count(o => Name(o) == Name(l)) > 1 || taken.Contains(Name(l)) || (l.Key + "." + l.Property).Length > RecordLedger.MaxNameLength
                ? (l.Key + "." + l.Property)[..Math.Min(RecordLedger.MaxNameLength, l.Key.Length + 1 + l.Property.Length)] : Name(l) })];
    }

    // The lists an object holds in its properties (and theirs, one level down): with whether the object holds nothing else.
    private static List<(string Property, List<JsonObject> Records, bool Whole, bool Keyed)> Held(JsonObject holder, int depth)
    {
        var found = new List<(string Property, List<JsonObject> Records, bool Keyed)>();
        var whole = true;
        foreach (var (property, node) in holder)
        {
            if (property.Length is 0 or > RecordLedger.MaxNameLength) { whole = false; continue; }
            if (Records(node, top: false) is { } records) found.Add((property, records, node is JsonObject));
            else if (depth == 0 && node is JsonObject inner && Held(inner, 1) is { Count: > 0 } deeper)
            {
                found.AddRange(deeper.Select(d => (property + "." + d.Property, d.Records, d.Keyed)));
                whole &= deeper.All(d => d.Whole);
            }
            else whole = false;
        }

        return [.. found.Select(f => (f.Property, f.Records, whole, f.Keyed))];
    }

    // The records <paramref name="node"/> is a list of: an array of objects (an empty one too, as a key's own value), or an object
    // of objects keyed by id — every key has a digit in it, or is the value of a field of its object (settings grouped by name,
    // like { light: {…}, dark: {…} }, are neither) — none of which is itself a collection. What is not surely records is left: an
    // application whose storage is not recognised is changed all the same, and what was not recognised is said to stay.
    private static List<JsonObject>? Records(JsonNode? node, bool top) => node switch
    {
        JsonArray array when (top || array.Count > 0) && array.All(n => n is JsonObject) => [.. array.Select(n => (JsonObject)n!.DeepClone())],
        JsonObject map when map.All(p => p.Value is JsonObject record && record.Count > 0 && !record.Any(f => IsCollection(f.Value)))
            && map.Count > 0 && map.All(p => p.Key.Any(char.IsAsciiDigit)
                || ((JsonObject)p.Value!).Any(f => f.Value is JsonValue v && v.TryGetValue<string>(out var s) && s == p.Key)) =>
            [.. map.Select(p =>
            {
                var record = (JsonObject)p.Value!.DeepClone();
                if (record["_id"] is not JsonValue) record["_id"] = p.Key;
                return record;
            })],
        _ => null,
    };

    /// <summary>
    /// Keys of <paramref name="items"/> that none of <paramref name="lists"/> takes whole and that may hold records, kept in a shape
    /// not recognised: structured data (a JSON object or array with something in it — records kept one key each, a list kept
    /// deeper, or settings), or text of more than one line or longer than a setting (<see cref="TextLength"/> characters) —
    /// records written as lines, say. A short value of one line is a setting. They stay on this computer when the application is
    /// shared.
    /// </summary>
    public static IReadOnlyList<string> Unrecognized(IReadOnlyDictionary<string, string> items, IReadOnlyList<RecordList> lists)
    {
        var taken = lists.Select(l => l.Key).ToHashSet(StringComparer.Ordinal);
        var left = new List<string>();
        foreach (var (key, value) in items.OrderBy(i => i.Key, StringComparer.Ordinal))
        {
            if (taken.Contains(key) || value.Length < 3) continue;
            JsonNode? root = null;
            try
            {
                root = JsonNode.Parse(value);
            }
            catch (JsonException)
            {
                // Not JSON: text.
            }

            var text = root is JsonValue scalar && scalar.TryGetValue<string>(out var inner) ? inner : root is null ? value : null;
            if (root is JsonObject { Count: > 0 } or JsonArray { Count: > 0 } || text is not null && IsTextOfRecords(text)) left.Add(key);
        }

        return left;
    }

    /// <summary>Text longer than this is not a setting: it may hold records.</summary>
    public const int TextLength = 200;

    private static bool IsTextOfRecords(string text) => text.Length > TextLength || text.Trim().Contains('\n', StringComparison.Ordinal);

    /// <summary>
    /// Whether <paramref name="html"/> keeps anything in the page's storage — any Web Storage it names (<c>localStorage</c>, also
    /// reached as <c>window["local" + "Storage"]</c>), or a store the runtime does not read (<see cref="Adoption.PageCompatibility.OtherStores"/>).
    /// </summary>
    public static bool KeepsInStorage(string html) =>
        html.Contains("Storage", StringComparison.Ordinal) || Adoption.PageCompatibility.OtherStores(html).Count > 0;

    /// <summary>
    /// Whether <paramref name="html"/> runs script: an application that keeps nothing anywhere this runtime can name may still
    /// keep things, in a way not foreseen — so it is never said to hold no records, only that where it keeps them was not found.
    /// </summary>
    public static bool RunsScript(string html) => html.Contains("<script", StringComparison.OrdinalIgnoreCase);

    private static bool IsCollection(JsonNode? node) =>
        node is JsonArray a && a.Count > 0 && a.All(n => n is JsonObject) || node is JsonObject o && o.Count >= 2 && o.All(p => p.Value is JsonObject);

    /// <summary>
    /// The records <paramref name="lists"/> would become, as a page would be given them before they are taken in: in order,
    /// keeping a record's own <c>_id</c>, numbered from 1.
    /// </summary>
    /// <summary>
    /// What identifies a record of a list as one already carried into records: its collection and its id when it has one, else its
    /// collection and its fields (the underscored ones left out, in name order). The same item read again from the same list has
    /// the same fingerprint; one added to the list since does not.
    /// </summary>
    public static string Fingerprint(string collection, JsonObject record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record["_id"] is JsonValue given && given.TryGetValue<string>(out var id) && id.Length > 0) return collection + "\n#" + id;
        var fields = new JsonObject();
        foreach (var (name, node) in record.Where(p => !p.Key.StartsWith('_')).OrderBy(p => p.Key, StringComparer.Ordinal))
            fields[name] = node?.DeepClone();
        return collection + "\n" + fields.ToJsonString();
    }

    /// <summary>The records of <paramref name="lists"/> whose fingerprint is not in <paramref name="carried"/>, list by list.</summary>
    /// <summary>
    /// <paramref name="items"/> without <paramref name="lists"/>: a list kept whole under its key takes the key away, one held in a
    /// property takes the property away (and the key, when nothing else is left there).
    /// </summary>
    public static IReadOnlyDictionary<string, string> Without(IReadOnlyDictionary<string, string> items, IReadOnlyList<RecordList> lists)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(lists);
        if (lists.Count == 0) return items;
        var left = new Dictionary<string, string>(items, StringComparer.Ordinal);
        foreach (var group in lists.GroupBy(l => l.Key, StringComparer.Ordinal))
        {
            if (!left.TryGetValue(group.Key, out var value)) continue;
            if (group.Any(l => l.Property is null) || JsonNode.Parse(value) is not JsonObject holder)
            {
                left.Remove(group.Key);
                continue;
            }

            foreach (var list in group)
            {
                var path = list.Property!.Split('.');
                var parent = path[..^1].Aggregate((JsonNode?)holder, (node, step) => node?[step]) as JsonObject;
                parent?.Remove(path[^1]);
            }

            if (holder.Count == 0) left.Remove(group.Key);
            else left[group.Key] = holder.ToJsonString();
        }

        return left;
    }

    public static IReadOnlyList<RecordList> NotCarried(IReadOnlyList<RecordList> lists, IReadOnlySet<string> carried) =>
        [.. lists.Select(l => l with { Records = [.. l.Records.Where(r => !carried.Contains(Fingerprint(l.Collection, r)))] })
            .Where(l => l.Records.Count > 0)];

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
    /// <summary>Kept as an object of records keyed by their id, rather than an array.</summary>
    public bool Keyed { get; init; }

    /// <summary>The collection its records go to.</summary>
    public string Collection { get; init; } = Property ?? Key;
}
