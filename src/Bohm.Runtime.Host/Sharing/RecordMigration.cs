using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Bohm.Runtime.Sharing;
using LocalOrigin.Storage;

namespace Bohm.Runtime.Host.Sharing;

/// <summary>
/// Taking in a version of an application that keeps its records one by one (it uses <c>window.bohmRecords</c>): the items of the
/// lists the earlier version kept — whole under storage keys, or in IndexedDB databases mirrored into its folder — come in as
/// records, in order, with the ids they carried: what the preview showed (<see cref="PendingAsync"/>). The earlier version's
/// storage stays as it was, so going back to it finds its data.
/// The lists are noted as they were carried (<see cref="CarriedList"/>): changed again after going back, what was added, changed
/// and removed there since is done to the records (<see cref="CarriedLists.Bring"/>) — a record changed or deleted in the records
/// is never brought back from the earlier copy, and none comes in twice.
/// </summary>
internal static class RecordMigration
{
    /// <summary>The lists an application keeps, in its storage and in its browser databases.</summary>
    internal sealed record Kept(IReadOnlyList<RecordList> Lists, StoreLists Stores);

    public static async Task<Kept> FindAsync(AppRecords records, IReadOnlyDictionary<string, string> items, CancellationToken cancel)
    {
        var lists = RecordLists.Find(items);
        var stores = StoreLists.Find(await records.BrowserStoresAsync(cancel).ConfigureAwait(false), [.. lists.Select(l => l.Collection)]);
        return new Kept([.. lists, .. stores.Lists], stores);
    }

