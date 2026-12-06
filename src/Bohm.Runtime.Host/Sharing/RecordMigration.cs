using Bohm.Runtime.Sharing;
using LocalOrigin.Storage;

namespace Bohm.Runtime.Host.Sharing;

/// <summary>
/// Taking in the first version of an application that keeps its records one by one (it uses <c>window.bohmRecords</c>) while
/// it has none yet: the lists the earlier version kept whole under storage keys come in as records, in order, with the ids
/// they carried — what the preview showed (<see cref="RecordLists.AsPage"/>). The keys stay as they were, so going back to
/// the earlier version finds its data.
/// </summary>
internal static class RecordMigration
{
    public static async Task IntoRecordsAsync(HttpContext context, string appId, byte[] html, KeyValueStore storage, CancellationToken cancel)
    {
        if (!Adoption.AdoptedAppServing.UsesRecords(html)) return;
        var app = await context.RequestServices.GetRequiredService<Adoption.OpenApps>().GetAsync(appId).ConfigureAwait(false);
        if (app.Records.HasLedger) return;
        var ledger = await app.Records.LedgerAsync(cancel).ConfigureAwait(false);
        foreach (var list in RecordLists.Find(storage.GetItems()))
            await ledger.ImportAsync(list.Collection, list.Records, RecordStores.Me, cancel).ConfigureAwait(false);
    }
}
