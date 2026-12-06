using Bohm.Runtime.Sharing;
using LocalOrigin.Storage;

namespace Bohm.Runtime.Host.Sharing;

/// <summary>
/// Taking in a version of an application that keeps its records one by one (it uses <c>window.bohmRecords</c>): the items of the
/// lists the earlier version kept whole under storage keys come in as records, in order, with the ids they carried — what the
/// preview showed (<see cref="Pending"/>). The keys stay as they were, so going back to the earlier version finds its data.
/// Each item carried is noted by its fingerprint (<see cref="RecordLists.Fingerprint"/>): changed again after going back, only
/// the items added there since come in — a record changed or deleted in the records is never brought back from the earlier
/// copy, and none comes in twice.
/// </summary>
internal static class RecordMigration
{
    public static async Task IntoRecordsAsync(HttpContext context, string appId, byte[] html, KeyValueStore storage, CancellationToken cancel)
    {
        if (!Adoption.AdoptedAppServing.UsesRecords(html)) return;
        var app = await context.RequestServices.GetRequiredService<Adoption.OpenApps>().GetAsync(appId).ConfigureAwait(false);
        var ledger = await app.Records.LedgerAsync(cancel).ConfigureAwait(false);
        var lists = RecordLists.Find(storage.GetItems());
        var carried = await CarriedAsync(app.Records, ledger, lists, cancel).ConfigureAwait(false);
        foreach (var list in RecordLists.NotCarried(lists, carried))
        {
            await ledger.ImportAsync(list.Collection, list.Records, RecordStores.Me, cancel).ConfigureAwait(false);
            foreach (var record in list.Records) carried.Add(RecordLists.Fingerprint(list.Collection, record));
        }
        await app.Records.SaveCarriedAsync(carried, cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// The list items a version that keeps records one by one would take in now: those not carried yet. A ledger written before
    /// carried items were noted counts everything in the lists as carried — what it took in then cannot be told apart.
    /// </summary>
    public static async Task<IReadOnlyList<RecordList>> Pending(AppRecords records, KeyValueStore storage, CancellationToken cancel)
    {
        var lists = RecordLists.Find(storage.GetItems());
        if (!records.HasLedger) return lists;
        var ledger = await records.LedgerAsync(cancel).ConfigureAwait(false);
        return RecordLists.NotCarried(lists, await CarriedAsync(records, ledger, lists, cancel).ConfigureAwait(false));
    }

    /// <summary>
    /// The storage a page of a version that keeps records one by one is given: without the lists carried into its records. Its own
    /// code then cannot carry them again — copying the earlier list on each start brought every item in once more each time
    /// (whatever the change was asked to do, the runtime carries them). The keys stay in storage for the earlier version.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string>> PageItemsAsync(AppRecords records, IReadOnlyDictionary<string, string> items, CancellationToken cancel)
    {
        var lists = RecordLists.Find(items);
        if (lists.Count == 0 || !records.HasLedger) return items;
        var carried = await CarriedAsync(records, await records.LedgerAsync(cancel).ConfigureAwait(false), lists, cancel).ConfigureAwait(false);
        return RecordLists.Without(items, [.. lists.Where(l => l.Records.Any(r => carried.Contains(RecordLists.Fingerprint(l.Collection, r))))]);
    }

    private static async Task<HashSet<string>> CarriedAsync(AppRecords records, RecordLedger ledger, IReadOnlyList<RecordList> lists, CancellationToken cancel)
    {
        if (await records.CarriedAsync(cancel).ConfigureAwait(false) is { } noted) return noted;
        return ledger.Seq == 0
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(lists.SelectMany(l => l.Records.Select(r => RecordLists.Fingerprint(l.Collection, r))), StringComparer.Ordinal);
    }
}
