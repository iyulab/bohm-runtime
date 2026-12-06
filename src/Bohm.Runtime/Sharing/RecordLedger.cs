using System.Text.Json;
using System.Text.Json.Nodes;
using LocalOrigin.Storage;

namespace Bohm.Runtime.Sharing;

/// <summary>
/// One application's records, kept one by one so that several people can write them at once without one write replacing
/// another's — the store behind <c>window.__bohm.records</c>. A record belongs to a named collection and has an id; the
/// ledger, not the writer, gives every write its place in order (<see cref="RecordState.Rev"/>), its time and its author.
/// </summary>
/// <remarks>
/// <para>
/// A write names the revision of the record it was made from (<see cref="RecordOp.Base"/>, 0 for a record not seen yet).
/// When the record has moved on since — someone else wrote it — the write is not applied: it is answered as a conflict with
/// the record as it now stands, so nothing is replaced without the writer knowing. A write that sets a record to the value it
/// already holds is no conflict.
/// </para>
/// <para>
/// Removing a record leaves a mark (a record with no value), so readers that saw it learn it is gone. A writer numbers its
/// operations; an operation the ledger has already handled is not applied again, even after a restart, so a writer may send
/// the same operations as often as it is unsure they arrived.
/// </para>
/// <para>
/// The records live in a <see cref="KeyValueStore"/> of their own — one key per record — so a write is acknowledged only
/// once it is on the storage device, and a record's revision is the store's sequence number of the write that made it.
/// This ledger is the store's only writer.
/// </para>
/// </remarks>
public sealed class RecordLedger : IAsyncDisposable
{
    /// <summary>The longest name a collection, a record id or a writer may have.</summary>
    public const int MaxNameLength = 128;

    private const string RecordPrefix = "r/";
    private const string WriterPrefix = "w/";

    private readonly KeyValueStore _store;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, RecordState> _records = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _handled = new(StringComparer.Ordinal);
    private TaskCompletionSource _changed = NewSignal();

    private RecordLedger(KeyValueStore store, TimeProvider time)
    {
        _store = store;
        _time = time;
        foreach (var (key, value) in store.GetItems())
        {
            if (key.StartsWith(RecordPrefix, StringComparison.Ordinal) && RecordState.Parse(value) is { } state) _records[key] = state;
            else if (key.StartsWith(WriterPrefix, StringComparison.Ordinal) && long.TryParse(value, out var handled)) _handled[key[WriterPrefix.Length..]] = handled;
        }
    }

    /// <summary>The revision of the latest write; 0 for a ledger never written.</summary>
    public long Seq => _store.Sequence;

    /// <summary>Opens the ledger in <paramref name="folder"/>, creating it when absent.</summary>
    public static async Task<RecordLedger> OpenAsync(string folder, TimeProvider? time = null, CancellationToken cancel = default) =>
        new(await KeyValueStore.OpenAsync(folder, new KeyValueStoreOptions { Format = "bohm.records/0" }, cancel).ConfigureAwait(false), time ?? TimeProvider.System);

