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
/// Each item carried is noted by its fingerprint (<see cref="RecordLists.Fingerprint"/>): changed again after going back, only
/// the items added or changed there since come in — a record changed or deleted in the records is never brought back from the
/// earlier copy, and none comes in twice.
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
    /// </summary>
    public static async Task IntoRecordsAsync(HttpContext context, string appId, byte[] before, byte[] after, KeyValueStore storage, CancellationToken cancel)
    {
        if (!Adoption.AdoptedAppServing.UsesRecords(after) || Adoption.AdoptedAppServing.UsesRecords(before)) return;
        var records = (await context.RequestServices.GetRequiredService<Adoption.OpenApps>().GetAsync(appId).ConfigureAwait(false)).Records;
        var ledger = await records.LedgerAsync(cancel).ConfigureAwait(false);
        var items = storage.GetItems();
        var kept = await FindAsync(records, items, cancel).ConfigureAwait(false);
        var carried = await CarriedAsync(records, cancel).ConfigureAwait(false);
        await NoteUnreadAsync(records, ledger, items, kept, cancel).ConfigureAwait(false);
        var ops = Plan(ledger, kept.Lists, carried, _ => RecordLedger.NewId());
        if (ops.Count > 0)
            await ledger.WriteAsync(new RecordWrite("import-" + RecordLedger.NewId(), ops), RecordStores.Me, cancel).ConfigureAwait(false);
        foreach (var list in kept.Lists) carried.UnionWith(RecordLists.Fingerprints(list));
        await records.SaveCarriedAsync(carried, cancel).ConfigureAwait(false);
    }

    /// <summary>What taking in a version that keeps records one by one would write now: the list items not carried yet.</summary>
    public static async Task<IReadOnlyList<RecordOp>> PendingAsync(AppRecords records, KeyValueStore storage, CancellationToken cancel)
    {
        var kept = await FindAsync(records, storage.GetItems(), cancel).ConfigureAwait(false);
        var ledger = records.HasLedger ? await records.LedgerAsync(cancel).ConfigureAwait(false) : null;
        var carried = ledger is null ? [] : await CarriedAsync(records, cancel).ConfigureAwait(false);
        return Plan(ledger, kept.Lists, carried, n => "p" + n.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    // An item whose id the records have already is that record changed in the earlier version. It replaces the record when that is
    // still as it was carried; a record changed or removed here since stays as it is, and the item comes in beside it — neither
    // change is lost, and the person sees both.
    private static List<RecordOp> Plan(RecordLedger? ledger, IReadOnlyList<RecordList> lists, HashSet<string> carried, Func<int, string> newId)
    {
        var ops = new List<RecordOp>();
        foreach (var list in lists)
        {
            var marks = RecordLists.Fingerprints(list);
            for (var i = 0; i < marks.Count; i++)
            {
                if (carried.Contains(marks[i])) continue;
                var record = list.Records[i];
                var id = RecordLists.IdOf(record);
                long over = 0;
                if (id is not null && ops.Exists(o => o.Collection == list.Collection && o.Id == id)) id = null;
                else if (id is not null && ledger?.Find(list.Collection, id) is { } now)
                {
                    if (now.Value is not null && carried.Contains(MarkOf(now))) over = now.Rev;
                    else if (now.Value is not null && MarkOf(now) == marks[i]) continue;
                    else id = null;
                }

                ops.Add(new RecordOp(ops.Count + 1, list.Collection, id ?? newId(ops.Count + 1), over, record));
            }
        }

        return ops;
    }

    private static string MarkOf(RecordState state)
    {
        var record = (JsonObject)state.Value!.DeepClone();
        record["_id"] = state.Id;
        return RecordLists.Fingerprint(state.Collection, record);
    }

    /// <summary>
    /// The storage a page of a version that keeps records one by one is given: without the lists carried into its records. Its own
    /// code then cannot carry them again — copying the earlier list on each start brought every item in once more each time
    /// (whatever the change was asked to do, the runtime carries them). The keys stay in storage for the earlier version.
    /// <c>Aside</c> names the databases it is given anew for the same reason (<see cref="StoreLists.AsidePrefix"/>), and
    /// <c>Added</c> is how many items of those lists are not carried yet (the earlier version is in use again).
    /// </summary>
    public static async Task<(IReadOnlyDictionary<string, string> Items, IReadOnlyList<string> Aside, int Added)> ForPageAsync(AppRecords records, IReadOnlyDictionary<string, string> items, CancellationToken cancel)
    {
        if (!records.HasLedger) return (items, [], 0);
        var kept = await FindAsync(records, items, cancel).ConfigureAwait(false);
        if (kept.Lists.Count == 0) return (items, [], 0);
        var carried = await CarriedAsync(records, cancel).ConfigureAwait(false);
        var gone = kept.Lists.Where(l => RecordLists.Fingerprints(l).Any(carried.Contains)).ToList();
        return (RecordLists.Without(items, [.. gone.Where(l => l.Database is null)]),
            [.. kept.Stores.Whole.Where(d => gone.Exists(l => l.Database == d))],
            gone.Sum(l => RecordLists.Fingerprints(l).Count(m => !carried.Contains(m))));
    }

    // None noted: nothing was carried — a list beside the records of an application that always kept them one by one is its own.
    private static async Task<HashSet<string>> CarriedAsync(AppRecords records, CancellationToken cancel) =>
        await records.CarriedAsync(cancel).ConfigureAwait(false) ?? new HashSet<string>(StringComparer.Ordinal);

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