    /// <summary>
    /// Carries what <paramref name="before"/> kept into records when <paramref name="after"/> keeps them one by one and it did not.
    /// Between two versions that both do, nothing is carried: a list in storage is then the application's own, beside its records.
    /// The other way round — gone back to a version that keeps lists — what is in them then is noted: the version that keeps
    /// records may have written over them, and only what is removed from here on was removed by the person.
    /// </summary>
    public static async Task IntoRecordsAsync(HttpContext context, string appId, byte[] before, byte[] after, KeyValueStore storage, CancellationToken cancel)
    {
        var usesRecords = Adoption.AdoptedAppServing.UsesRecords(after);
        if (usesRecords == Adoption.AdoptedAppServing.UsesRecords(before)) return;
        var records = (await context.RequestServices.GetRequiredService<Adoption.OpenApps>().GetAsync(appId).ConfigureAwait(false)).Records;
        var items = storage.GetItems();
        var kept = await FindAsync(records, items, cancel).ConfigureAwait(false);
        var carried = await records.CarriedAsync(cancel).ConfigureAwait(false);
        if (!usesRecords)
        {
            if (carried.Count > 0)
                await records.SaveCarriedAsync([.. carried.Select(c => CarriedLists.MarkAway(c, kept.Lists.FirstOrDefault(c.IsOf)))], cancel).ConfigureAwait(false);
            return;
        }

        var ledger = await records.LedgerAsync(cancel).ConfigureAwait(false);
        await NoteUnreadAsync(records, ledger, items, kept, cancel).ConfigureAwait(false);
        var (ops, now) = await PlanAsync(records, ledger, items, kept, carried, _ => RecordLedger.NewId(), cancel).ConfigureAwait(false);
        if (ops.Count > 0)
            await ledger.WriteAsync(new RecordWrite("import-" + RecordLedger.NewId(), ops), RecordStores.Me, cancel).ConfigureAwait(false);
        await records.SaveCarriedAsync(now, cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// The records an application that keeps lists would have, were a version that keeps them one by one taken in now.
    /// </summary>
    /// <param name="Page">Its records, with those removed.</param>
    /// <param name="Merged">They are not just what its lists show: what was done in the version that kept records is among them.</param>
    internal sealed record Taken(RecordPage Page, bool Merged)
    {
        public IEnumerable<RecordState> Live => Page.Changes.Where(s => s.Value is not null);
    }

    public static async Task<Taken> TakenInAsync(AppRecords records, IReadOnlyDictionary<string, string> items, DateTimeOffset at, CancellationToken cancel)
    {
        var kept = await FindAsync(records, items, cancel).ConfigureAwait(false);
        var ledger = records.HasLedger ? await records.LedgerAsync(cancel).ConfigureAwait(false) : null;
        var page = ledger is null ? new RecordPage(0, []) : await ledger.ReadAsync(0, TimeSpan.Zero, cancel).ConfigureAwait(false);
        var carried = ledger is null ? [] : await records.CarriedAsync(cancel).ConfigureAwait(false);
        var (ops, now) = await PlanAsync(records, ledger, items, kept, carried, n => "p" + n.ToString(System.Globalization.CultureInfo.InvariantCulture), cancel).ConfigureAwait(false);
        var states = page.Changes.ToDictionary(s => (s.Collection, s.Id));
        foreach (var op in ops)
        {
            var rev = page.Seq + op.N;
            states[(op.Collection, op.Id)] = new RecordState(op.Collection, op.Id, rev, states.GetValueOrDefault((op.Collection, op.Id))?.Created ?? rev, at, RecordStores.Me, op.Value);
        }

        var shown = now.Where(c => kept.Lists.Any(c.IsOf)).SelectMany(c => c.Items.Where(i => !i.Away).Select(i => (c.Collection, Item: i))).ToList();
        var merged = shown.Count != states.Values.Count(s => s.Value is not null)
            || shown.Exists(s => states.GetValueOrDefault((s.Collection, s.Item.Id))?.Value is not { } value || !s.Item.Value.All(f => JsonNode.DeepEquals(f.Value, value[f.Key])));
        return new Taken(new RecordPage(page.Seq + ops.Count, [.. states.Values.OrderBy(s => s.Rev)]), merged);
    }

    // What taking in a version that keeps records one by one writes, and the lists as carried by it. A list whose place now holds
    // something else, or cannot be read, stays noted as it was: nothing says its items were removed.
    private static async Task<(List<RecordOp> Ops, List<CarriedList> Carried)> PlanAsync(AppRecords records, RecordLedger? ledger, IReadOnlyDictionary<string, string> items,
        Kept kept, IReadOnlyList<CarriedList> carried, Func<int, string> newId, CancellationToken cancel)
    {
        var ops = new List<RecordOp>();
        var now = new List<CarriedList>();
        RecordState? Find(string collection, string id) => ledger?.Find(collection, id);
        foreach (var list in kept.Lists) now.Add(CarriedLists.Bring(carried.FirstOrDefault(c => c.IsOf(list)), list, Find, newId, ops));
        var gone = carried.Where(c => !kept.Lists.Any(c.IsOf)).ToList();
        var mirror = gone.Exists(c => c.Database is not null) ? await records.BrowserStoresAsync(cancel).ConfigureAwait(false) : null;
        foreach (var list in gone) now.Add(list.Emptied(items, mirror) is { } empty ? CarriedLists.Bring(list, empty, Find, newId, ops) : list);
        return (ops, now);
    }

    /// <summary>
    /// The storage a page of a version that keeps records one by one is given: without the lists carried into its records. Its own
    /// code then cannot carry them again — copying the earlier list on each start brought every item in once more each time
    /// (whatever the change was asked to do, the runtime carries them). The keys stay in storage for the earlier version.
    /// <c>Aside</c> names the databases it is given anew for the same reason (<see cref="StoreLists.AsidePrefix"/>).
    /// </summary>
    public static async Task<(IReadOnlyDictionary<string, string> Items, IReadOnlyList<string> Aside)> ForPageAsync(AppRecords records, IReadOnlyDictionary<string, string> items, CancellationToken cancel)
    {
        if (!records.HasLedger) return (items, []);
        var kept = await FindAsync(records, items, cancel).ConfigureAwait(false);
        if (kept.Lists.Count == 0) return (items, []);
        var carried = await records.CarriedAsync(cancel).ConfigureAwait(false);
        var gone = kept.Lists.Where(l => carried.Any(c => CarriedLists.Holds(c, l))).ToList();
        return (RecordLists.Without(items, [.. gone.Where(l => l.Database is null)]),
            [.. kept.Stores.Whole.Where(d => gone.Exists(l => l.Database == d))]);
    }

    // What is not read as records is carried by the new version's own code, once, into an empty ledger. Changed since it was — the
    // earlier version gone back to and used — it is not carried again: that is noted, and said before the application is shared.
    private static async Task NoteUnreadAsync(AppRecords records, RecordLedger ledger, IReadOnlyDictionary<string, string> items, Kept kept, CancellationToken cancel)
    {
        var marks = new Dictionary<string, string>(StringComparer.Ordinal);
        static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        foreach (var key in RecordLists.Unrecognized(items, kept.Lists.Where(l => l.Database is null).ToList())) marks[key] = Hash(items[key]);
        if (kept.Stores.Rest.Count > 0 && await records.BrowserStoresAsync(cancel).ConfigureAwait(false) is JsonObject mirror && mirror["databases"] is JsonArray databases)
            foreach (var database in databases.OfType<JsonObject>())
                if ((string?)database["name"] is { } name && kept.Stores.Rest.Contains(name)) marks["indexeddb:" + name] = Hash(database.ToJsonString());
        var before = await records.UnreadAsync(cancel).ConfigureAwait(false);
        var behind = before is not null && ledger.Seq > 0 && (before.Behind || marks.Any(m => before.Marks.GetValueOrDefault(m.Key) != m.Value));
        if (marks.Count > 0 || before is not null) await records.SaveUnreadAsync(new UnreadStorage(marks, behind), cancel).ConfigureAwait(false);
    }
}
