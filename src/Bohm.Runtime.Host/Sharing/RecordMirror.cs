using System.Text.Json.Nodes;
using Bohm.Runtime.Sharing;

namespace Bohm.Runtime.Host.Sharing;

/// <summary>
/// What this computer last heard of a shared application's records from its company server, kept beside the application
/// (<c>records-mirror.json</c>): a page opened while the server does not answer starts from it — never from the copy the
/// application had before it was shared — and goes on from the revision it was heard at once the server answers again.
/// </summary>
/// <remarks>
/// Only reads move its revision on: a write's answer says how far the server is, not that this computer has heard every change
/// before it, so the records a write made are taken in but the revision stays where the last read left it.
/// </remarks>
internal sealed class RecordMirror(string file) : IDisposable
{
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _saving = new(1, 1);
    private Dictionary<string, RecordState>? _records;
    private long _seq;

    /// <summary>The records as last heard (removed ones left out), and the revision they were heard at.</summary>
    public RecordPage Page()
    {
        lock (_lock)
        {
            Load();
            return new RecordPage(_seq, [.. _records!.Values.Where(r => r.Value is not null).OrderBy(r => r.Created).ThenBy(r => r.Id, StringComparer.Ordinal)]);
        }
    }

    /// <summary>Takes in what a read after <paramref name="since"/> answered.</summary>
    public Task TakeAsync(long since, RecordPage page, CancellationToken cancel)
    {
        lock (_lock)
        {
            Load();
            if (since == 0) _records!.Clear();
            Merge(page.Changes);
            _seq = since == 0 ? page.Seq : Math.Max(_seq, page.Seq);
        }

        return SaveAsync(cancel);
    }

    /// <summary>Takes in the records a write made.</summary>
    public Task TakeAsync(RecordWriteResult result, CancellationToken cancel)
    {
        if (result.Applied.Count == 0) return Task.CompletedTask;
        lock (_lock)
        {
            Load();
            Merge(result.Applied);
        }

        return SaveAsync(cancel);
    }

    public void Dispose() => _saving.Dispose();

    private void Merge(IEnumerable<RecordState> changes)
    {
        foreach (var state in changes)
        {
            var key = state.Collection + "\u0000" + state.Id;
            if (!_records!.TryGetValue(key, out var known) || known.Rev < state.Rev) _records[key] = state;
        }
    }

    private void Load()
    {
        if (_records is not null) return;
        _records = new Dictionary<string, RecordState>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(file) || JsonNode.Parse(File.ReadAllText(file)) is not JsonObject json) return;
            _seq = (long?)json["seq"] ?? 0;
            foreach (var node in (json["records"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var state = RecordsEndpoint.ParseState(node);
                _records[state.Collection + "\u0000" + state.Id] = state;
            }
        }
        catch (Exception exception) when (exception is IOException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            // An unreadable mirror is no mirror: the page starts empty until the server answers.
            _records.Clear();
            _seq = 0;
        }
    }

    private async Task SaveAsync(CancellationToken cancel)
    {
        await _saving.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            byte[] bytes;
            lock (_lock)
                bytes = System.Text.Encoding.UTF8.GetBytes(new JsonObject
                {
                    ["seq"] = _seq,
                    ["records"] = new JsonArray([.. _records!.Values.OrderBy(r => r.Rev).Select(r => (JsonNode)r.ToWire())]),
                }.ToJsonString());
            await LocalOrigin.Storage.DurableFile.WriteAtomicallyAsync(file, bytes, cancel).ConfigureAwait(false);
        }
        finally
        {
            _saving.Release();
        }
    }
}
