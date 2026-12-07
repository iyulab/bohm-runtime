using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bohm.Runtime.Sharing;

/// <summary>
/// A list an earlier version of an application keeps, as it stood when it was last carried into records: what it is compared with
/// when the application is changed again after going back, so that what was added, changed and removed there is told apart from
/// what was changed in the records.
/// </summary>
/// <param name="Key">The list's place — as <see cref="RecordList"/> names it — with <paramref name="Property"/>, <paramref name="Database"/> and <paramref name="Store"/>.</param>
/// <param name="Collection">The collection its items went to.</param>
public sealed record CarriedList(string Key, string? Property, string? Database, string? Store, string Collection, IReadOnlyList<CarriedItem> Items)
{
    /// <summary>Whether <paramref name="list"/> is kept in the same place.</summary>
    public bool IsOf(RecordList list)
    {
        ArgumentNullException.ThrowIfNull(list);
        return list.Key == Key && list.Property == Property && list.Database == Database && list.Store == Store;
    }

    /// <summary>
    /// The list as it now stands in <paramref name="items"/> or <paramref name="mirror"/> when nothing is left in it — such a list is
    /// not always found as one (<see cref="RecordLists.Find"/>) — or <see langword="null"/> when its place holds something else or cannot be read.
    /// </summary>
    public RecordList? Emptied(IReadOnlyDictionary<string, string> items, JsonNode? mirror)
    {
        ArgumentNullException.ThrowIfNull(items);
        bool empty;
        if (Database is null) empty = !items.TryGetValue(Key, out var value) || IsEmpty(value);
        else
        {
            var store = ((mirror as JsonObject)?["databases"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(d => Is(d["name"], Database))?["stores"] is JsonArray stores
                ? stores.OfType<JsonObject>().FirstOrDefault(s => Is(s["name"], Store)) : null;
            if (store?["records"] is not JsonArray rows) return null;
            // A store that is itself the list, or a box of named values that holds it under its key.
            empty = rows.Count == 0 || Key != Store && (rows.OfType<JsonArray>().FirstOrDefault(r => r.Count == 2 && Is(r[0], Key)) is not { } row
                || IsEmpty(row[1] is JsonValue v && v.TryGetValue<string>(out var text) ? text : row[1]?.ToJsonString() ?? "null"));
        }

        return empty ? new RecordList(Key, [], Property) { Database = Database, Store = Store, Collection = Collection } : null;
    }

    private bool IsEmpty(string value)
    {
        try
        {
            var node = JsonNode.Parse(value);
            foreach (var step in Property?.Split('.') ?? [])
            {
                if (node is not JsonObject holder) return false;
                node = holder[step];
                if (node is null) return true;
            }

            return node is null or JsonArray { Count: 0 } or JsonObject { Count: 0 };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool Is(JsonNode? node, string? text) => node is JsonValue v && v.TryGetValue<string>(out var s) && s == text;
}

/// <summary>An item of a carried list.</summary>
/// <param name="Own">The id it has in the list, when it has one.</param>
/// <param name="Id">The record it went to.</param>
/// <param name="Value">Its fields.</param>
/// <param name="Away">It was not in the list when the earlier version came back into use: that it is missing says nothing about what was done there.</param>
public sealed record CarriedItem(string? Own, string Id, JsonObject Value, bool Away = false);

/// <summary>Bringing what was done in an earlier version's list since it was carried into the records.</summary>
public static class CarriedLists
{
    /// <summary>
    /// The writes that bring <paramref name="list"/> into the records, and the list as carried by them.
    /// </summary>
    /// <remarks>
    /// Three states are compared: the list as it was carried (<paramref name="before"/>), the list now, and the record now. An item
    /// added to the list comes in. One changed there changes its record, field by field; when the same field was changed in the
    /// record too, the record stays and the item comes in beside it — neither change is lost, and the person sees both. One removed
    /// there removes its record, unless that was changed since. What was changed or removed only in the records stays so.
    /// </remarks>
    /// <param name="find">The record of an id as the ledger holds it.</param>
    /// <param name="ops">Where the writes are added, after those of other lists.</param>
    public static CarriedList Bring(CarriedList? before, RecordList list, Func<string, string, RecordState?> find, Func<int, string> newId, IList<RecordOp> ops)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(find);
        ArgumentNullException.ThrowIfNull(newId);
        ArgumentNullException.ThrowIfNull(ops);
        var collection = before?.Collection ?? list.Collection;
        var old = before?.Items ?? [];
        var now = list.Records.Select(r => (Own: RecordLists.IdOf(r), Value: Fields(r))).ToList();
        var from = Match(old, now);
        var items = new List<CarriedItem>();
        var written = ops.Where(o => o.Collection == collection).Select(o => o.Id).ToHashSet(StringComparer.Ordinal);

        void Write(string id, long over, JsonObject? value)
        {
            written.Add(id);
            ops.Add(new RecordOp(ops.Count + 1, collection, id, over, value));
        }

        bool Free(string id) => find(collection, id) is null && !written.Contains(id);
        string Add(string? own, JsonObject value)
        {
            var id = own is not null && Free(own) ? own : newId(ops.Count + 1);
            Write(id, 0, value);
            return id;
        }

        for (var i = 0; i < now.Count; i++)
        {
            var (own, value) = now[i];
            string id;
            if (from[i] is { } was)
            {
                id = was.Id;
                if (!JsonNode.DeepEquals(was.Value, value))
                {
                    if (find(collection, was.Id) is { Value: { } held } record && Merge(was.Value, value, held) is { } merged)
                    {
                        if (!JsonNode.DeepEquals(merged, held)) Write(record.Id, record.Rev, merged);
                    }
                    else id = Add(null, value);
                }
            }
            else if (own is not null && !written.Contains(own) && find(collection, own) is { Value: { } same } && JsonNode.DeepEquals(same, value)) id = own;
            else id = Add(own, value);
            items.Add(new CarriedItem(own, id, value));
        }

        var still = from.OfType<CarriedItem>().ToHashSet<CarriedItem>(ReferenceEqualityComparer.Instance);
        foreach (var gone in old.Where(o => !still.Contains(o)))
        {
            if (gone.Away) items.Add(gone);
            else if (find(collection, gone.Id) is { Value: { } held } record && gone.Value.All(f => JsonNode.DeepEquals(f.Value, held[f.Key]))) Write(record.Id, record.Rev, null);
        }

        return new CarriedList(list.Key, list.Property, list.Database, list.Store, collection, items);
    }

    /// <summary><paramref name="carried"/> with the items that are not in <paramref name="list"/> marked as away from it.</summary>
    public static CarriedList MarkAway(CarriedList carried, RecordList? list)
    {
        ArgumentNullException.ThrowIfNull(carried);
        var there = list is null ? [] : Match(carried.Items, [.. list.Records.Select(r => (RecordLists.IdOf(r), Fields(r)))]).OfType<CarriedItem>().ToHashSet<CarriedItem>(ReferenceEqualityComparer.Instance);
        return carried with { Items = [.. carried.Items.Select(i => i with { Away = !there.Contains(i) })] };
    }

    /// <summary>Whether <paramref name="list"/> still holds something as it was carried: the list is then the earlier version's, not a new one of the same name.</summary>
    public static bool Holds(CarriedList carried, RecordList list)
    {
        ArgumentNullException.ThrowIfNull(carried);
        ArgumentNullException.ThrowIfNull(list);
        if (!carried.IsOf(list)) return false;
        var marks = carried.Items.Select(i => Mark(i.Own, i.Value)).ToHashSet(StringComparer.Ordinal);
        return list.Records.Any(r => marks.Contains(Mark(RecordLists.IdOf(r), Fields(r))));
    }

    // For each item now, the carried one it is: the same in everything; else of the same id; else — for items without one — the one
    // most like it of those that stood in its place, after the same neighbour, when at least half of their fields are the same. Not
    // alike, it is another item: one removed and one added. One away stood in no place.
    private static CarriedItem?[] Match(IReadOnlyList<CarriedItem> old, List<(string? Own, JsonObject Value)> now)
    {
        var from = new int?[now.Count];
        var taken = new bool[old.Count];
        void Take(int i, int at) => (from[i], taken[at]) = (at, true);

        var same = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        var byId = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var at = 0; at < old.Count; at++)
        {
            var mark = Mark(old[at].Own, old[at].Value);
            if (!same.TryGetValue(mark, out var alike)) same[mark] = alike = new Queue<int>();
            alike.Enqueue(at);
            if (old[at].Own is { } own) byId.TryAdd(own, at);
        }

        for (var i = 0; i < now.Count; i++)
            if (same.TryGetValue(Mark(now[i].Own, now[i].Value), out var alike) && alike.TryDequeue(out var at)) Take(i, at);
        for (var i = 0; i < now.Count; i++)
            if (from[i] is null && now[i].Own is { } own && byId.TryGetValue(own, out var at) && !taken[at]) Take(i, at);

        var after = -1;
        for (var i = 0; i < now.Count; i++)
        {
            if (from[i] is null && now[i].Own is null)
            {
                var (best, most) = (-1, 0.5);
                for (var at = after + 1; at < old.Count && !taken[at]; at++)
                    if (old[at] is { Own: null, Away: false } && Likeness(old[at].Value, now[i].Value) is var like && (best < 0 ? like >= most : like > most)) (best, most) = (at, like);
                if (best >= 0) Take(i, best);
            }

            after = from[i] ?? after;
        }

        return [.. from.Select(at => at is { } f ? old[f] : null)];
    }

    private static string Mark(string? own, JsonObject fields) =>
        (own is null ? "" : "#" + own) + "\n" + string.Join('\n', fields.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => JsonValue.Create(f.Key).ToJsonString() + ":" + (f.Value?.ToJsonString() ?? "null")));

    private static double Likeness(JsonObject a, JsonObject b)
    {
        var names = a.Select(f => f.Key).Union(b.Select(f => f.Key), StringComparer.Ordinal).ToList();
        return names.Count == 0 ? 1 : (double)names.Count(n => a.ContainsKey(n) && b.ContainsKey(n) && JsonNode.DeepEquals(a[n], b[n])) / names.Count;
    }

    // What was changed from was to now, made in held; null when held was changed in the same field to something else.
    private static JsonObject? Merge(JsonObject was, JsonObject now, JsonObject held)
    {
        var merged = (JsonObject)held.DeepClone();
        foreach (var name in was.Select(f => f.Key).Union(now.Select(f => f.Key), StringComparer.Ordinal))
        {
            if (JsonNode.DeepEquals(was[name], now[name]) && was.ContainsKey(name) == now.ContainsKey(name)) continue;
            if (JsonNode.DeepEquals(held[name], now[name])) continue;
            if (!JsonNode.DeepEquals(held[name], was[name])) return null;
            if (now.ContainsKey(name)) merged[name] = now[name]?.DeepClone();
            else merged.Remove(name);
        }

        return merged;
    }

    // The application's own fields: those the ledger keeps of a record.
    private static JsonObject Fields(JsonObject record)
    {
        var fields = new JsonObject();
        foreach (var (name, node) in record)
            if (!name.StartsWith('_')) fields[name] = node?.DeepClone();
        return fields;
    }
}
