using System.Text.Json;
using Bohm.Runtime.Sharing;

namespace Bohm.Runtime.Host.Sharing;

/// <summary>
/// One open application's records on this computer: its own ledger (opened the first time it is used, so an application
/// that keeps no records gets no folder), and the note of the company server it is shared on, when it is.
/// </summary>
internal sealed class AppRecords(string folder, string sharingFile) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private RecordLedger? _ledger;

    /// <summary>What this computer last heard of the records on the company server, when the application is shared.</summary>
    public RecordMirror Mirror { get; } = new(Path.Combine(Path.GetDirectoryName(sharingFile)!, "records-mirror.json"));

    /// <summary>Whether the application has records on this computer.</summary>
    public bool HasLedger => _ledger is not null || Directory.Exists(folder);

    /// <summary>The application's ledger on this computer, opened on first use.</summary>
    public async Task<RecordLedger> LedgerAsync(CancellationToken cancel = default)
    {
        if (_ledger is { } open) return open;
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            return _ledger ??= await RecordLedger.OpenAsync(folder, cancel: cancel).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Where the application is shared, or <see langword="null"/> for one kept on this computer only.</summary>
    public async Task<AppShare?> ShareAsync(CancellationToken cancel = default)
    {
        if (!File.Exists(sharingFile)) return null;
        try
        {
            await using var file = File.OpenRead(sharingFile);
            return await JsonSerializer.DeserializeAsync(file, SharingJson.Default.AppShare, cancel).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public Task SaveShareAsync(AppShare share, CancellationToken cancel = default) =>
        LocalOrigin.Storage.DurableFile.WriteAtomicallyAsync(sharingFile, JsonSerializer.SerializeToUtf8Bytes(share, SharingJson.Default.AppShare), cancel);

    public async ValueTask DisposeAsync()
    {
        if (_ledger is { } ledger) await ledger.DisposeAsync().ConfigureAwait(false);
        _ledger = null;
        Mirror.Dispose();
        _gate.Dispose();
    }
}

/// <summary>
/// An application shared on a company server: its name there, the people invited with the links made for them, and the owner's
/// key with the name the owner's own changes carry. The key is what makes this computer the owner there — it travels with a
/// backup as the links do, so the application is the owner's again on the computer it is restored on.
/// </summary>
internal sealed record AppShare(string Address, string Slug, string Title, DateTimeOffset SharedAt, IReadOnlyList<AppSharePerson> People,
    string OwnerKey, string OwnerName);

/// <summary>An invited person and the link that opens the application for them (it carries their key).</summary>
internal sealed record AppSharePerson(string Id, string Name, string Link, DateTimeOffset InvitedAt);

/// <summary>
/// Where an application's page reads and writes its records, and whose name its own changes carry: a shared application's are
/// on its company server, always — when the server is out of reach the page is told so; it is never handed the copy this computer
/// had before the application was shared.
/// </summary>
internal sealed class RecordStores(IHttpClientFactory clients)
{
    /// <summary>The author of records written on this computer by an application not shared.</summary>
    public const string Me = "나";

    public async Task<(IRecordStore Store, string Me)> ForAsync(Adoption.OpenApp app, CancellationToken cancel = default)
    {
        if (await app.Records.ShareAsync(cancel).ConfigureAwait(false) is { } share)
            return (new RemoteRecordStore(clients, share.Address, share.OwnerKey, share.Slug, app.Records.Mirror), share.OwnerName);
        return (new AuthoredLedger(await app.Records.LedgerAsync(cancel).ConfigureAwait(false), Me), Me);
    }
}
