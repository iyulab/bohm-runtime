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
        JsonArray array when (top || array.Count > 0) && array.All(n => n is JsonObject) => WithIds([.. array.Select(n => (JsonObject)n!.DeepClone())]),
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

    // Records that each have an id of their own (text or a number, no two the same) are known by it: one changed later in the same
    // list is then the same record, not another.
    private static List<JsonObject> WithIds(List<JsonObject> records)
    {
        var ids = records.Select(r => r["_id"] is null && r["id"] is JsonValue v && v.GetValueKind() is JsonValueKind.String or JsonValueKind.Number ? r["id"]!.ToString() : null).ToList();
        if (ids.Any(i => i is not { Length: > 0 and <= RecordLedger.MaxNameLength }) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Count) return records;
        for (var i = 0; i < records.Count; i++) records[i]["_id"] = ids[i];
        return records;
    }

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
    /// What identifies a record of a list as one already carried into records: its collection, its id when it has one, and
    /// its fields (the underscored ones left out, in name order). The same item read again from the same list has the same
    /// fingerprint; one added to the list or changed in it since does not.
    /// </summary>
    public static string Fingerprint(string collection, JsonObject record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var fields = new JsonObject();
        foreach (var (name, node) in record.Where(p => !p.Key.StartsWith('_')).OrderBy(p => p.Key, StringComparer.Ordinal))
            fields[name] = node?.DeepClone();
        return collection + "\n" + (IdOf(record) is { } id ? "#" + id + "\n" : "") + fields.ToJsonString();
    }

    /// <summary>The id <paramref name="record"/> carries (<c>_id</c>), when it has one a ledger can keep.</summary>
    public static string? IdOf(JsonObject record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record["_id"] is JsonValue given && given.TryGetValue<string>(out var id) && id.Length is > 0 and <= RecordLedger.MaxNameLength ? id : null;
    }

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

    /// <summary>
    /// The fingerprint of each record of <paramref name="list"/>, in order. Records alike in everything are told apart by how many
    /// came before: one more of them added later is one not carried yet.
    /// </summary>
    public static IReadOnlyList<string> Fingerprints(RecordList list)
    {
        ArgumentNullException.ThrowIfNull(list);
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        return [.. list.Records.Select(r =>
        {
            var mark = Fingerprint(list.Collection, r);
            var before = seen.GetValueOrDefault(mark);
            seen[mark] = before + 1;
            return before == 0 ? mark : mark + "\n*" + before.ToString(System.Globalization.CultureInfo.InvariantCulture);
        })];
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

    /// <summary>The IndexedDB database it is kept in, when it is not in the page's storage.</summary>
    public string? Database { get; init; }

    /// <summary>The object store of <see cref="Database"/> it is — or, when its name is not <see cref="Key"/>, the one that holds it under that key.</summary>
    public string? Store { get; init; }

    /// <summary>The collection its records go to.</summary>
    public string Collection { get; init; } = Property ?? Key;
}
