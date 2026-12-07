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
    public RecordMirror Mirror { get; } = new(Path.Combine(Path.GetDirectoryName(sharingFile)!, MirrorFileName));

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

    private string CarriedFile => Path.Combine(Path.GetDirectoryName(sharingFile)!, CarriedFileName);

    /// <summary>The name, beside the application's records, of the fingerprints of the list items already carried into them.</summary>
    public const string CarriedFileName = "records-carried.json";

    /// <summary>
    /// The fingerprints (<see cref="RecordLists.Fingerprint"/>) of the items of the lists an earlier version kept whole that are
    /// already carried into records, or <see langword="null"/> when none were ever noted.
    /// </summary>
    public async Task<HashSet<string>?> CarriedAsync(CancellationToken cancel = default)
    {
        if (!File.Exists(CarriedFile)) return null;
        try
        {
            await using var file = File.OpenRead(CarriedFile);
            return new HashSet<string>(await JsonSerializer.DeserializeAsync(file, SharingJson.Default.ListString, cancel).ConfigureAwait(false) ?? [], StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public Task SaveCarriedAsync(IReadOnlySet<string> carried, CancellationToken cancel = default) =>
        LocalOrigin.Storage.DurableFile.WriteAtomicallyAsync(CarriedFile,
            JsonSerializer.SerializeToUtf8Bytes(carried.Order(StringComparer.Ordinal).ToList(), SharingJson.Default.ListString), cancel);

    /// <summary>The mirror of the application's IndexedDB databases in its folder, or <see langword="null"/> when there is none that can be read.</summary>
    public async Task<System.Text.Json.Nodes.JsonNode?> BrowserStoresAsync(CancellationToken cancel = default)
    {
        var file = Path.Combine(Path.GetDirectoryName(sharingFile)!, Adoption.BrowserStores.SnapshotFileName);
        if (!File.Exists(file)) return null;
        try
        {
            await using var mirror = File.OpenRead(file);
            return await System.Text.Json.Nodes.JsonNode.ParseAsync(mirror, cancellationToken: cancel).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private string UnreadFile => Path.Combine(Path.GetDirectoryName(sharingFile)!, "records-unread.json");

    /// <summary>What the earlier version kept that could not be read as records, as it was when the version that keeps records was last taken in.</summary>
    public async Task<UnreadStorage?> UnreadAsync(CancellationToken cancel = default)
    {
        if (!File.Exists(UnreadFile)) return null;
        try
        {
            await using var file = File.OpenRead(UnreadFile);
            return await JsonSerializer.DeserializeAsync(file, SharingJson.Default.UnreadStorage, cancel).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public Task SaveUnreadAsync(UnreadStorage unread, CancellationToken cancel = default) =>
        LocalOrigin.Storage.DurableFile.WriteAtomicallyAsync(UnreadFile, JsonSerializer.SerializeToUtf8Bytes(unread, SharingJson.Default.UnreadStorage), cancel);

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

    /// <summary>The name, beside the application's records, of the ledger it had before sharing ended — kept, never read again.</summary>
    public const string BeforeEndPrefix = "records-before-end-";

    /// <summary>
    /// Ends sharing on this computer once the records are as they finally were on the server: they become the application's own
    /// ledger (the one it had before is moved aside, not removed), and the note of the share is kept as ended — it holds the key
    /// to the copy left on the server.
    /// </summary>
    public async Task EndShareAsync(IReadOnlyList<RecordState> records, CancellationToken cancel = default)
    {
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (_ledger is { } open) await open.DisposeAsync().ConfigureAwait(false);
            _ledger = null;
            if (Directory.Exists(folder))
                Directory.Move(folder, Path.Combine(Path.GetDirectoryName(folder)!, BeforeEndPrefix + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff", System.Globalization.CultureInfo.InvariantCulture)));
            var ledger = await RecordLedger.OpenAsync(folder, cancel: cancel).ConfigureAwait(false);
            await ledger.TakeInAsync(records, cancel).ConfigureAwait(false);
            _ledger = ledger;
            File.Move(sharingFile, Path.Combine(Path.GetDirectoryName(sharingFile)!, EndedSharingFileName), overwrite: true);
            File.Delete(Path.Combine(Path.GetDirectoryName(sharingFile)!, MirrorFileName));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The note of a share that ended.</summary>
    public const string EndedSharingFileName = "sharing-ended.json";

    /// <summary>What was last heard of the records on the server.</summary>
    public const string MirrorFileName = "records-mirror.json";

    public async ValueTask DisposeAsync()
    {
        if (_ledger is { } ledger) await ledger.DisposeAsync().ConfigureAwait(false);
        _ledger = null;
        Mirror.Dispose();
        _gate.Dispose();
    }
}

/// <summary>What an earlier version kept in a shape not read as records: only the version that keeps records can carry it, and it does so once.</summary>
/// <param name="Marks">Each place (a storage key, a database) with a hash of what it held.</param>
/// <param name="Behind">It changed after it was carried — the earlier version was gone back to and used — so what was added there may not be among the records.</param>
internal sealed record UnreadStorage(Dictionary<string, string> Marks, bool Behind = false);

/// <summary>
/// An application shared on a company server: its name there, the people invited with the links made for them, and the owner's
/// key with the name the owner's own changes carry. The key is what makes this computer the owner there — it travels with a
/// backup as the links do, so the application is the owner's again on the computer it is restored on.
/// </summary>
/// <param name="Revision">The revision of the application's code the server last took.</param>
/// <param name="RevisionUnsent">A newer revision is not on the server yet: it is sent again when sharing is next looked at.</param>
/// <param name="Ending">Ending it was asked and is not done yet: asked again, it goes on.</param>
internal sealed record AppShare(string Address, string Slug, string Title, DateTimeOffset SharedAt, IReadOnlyList<AppSharePerson> People,
    string OwnerKey, string OwnerName, int Revision = 0, bool RevisionUnsent = false, bool Ending = false);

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
