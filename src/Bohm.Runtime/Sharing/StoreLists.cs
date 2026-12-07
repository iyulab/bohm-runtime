using System.Globalization;
using System.Text.Json.Nodes;

namespace Bohm.Runtime.Sharing;

/// <summary>
/// The records an application keeps in its IndexedDB databases, read from the mirror of them in its folder (written by its page):
/// each object store of plain objects is a list whose records carry their key as <c>_id</c>. A store used as a key-value box (one
/// whole list under a key, the way localForage and idb-keyval keep things) is read as the page's storage is
/// (<see cref="RecordLists.Find"/>).
/// </summary>
/// <param name="Lists">The lists found, with their records in key order.</param>
/// <param name="Whole">The databases in which everything kept is in <paramref name="Lists"/>.</param>
/// <param name="Rest">The databases that also keep something not recognised as records — it is not read further.</param>
public sealed record StoreLists(IReadOnlyList<RecordList> Lists, IReadOnlyList<string> Whole, IReadOnlyList<string> Rest)
{
    /// <summary>Nothing mirrored.</summary>
    public static StoreLists None { get; } = new([], [], []);

    /// <summary>Whether everything the databases keep is in <see cref="Lists"/> (and they keep something).</summary>
    public bool ReadsAll => Lists.Count > 0 && Rest.Count == 0;

    /// <summary>
    /// Put before the name of a database whose records the runtime carries, when a version that keeps records one by one opens
    /// it: that version gets a database of its own, and the earlier version's stays as it was.
    /// </summary>
    public const string AsidePrefix = "bohm-aside:";

    /// <param name="mirror">The mirror: <c>{ databases: [{ name, stores: [{ name, keyPath, autoIncrement, records: [[key, value]] }] }] }</c>.</param>
    /// <param name="taken">Collection names already given to other lists.</param>
    public static StoreLists Find(JsonNode? mirror, IReadOnlyCollection<string> taken)
    {
        ArgumentNullException.ThrowIfNull(taken);
        if (mirror is not JsonObject root || root["databases"] is not JsonArray databases) return None;
        var lists = new List<RecordList>();
        var whole = new List<string>();
        var rest = new List<string>();
        foreach (var database in databases.OfType<JsonObject>())
        {
            if (Text(database["name"]) is not { Length: > 0 } name || name.StartsWith(AsidePrefix, StringComparison.Ordinal) || database["stores"] is not JsonArray stores) continue;
            var found = new List<RecordList>();
            var all = true;
            foreach (var store in stores.OfType<JsonObject>())
            {
                if (store["records"] is not JsonArray { Count: > 0 } entries) continue;
                // A document database's own bookkeeping is not the application's records.
                var (read, complete) = name.StartsWith("_pouch_", StringComparison.Ordinal) ? ([], false) : Read(name, store, entries);
                found.AddRange(read);
                all &= complete;
            }

            lists.AddRange(found);
            if (!all) rest.Add(name);
            else if (found.Count > 0) whole.Add(name);
        }

        // A list's own name is its collection's, unless another list has it.
        var names = lists.GroupBy(l => l.Collection, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).Concat(taken).ToHashSet(StringComparer.Ordinal);
        return new StoreLists([.. lists.Select(l => !names.Contains(l.Collection) ? l : l with { Collection = Short($"{l.Database}.{l.Store}" + (l.Collection == l.Store ? "" : "." + l.Collection)) })], whole, rest);
    }

    private static (List<RecordList> Lists, bool Complete) Read(string database, JsonObject store, JsonArray entries)
    {
        if (Text(store["name"]) is not { Length: > 0 } name || IsSettings(name)) return ([], false);
        var rows = new List<(string Key, JsonNode? Value)>();
        foreach (var entry in entries)
        {
            if (entry is not JsonArray { Count: 2 } pair || KeyText(pair[0]) is not { Length: > 0 and <= RecordLedger.MaxNameLength } key || !TryPlain(pair[1], out var value)) return ([], false);
            rows.Add((key, value));
        }

        // Keys given from outside the values, and values that are not each a record: a box of named values.
        var box = store["keyPath"] is null && store["autoIncrement"]?.GetValue<bool>() != true;
        if (box && (rows.Any(r => r.Value is not JsonObject) || rows.Count == 1))
        {
            var items = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in rows) items[key] = value is JsonValue v && v.TryGetValue<string>(out var text) ? text : value?.ToJsonString() ?? "null";
            var held = RecordLists.Find(items);
            if (held.Count > 0 || rows.Any(r => r.Value is not JsonObject))
                return ([.. held.Select(l => l with { Database = database, Store = name })], RecordLists.Without(items, held).Count == 0);
        }

        if (rows.Any(r => r.Value is not JsonObject) || rows.Select(r => r.Key).Distinct(StringComparer.Ordinal).Count() != rows.Count) return ([], false);
        return ([new RecordList(Short(name), [.. rows.Select(r =>
        {
            var record = (JsonObject)r.Value!;
            record["_id"] = r.Key;
            return record;
        })]) { Database = database, Store = name }], true);
    }

    // Named for choices, not for what people add: each person's own, so never shared as records.
    private static bool IsSettings(string store) => store.ToLowerInvariant() is "setting" or "settings" or "config" or "configs" or "preference" or "preferences" or "prefs" or "options" or "meta" or "metadata";

    private static string Short(string name) => name.Length <= RecordLedger.MaxNameLength ? name : name[..RecordLedger.MaxNameLength];

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    private static string? KeyText(JsonNode? key) => Text(key) ?? (key is JsonValue v && v.TryGetValue<double>(out var number) ? number.ToString("R", CultureInfo.InvariantCulture) : null);

    /// <summary>
    /// The mirror's tagged value as plain JSON: a date as its ISO text (what a record keeps of one). False for a value JSON
    /// cannot carry (a file, binary data, a map or a set): its record is not recognised rather than carried without it.
    /// </summary>
    private static bool TryPlain(JsonNode? value, out JsonNode? plain)
    {
        plain = null;
        switch (value)
        {
            case null:
                return true;
            case JsonArray array:
                var items = new JsonArray();
                foreach (var item in array)
                {
                    if (!TryPlain(item, out var one)) return false;
                    items.Add(one);
                }

                plain = items;
                return true;
            case JsonObject tagged when Text(tagged["$b"]) is { } tag:
                if (tag == "d")
                {
                    plain = tagged["v"]?.DeepClone();
                    return true;
                }

                return tag == "o" && tagged["v"] is JsonObject inner && TryFields(inner, out plain);
            case JsonObject fields:
                return TryFields(fields, out plain);
            default:
                plain = value.DeepClone();
                return true;
        }
    }

    private static bool TryFields(JsonObject fields, out JsonNode? plain)
    {
        var result = new JsonObject();
        plain = result;
        foreach (var (name, node) in fields)
        {
            if (!TryPlain(node, out var one)) return false;
            result[name] = one;
        }

        return true;
    }
}
