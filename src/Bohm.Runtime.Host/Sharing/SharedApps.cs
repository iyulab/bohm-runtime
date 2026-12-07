using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bohm.Runtime.Sharing;

namespace Bohm.Runtime.Host.Sharing;

/// <summary>
/// The applications people shared on this company server, under <c>sharing/apps/&lt;name&gt;/</c> of the data root: the code as it
/// was sent (<c>index.html</c>), who shared it and whom they invited (<c>app.json</c> — the owner's key and each invitation's key
/// kept as their SHA-256 only) and the records (<c>records/</c>, a <see cref="RecordLedger"/>). An application's name on this server is a random one,
/// so an address says nothing about what is behind it.
/// </summary>
internal sealed class SharedApps(string dataRoot, TimeProvider time) : IAsyncDisposable
{
    /// <summary>How long a ticket to load an application's page stays good.</summary>
    public static readonly TimeSpan TicketLifetime = TimeSpan.FromSeconds(60);

    /// <summary>How long after a page last asked for news its person still counts as looking.</summary>
    public static readonly TimeSpan ViewingWindow = TimeSpan.FromSeconds(40);

    private const string Alphabet = "abcdefghjkmnpqrstvwxyz23456789";

    private readonly string _folder = Path.Combine(dataRoot, "sharing", "apps");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, Lazy<Task<RecordLedger>>> _ledgers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string Slug, string Invite, DateTimeOffset Expires)> _tickets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _revocations = new(StringComparer.Ordinal);

    /// <summary>
    /// Keeps a new shared application — <paramref name="html"/>, with <paramref name="records"/> as its first records, written by
    /// the person who shares it — and answers it with its owner's key: said this once, kept here only as its hash. Whoever holds
    /// that key owns the application (manages who is invited, reads and writes as its owner), on whichever computer they hold it.
    /// </summary>
    public async Task<(SharedApp App, string OwnerKey)> CreateAsync(string title, byte[] html, string ownerName, int revision,
        IReadOnlyDictionary<string, IReadOnlyList<JsonObject>> records, CancellationToken cancel)
    {
        string slug;
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            do slug = NewName(10);
            while (Directory.Exists(Path.Combine(_folder, slug)));
            Directory.CreateDirectory(Path.Combine(_folder, slug));
        }
        finally
        {
            _gate.Release();
        }

        var ownerKey = NewName(32);
        var app = new SharedApp(slug, title, Hash(ownerKey), ownerName, time.GetUtcNow(), revision, []);
        await LocalOrigin.Storage.DurableFile.WriteAtomicallyAsync(HtmlPath(slug), html, cancel).ConfigureAwait(false);
        // Each record keeps who wrote it and when, as it was sent (an application shared again carries them); without them, the owner now.
        var ledger = await LedgerAsync(slug).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var states = new List<RecordState>();
        foreach (var (collection, rows) in records)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var order = states.Count + 1;
                var id = row["_id"] is JsonValue given && given.TryGetValue<string>(out var text) && text.Length is > 0 and <= RecordLedger.MaxNameLength && ids.Add(text)
                    ? text : "p" + order.ToString(System.Globalization.CultureInfo.InvariantCulture);
                ids.Add(id);
                var by = row["_changedBy"] is JsonValue who && who.TryGetValue<string>(out var name) && !string.IsNullOrWhiteSpace(name) && name.Length <= 100 ? name : ownerName;
                var at = row["_changedAt"] is JsonValue when && when.TryGetValue<string>(out var stamp)
                    && DateTimeOffset.TryParse(stamp, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed) && parsed <= now ? parsed : now;
                var value = new JsonObject();
                foreach (var (field, node) in row)
                    if (!field.StartsWith('_')) value[field] = node?.DeepClone();
                states.Add(new RecordState(collection, id, order, order, at, by, value));
            }
        }

        await ledger.TakeInAsync(states, cancel).ConfigureAwait(false);
        await SaveAsync(app, cancel).ConfigureAwait(false);
        return (app, ownerKey);
    }

    /// <summary>The application <paramref name="ownerKey"/> is the owner's key of.</summary>
    public async Task<SharedApp?> ByOwnerKeyAsync(string slug, string? ownerKey, CancellationToken cancel) =>
        !string.IsNullOrEmpty(ownerKey) && ownerKey.Length <= 100 && await GetAsync(slug, cancel).ConfigureAwait(false) is { } app
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(app.OwnerKeyHash), Encoding.ASCII.GetBytes(Hash(ownerKey)))
            ? app : null;

    public async Task<SharedApp?> GetAsync(string slug, CancellationToken cancel)
    {
        if (!IsName(slug) || !File.Exists(MetaPath(slug))) return null;
        try
        {
            await using var file = File.OpenRead(MetaPath(slug));
            return await JsonSerializer.DeserializeAsync(file, SharingJson.Default.SharedApp, cancel).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The applications shared here now — those sharing has not ended for — the latest first.</summary>
    public async Task<IReadOnlyList<SharedApp>> ListAsync(CancellationToken cancel)
    {
        if (!Directory.Exists(_folder)) return [];
        var apps = new List<SharedApp>();
        foreach (var folder in Directory.EnumerateDirectories(_folder))
            if (await GetAsync(Path.GetFileName(folder), cancel).ConfigureAwait(false) is { EndedAt: null } app) apps.Add(app);
        return [.. apps.OrderByDescending(a => a.SharedAt)];
    }

    public Task<byte[]> HtmlAsync(string slug, CancellationToken cancel) => File.ReadAllBytesAsync(HtmlPath(slug), cancel);

    /// <summary>The one open ledger of <paramref name="slug"/>'s records.</summary>
    public Task<RecordLedger> LedgerAsync(string slug)
    {
        var entry = _ledgers.GetOrAdd(slug, s => new Lazy<Task<RecordLedger>>(() => RecordLedger.OpenAsync(Path.Combine(_folder, s, "records"), time)));
        if (entry.Value.IsFaulted && _ledgers.TryRemove(KeyValuePair.Create(slug, entry)))
            entry = _ledgers.GetOrAdd(slug, s => new Lazy<Task<RecordLedger>>(() => RecordLedger.OpenAsync(Path.Combine(_folder, s, "records"), time)));
        return entry.Value;
    }

    /// <summary>Invites <paramref name="name"/>: the invitation, and its key — said this once, kept here only as its hash.</summary>
    public async Task<(SharedInvite Invite, string Key)> InviteAsync(string slug, string name, CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            var app = await GetAsync(slug, cancel).ConfigureAwait(false) ?? throw new KeyNotFoundException(slug);
            var key = NewName(32);
            var invite = new SharedInvite(NewName(8), name, Hash(key), time.GetUtcNow(), null);
            await SaveAsync(app with { Invites = [.. app.Invites, invite] }, cancel).ConfigureAwait(false);
            return (invite, key);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Takes <paramref name="html"/> as the application's code, revision <paramref name="revision"/> of it: pages open on an earlier
    /// one learn so when they next ask, and load it when the person chooses. False when sharing it has ended.
    /// </summary>
    public async Task<bool> ReviseAsync(string slug, byte[] html, int revision, string? note, CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (await GetAsync(slug, cancel).ConfigureAwait(false) is not { EndedAt: null } app) return false;
            await LocalOrigin.Storage.DurableFile.WriteAtomicallyAsync(HtmlPath(slug), html, cancel).ConfigureAwait(false);
            await SaveAsync(app with { Revision = Math.Max(app.Revision + 1, revision), RevisionNote = note }, cancel).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Ends sharing the application: no invitation opens it from now on — what a page had waiting stops there — and nothing more
    /// is written to its records, so its owner can take them as they finally are.
    /// </summary>
    public async Task<SharedApp?> EndAsync(string slug, CancellationToken cancel)
    {
        SharedApp ended;
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (await GetAsync(slug, cancel).ConfigureAwait(false) is not { } app) return null;
            ended = app.EndedAt is null ? app with { EndedAt = time.GetUtcNow() } : app;
            if (app.EndedAt is null) await SaveAsync(ended, cancel).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        foreach (var invite in ended.Invites)
        {
            _seen.TryRemove(slug + "/" + invite.Id, out _);
            await _revocations.GetOrAdd(slug + "/" + invite.Id, _ => new CancellationTokenSource()).CancelAsync().ConfigureAwait(false);
        }

        // A write already being applied finishes before the owner reads: an empty write waits its turn behind it.
        await (await LedgerAsync(slug).ConfigureAwait(false)).WriteAsync(new RecordWrite("end", []), ended.OwnerName, cancel).ConfigureAwait(false);
        return ended;
    }

    /// <summary>Takes back the invitation <paramref name="inviteId"/>: its key opens nothing from now on. False when there is no such invitation.</summary>
    public async Task<bool> RevokeAsync(string slug, string inviteId, CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (await GetAsync(slug, cancel).ConfigureAwait(false) is not { } app || app.Invites.FirstOrDefault(i => i.Id == inviteId) is not { } invite) return false;
            if (invite.RevokedAt is null)
                await SaveAsync(app with { Invites = [.. app.Invites.Select(i => i.Id == inviteId ? i with { RevokedAt = time.GetUtcNow() } : i)] }, cancel).ConfigureAwait(false);
            _seen.TryRemove(slug + "/" + inviteId, out _);
            await _revocations.GetOrAdd(slug + "/" + inviteId, _ => new CancellationTokenSource()).CancelAsync().ConfigureAwait(false);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Why <paramref name="key"/>, a key of an invitation to <paramref name="slug"/>, no longer opens it — <c>revoked</c> (taken back)
    /// or <c>ended</c> (sharing ended), with the application — or <see langword="null"/> for a key that never opened it.
    /// </summary>
    public async Task<(string Reason, SharedApp App)?> ClosedForAsync(string slug, string? key, CancellationToken cancel)
    {
        if (string.IsNullOrEmpty(key) || key.Length > 100 || await GetAsync(slug, cancel).ConfigureAwait(false) is not { } app) return null;
        var hash = Encoding.ASCII.GetBytes(Hash(key));
        if (app.Invites.FirstOrDefault(i => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(i.KeyHash), hash)) is not { } invite) return null;
        if (invite.RevokedAt is not null) return ("revoked", app);
        return app.EndedAt is not null ? ("ended", app) : null;
    }

    /// <summary>The application and invitation <paramref name="key"/> opens, when it opens <paramref name="slug"/> and was not taken back.</summary>
    public async Task<(SharedApp App, SharedInvite Invite)?> ByKeyAsync(string slug, string? key, CancellationToken cancel)
    {
        if (string.IsNullOrEmpty(key) || key.Length > 100 || await GetAsync(slug, cancel).ConfigureAwait(false) is not { EndedAt: null } app) return null;
        var hash = Hash(key);
        return app.Invites.FirstOrDefault(i => i.RevokedAt is null && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(i.KeyHash), Encoding.ASCII.GetBytes(hash))) is { } invite
            ? (app, invite) : null;
    }

    /// <summary>A one-time ticket to load <paramref name="slug"/>'s page as <paramref name="invite"/>.</summary>
    public string Ticket(string slug, string invite)
    {
        var now = time.GetUtcNow();
        foreach (var (old, held) in _tickets)
            if (held.Expires < now) _tickets.TryRemove(old, out _);
        var ticket = NewName(24);
        _tickets[ticket] = (slug, invite, now + TicketLifetime);
        return ticket;
    }

    /// <summary>Uses <paramref name="ticket"/>: true once, for the application it was given for, within its lifetime.</summary>
    public bool UseTicket(string slug, string? ticket, out string invite)
    {
        invite = "";
        if (ticket is null || !_tickets.TryRemove(ticket, out var held) || held.Slug != slug || held.Expires < time.GetUtcNow()) return false;
        invite = held.Invite;
        return true;
    }

    /// <summary>Cancelled the moment <paramref name="invite"/> is taken back: what a request made with it is still doing stops there.</summary>
    public CancellationToken Revocation(string slug, string invite) => _revocations.GetOrAdd(slug + "/" + invite, _ => new CancellationTokenSource()).Token;

    /// <summary>Notes that <paramref name="invite"/>'s page just asked for news.</summary>
    public void Seen(string slug, string invite) => _seen[slug + "/" + invite] = time.GetUtcNow();

    /// <summary>Whether <paramref name="invite"/>'s page asked for news within <see cref="ViewingWindow"/>.</summary>
    public bool Viewing(string slug, string invite) =>
        _seen.TryGetValue(slug + "/" + invite, out var at) && time.GetUtcNow() - at <= ViewingWindow;

    public async ValueTask DisposeAsync()
    {
        foreach (var entry in _ledgers.Values.Where(l => l.IsValueCreated))
        {
            await ((Task)entry.Value).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (entry.Value.IsCompletedSuccessfully) await entry.Value.Result.DisposeAsync().ConfigureAwait(false);
        }
        foreach (var revocation in _revocations.Values) revocation.Dispose();
        _gate.Dispose();
    }

    internal static bool IsName(string? text) => text is { Length: >= 6 and <= 40 } && text.All(c => Alphabet.Contains(c, StringComparison.Ordinal));

    private string MetaPath(string slug) => Path.Combine(_folder, slug, "app.json");

    private string HtmlPath(string slug) => Path.Combine(_folder, slug, "index.html");

    private Task SaveAsync(SharedApp app, CancellationToken cancel) =>
        LocalOrigin.Storage.DurableFile.WriteAtomicallyAsync(MetaPath(app.Slug), JsonSerializer.SerializeToUtf8Bytes(app, SharingJson.Default.SharedApp), cancel);

    private static string NewName(int length)
    {
        var bytes = RandomNumberGenerator.GetBytes(length);
        return string.Create(length, bytes, (span, b) => { for (var i = 0; i < span.Length; i++) span[i] = Alphabet[b[i] % Alphabet.Length]; });
    }

    private static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}

/// <summary>An application shared on the server: <paramref name="Slug"/> is its name in addresses, <paramref name="Title"/> what people call it.</summary>
/// <param name="Revision">The revision of the application's code on the server: a new one comes each time its owner changes it.</param>
/// <param name="EndedAt">When the owner ended sharing it: from then on no invitation opens it, and its records stay as they were.</param>
/// <param name="RevisionNote">What the owner asked for when making the latest revision, when they said.</param>
internal sealed record SharedApp(string Slug, string Title, string OwnerKeyHash, string OwnerName, DateTimeOffset SharedAt, int Revision, IReadOnlyList<SharedInvite> Invites,
    DateTimeOffset? EndedAt = null, string? RevisionNote = null);

/// <summary>One invited person: the key they open the application with is kept as <paramref name="KeyHash"/> only.</summary>
internal sealed record SharedInvite(string Id, string Name, string KeyHash, DateTimeOffset InvitedAt, DateTimeOffset? RevokedAt);
