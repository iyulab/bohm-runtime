using Bohm.Runtime.Sharing;
using LocalOrigin.Storage;

namespace Bohm.Runtime.Host.Sharing;

/// <summary>
/// Taking in a version of an application that keeps its records one by one (it uses <c>window.bohmRecords</c>): the lists the
/// earlier version kept whole under storage keys come in as records, in order, with the ids they carried — what the preview
/// showed (<see cref="RecordLists.AsPage"/>). The keys stay as they were, so going back to the earlier version finds its data.
/// A ledger that was ever written to is left as it is — even one emptied by deleting every record: a record changed or deleted
/// there would otherwise come back from the earlier version's copy. One never written — an earlier change carried nothing, then
/// the earlier version was gone back to — takes the lists in.
/// </summary>
internal static class RecordMigration
{
    public static async Task IntoRecordsAsync(HttpContext context, string appId, byte[] html, KeyValueStore storage, CancellationToken cancel)
    {
        if (!Adoption.AdoptedAppServing.UsesRecords(html)) return;
        var app = await context.RequestServices.GetRequiredService<Adoption.OpenApps>().GetAsync(appId).ConfigureAwait(false);
        var ledger = await app.Records.LedgerAsync(cancel).ConfigureAwait(false);
        if (ledger.Seq > 0) return;
        foreach (var list in RecordLists.Find(storage.GetItems()))
            await ledger.ImportAsync(list.Collection, list.Records, RecordStores.Me, cancel).ConfigureAwait(false);
    }
}