    /// <summary>The records that exist, in the order they were first written.</summary>
    public IReadOnlyList<RecordState> List(string? collection = null)
    {
        lock (_records)
            return _records.Values.Where(r => r.Value is not null && (collection is null || r.Collection == collection))
                .OrderBy(r => r.Created).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// What changed after revision <paramref name="since"/> — every record written since, removed ones as marks — or, with
    /// <paramref name="since"/> 0, the records that exist. Waits up to <paramref name="wait"/> for a change when there is none yet.
    /// </summary>
    public async Task<RecordPage> ReadAsync(long since, TimeSpan wait, CancellationToken cancel = default)
    {
        if (since < 0) since = 0;
        if (wait > TimeSpan.Zero && Seq <= since)
        {
            Task signal;
            lock (_records) signal = Seq > since ? Task.CompletedTask : _changed.Task;
            await Task.WhenAny(signal, Task.Delay(wait, _time, cancel)).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
        }

        lock (_records)
        {
            var changes = since == 0
                ? List()
                : _records.Values.Where(r => r.Rev > since).OrderBy(r => r.Rev).ToList();
            return new RecordPage(Seq, changes);
        }
    }

    /// <summary>
    /// Applies <paramref name="write"/>'s operations that do not conflict, as written by <paramref name="author"/>, and
    /// answers once they are on the storage device.
    /// </summary>
    /// <exception cref="ArgumentException">An operation names no collection or id, or names too long, or numbers out of order.</exception>
    public async Task<RecordWriteResult> WriteAsync(RecordWrite write, string author, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        Validate(write);
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            var handledBefore = _handled.GetValueOrDefault(write.Writer);
            var at = _time.GetUtcNow();
            var operations = new List<KeyValueOperation>();
            var applied = new List<RecordState>();
            var conflicts = new List<RecordConflict>();
            // What this write changes, by key — later operations of the same write see earlier ones.
            var pending = new Dictionary<string, RecordState>(StringComparer.Ordinal);
            var handled = handledBefore;
            foreach (var op in write.Ops)
            {
                if (op.N <= handledBefore) continue;   // sent again: already handled
                handled = Math.Max(handled, op.N);
                var key = KeyOf(op.Collection, op.Id);
                RecordState? current;
                lock (_records) current = pending.GetValueOrDefault(key) ?? _records.GetValueOrDefault(key);
                var currentRev = current?.Rev ?? 0;
                var value = Clean(op.Value);
                if (op.Base != currentRev && !SameValue(current?.Value, value))
                {
                    conflicts.Add(new RecordConflict(op.N, op.Collection, op.Id, current, value));
                    continue;
                }

                if (SameValue(current?.Value, value) && (current is not null || value is null)) continue;
                var rev = Seq + operations.Count + 1;
                var state = new RecordState(op.Collection, op.Id, rev, current?.Created ?? rev, at, author, value);
                operations.Add(KeyValueOperation.Set(key, state.ToJson()));
                pending[key] = state;
                applied.Add(state);
            }

            if (handled != handledBefore) operations.Add(KeyValueOperation.Set(WriterPrefix + write.Writer, handled.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            if (operations.Count > 0)
            {
                await _store.ApplyAsync(operations, cancel).ConfigureAwait(false);
                lock (_records)
                {
                    foreach (var (key, state) in pending) _records[key] = state;
                    if (applied.Count > 0)
                    {
                        var signal = _changed;
                        _changed = NewSignal();
                        signal.TrySetResult();
                    }
                }
            }

            _handled[write.Writer] = handled;
            return new RecordWriteResult(Seq, handled, applied, conflicts);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Takes in <paramref name="records"/> as new records of <paramref name="collection"/>, written by <paramref name="author"/>
    /// — the records an application kept some other way, becoming its first records here. A record's own <c>_id</c> is kept
    /// when it has one not taken yet; the others get a new one.
    /// </summary>
    public async Task<IReadOnlyList<RecordState>> ImportAsync(string collection, IEnumerable<JsonObject> records, string author, CancellationToken cancel = default)
    {
        var ops = new List<RecordOp>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            var id = record["_id"] is JsonValue given && given.TryGetValue<string>(out var text) && text.Length is > 0 and <= MaxNameLength && ids.Add(text)
                ? text : NewId(ids);
            ops.Add(new RecordOp(ops.Count + 1, collection, id, 0, record));
        }

        var result = await WriteAsync(new RecordWrite("import-" + NewId(ids), ops), author, cancel).ConfigureAwait(false);
        return result.Applied;
    }

    /// <summary>
    /// Takes in <paramref name="records"/> as they stand elsewhere — each keeps its collection, id, author and time; the ledger
    /// gives them its own revisions, in the order they were first written — into a ledger never written.
    /// </summary>
    /// <exception cref="InvalidOperationException">The ledger has been written.</exception>
    public async Task TakeInAsync(IEnumerable<RecordState> records, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (Seq != 0) throw new InvalidOperationException("Records are taken in only by a ledger never written.");
            var operations = new List<KeyValueOperation>();
            var taken = new Dictionary<string, RecordState>(StringComparer.Ordinal);
            foreach (var record in records.Where(r => r.Value is not null).OrderBy(r => r.Created).ThenBy(r => r.Rev))
            {
                var key = KeyOf(record.Collection, record.Id);
                if (taken.ContainsKey(key)) continue;
                var rev = (long)operations.Count + 1;
                var state = new RecordState(record.Collection, record.Id, rev, rev, record.At, record.By, Clean(record.Value));
                operations.Add(KeyValueOperation.Set(key, state.ToJson()));
                taken[key] = state;
            }

            if (operations.Count == 0) return;
            await _store.ApplyAsync(operations, cancel).ConfigureAwait(false);
            lock (_records)
            {
                foreach (var (key, state) in taken) _records[key] = state;
                var signal = _changed;
                _changed = NewSignal();
                signal.TrySetResult();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A new record id: <c>r</c> and sixteen hexadecimal digits.</summary>
    public static string NewId(ISet<string>? taken = null)
    {
        while (true)
        {
            var id = "r" + Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8));
            if (taken is null || taken.Add(id)) return id;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static string KeyOf(string collection, string id) => RecordPrefix + Uri.EscapeDataString(collection) + "/" + Uri.EscapeDataString(id);

    private static void Validate(RecordWrite write)
    {
        if (string.IsNullOrEmpty(write.Writer) || write.Writer.Length > MaxNameLength) throw new ArgumentException("A write names its writer.", nameof(write));
        long previous = 0;
        foreach (var op in write.Ops)
        {
            if (string.IsNullOrEmpty(op.Collection) || op.Collection.Length > MaxNameLength) throw new ArgumentException("An operation names a collection.", nameof(write));
            if (string.IsNullOrEmpty(op.Id) || op.Id.Length > MaxNameLength) throw new ArgumentException("An operation names a record.", nameof(write));
            if (op.N <= previous) throw new ArgumentException("Operations are numbered in order.", nameof(write));
            if (op.Base < 0) throw new ArgumentException("A revision is not negative.", nameof(write));
            previous = op.N;
        }
    }

    // The application's own fields only: what the ledger keeps about a record (its id, author, time, revision) is the
    // ledger's to say, whatever the page sent back.
    private static JsonObject? Clean(JsonObject? value)
    {
        if (value is null) return null;
        var clean = new JsonObject();
        foreach (var (name, node) in value)
            if (!name.StartsWith('_')) clean[name] = node?.DeepClone();
        return clean;
    }

    private static bool SameValue(JsonObject? a, JsonObject? b) => a is null ? b is null : b is not null && JsonNode.DeepEquals(a, b);
}

/// <summary>A record as the ledger holds it: <see cref="Value"/> is <see langword="null"/> for a removed one.</summary>
/// <param name="Created">The revision of the write that first made it — the records' order.</param>
public sealed record RecordState(string Collection, string Id, long Rev, long Created, DateTimeOffset At, string By, JsonObject? Value)
{
    internal string ToJson() => new JsonObject
    {
        ["c"] = Collection, ["id"] = Id, ["rev"] = Rev, ["created"] = Created, ["at"] = At.ToString("O"), ["by"] = By, ["v"] = Value?.DeepClone(),
    }.ToJsonString();

    internal static RecordState? Parse(string json)
    {
        try
        {
            var node = JsonNode.Parse(json)!.AsObject();
            return new RecordState((string)node["c"]!, (string)node["id"]!, (long)node["rev"]!, (long)node["created"]!,
                DateTimeOffset.Parse((string)node["at"]!, System.Globalization.CultureInfo.InvariantCulture), (string)node["by"]!, node["v"] as JsonObject is { } v ? (JsonObject)v.DeepClone() : null);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException or NullReferenceException)
        {
            return null;
        }
    }

    /// <summary>The record as a page reads it: its own fields, with <c>_id</c>, <c>_rev</c>, <c>_changedAt</c>, <c>_changedBy</c>.</summary>
    public JsonObject ToWire() => new()
    {
        ["c"] = Collection, ["id"] = Id, ["rev"] = Rev, ["created"] = Created, ["at"] = At.ToString("O"), ["by"] = By, ["v"] = Value?.DeepClone(),
    };
}

/// <summary>One operation of a write: set record <paramref name="Id"/> of <paramref name="Collection"/> to <paramref name="Value"/>, or remove it (<see langword="null"/>).</summary>
/// <param name="N">The writer's number for this operation — increasing within the writer.</param>
/// <param name="Base">The revision of the record this was made from; 0 for a record the writer has not seen.</param>
public sealed record RecordOp(long N, string Collection, string Id, long Base, JsonObject? Value);

/// <summary>A writer's operations, in its numbering order. <paramref name="Writer"/> names one page (a tab) or one import.</summary>
public sealed record RecordWrite(string Writer, IReadOnlyList<RecordOp> Ops);

/// <summary>What a write did.</summary>
/// <param name="Ack">The writer's highest operation number handled — applied, already there, or answered as a conflict.</param>
public sealed record RecordWriteResult(long Seq, long Ack, IReadOnlyList<RecordState> Applied, IReadOnlyList<RecordConflict> Conflicts);

/// <summary>An operation not applied because the record moved on: <paramref name="Current"/> is how it stands now (<see langword="null"/> never written).</summary>
public sealed record RecordConflict(long N, string Collection, string Id, RecordState? Current, JsonObject? Yours);

/// <summary>Records changed after a revision, up to <paramref name="Seq"/>.</summary>
public sealed record RecordPage(long Seq, IReadOnlyList<RecordState> Changes);

/// <summary>
/// Where a page's records are read and written — the ledger on this computer, or a company server's for an application shared
/// there. Both answer the same way; who wrote a record is the store's to say (this computer's person, or the invited person a
/// server knows by the key used).
/// </summary>
public interface IRecordStore
{
    /// <summary>What changed after <paramref name="since"/> (0: the records that exist), waiting up to <paramref name="wait"/> for a change.</summary>
    Task<RecordPage> ReadAsync(long since, TimeSpan wait, CancellationToken cancel = default);

    /// <summary>Applies the operations that do not conflict, answering once they are kept.</summary>
    Task<RecordWriteResult> WriteAsync(RecordWrite write, CancellationToken cancel = default);
}

/// <summary>A ledger written by one known author.</summary>
public sealed class AuthoredLedger(RecordLedger ledger, string author) : IRecordStore
{
    public Task<RecordPage> ReadAsync(long since, TimeSpan wait, CancellationToken cancel = default) => ledger.ReadAsync(since, wait, cancel);

    public Task<RecordWriteResult> WriteAsync(RecordWrite write, CancellationToken cancel = default) => ledger.WriteAsync(write, author, cancel);
}
