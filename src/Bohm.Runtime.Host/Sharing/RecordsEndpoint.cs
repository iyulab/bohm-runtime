using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bohm.Runtime.Sharing;

namespace Bohm.Runtime.Host.Sharing;

/// <summary>
/// The records channel on the wire — the same at an application's own origin on this computer (<see cref="Path"/>) and at a
/// company server (<c>/__share/v1/apps/{name}/records</c>):
/// <list type="table">
/// <item><term><c>GET ?since=&lt;rev&gt;&amp;wait=&lt;seconds&gt;</c></term><description><c>{ seq, changes: [record] }</c> — what changed
/// after <c>since</c> (0: the records that exist), waiting up to <c>wait</c> seconds (at most <see cref="MaxWait"/>) for a change.
/// A record is <c>{ c, id, rev, created, at, by, v }</c>; <c>v</c> is <see langword="null"/> for a removed one.</description></item>
/// <item><term><c>POST { tab, ops: [{ n, c, id, base, v }] }</c></term><description>Writes: <c>{ seq, ack, applied: [record],
/// conflicts: [{ n, c, id, current, yours }] }</c> — answered once kept; 400 for a body that is not a write.</description></item>
/// </list>
/// </summary>
internal static class RecordsEndpoint
{
    public const string Path = "/__bohm/records";

    /// <summary>The longest a reader is kept waiting for news.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(25);

    private static readonly JsonSerializerOptions Wire = new() { Encoder = JavaScriptEncoder.Default };

    internal static readonly Lazy<string> ScriptTemplate = new(() =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Bohm.Runtime.Host.Sharing.records.js")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    public static async Task HandleAsync(HttpContext context, IRecordStore store)
    {
        var request = context.Request;
        var response = context.Response;
        var cancel = context.RequestAborted;
        response.Headers.CacheControl = "no-store";
        if (HttpMethods.IsGet(request.Method))
        {
            var since = long.TryParse(request.Query["since"], out var s) ? Math.Max(0, s) : 0;
            var wait = double.TryParse(request.Query["wait"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var w)
                ? TimeSpan.FromSeconds(Math.Clamp(w, 0, MaxWait.TotalSeconds)) : TimeSpan.Zero;
            RecordPage page;
            try
            {
                page = await store.ReadAsync(since, wait, cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                // The company server the records are kept on does not answer: the page keeps what it has and tries again.
                response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            await WriteAsync(response, PageJson(page), cancel).ConfigureAwait(false);
            return;
        }

        if (!HttpMethods.IsPost(request.Method))
        {
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        if (await ReadWriteAsync(request, cancel).ConfigureAwait(false) is not { } write)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        RecordWriteResult result;
        try
        {
            result = await store.WriteAsync(write, cancel).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancel.IsCancellationRequested)
        {
            response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        await WriteAsync(response, ResultJson(result), cancel).ConfigureAwait(false);
    }

    /// <summary>The script that gives the page <c>window.bohmRecords</c>, seeded with <paramref name="page"/>.</summary>
    public static string Script(string endpoint, IReadOnlyDictionary<string, string> headers, string credentials, string tab, string me, RecordPage page, string? keyFromHash = null)
    {
        var boot = new JsonObject
        {
            ["endpoint"] = endpoint,
            ["headers"] = new JsonObject(headers.Select(h => KeyValuePair.Create(h.Key, (JsonNode?)JsonValue.Create(h.Value)))),
            ["credentials"] = credentials,
            ["tab"] = tab,
            ["me"] = me,
            ["keyFromHash"] = keyFromHash,
            ["seq"] = page.Seq,
            ["records"] = new JsonArray(page.Changes.Select(r => (JsonNode)r.ToWire()).ToArray()),
        };
        // The default encoder escapes every non-ASCII character and the HTML-sensitive ones, so no value closes the script element.
        return ScriptTemplate.Value.Replace("__BOHM_RECORDS_BOOT__", boot.ToJsonString(Wire), StringComparison.Ordinal);
    }

    internal static async Task<RecordWrite?> ReadWriteAsync(HttpRequest request, CancellationToken cancel)
    {
        try
        {
            var body = await JsonNode.ParseAsync(request.Body, cancellationToken: cancel).ConfigureAwait(false) as JsonObject;
            if (body?["tab"] is not JsonValue tabValue || !tabValue.TryGetValue<string>(out var tab) || body["ops"] is not JsonArray ops) return null;
            var parsed = new List<RecordOp>();
            foreach (var node in ops)
            {
                if (node is not JsonObject op) return null;
                var value = op["v"] switch
                {
                    null => null,
                    JsonObject o => (JsonObject)o.DeepClone(),
                    _ => throw new JsonException("A record is an object."),
                };
                parsed.Add(new RecordOp((long)op["n"]!, (string)op["c"]!, (string)op["id"]!, (long?)op["base"] ?? 0, value));
            }

            return new RecordWrite(tab, parsed);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException or NullReferenceException)
        {
            return null;
        }
    }

    internal static JsonObject PageJson(RecordPage page) => new()
    {
        ["seq"] = page.Seq,
        ["changes"] = new JsonArray(page.Changes.Select(r => (JsonNode)r.ToWire()).ToArray()),
    };

    internal static JsonObject ResultJson(RecordWriteResult result) => new()
    {
        ["seq"] = result.Seq,
        ["ack"] = result.Ack,
        ["applied"] = new JsonArray(result.Applied.Select(r => (JsonNode)r.ToWire()).ToArray()),
        ["conflicts"] = new JsonArray(result.Conflicts.Select(c => (JsonNode)new JsonObject
        {
            ["n"] = c.N, ["c"] = c.Collection, ["id"] = c.Id, ["current"] = c.Current?.ToWire(), ["yours"] = c.Yours?.DeepClone(),
        }).ToArray()),
    };

    internal static RecordPage ParsePage(JsonObject json) => new(
        (long)json["seq"]!, ((JsonArray)json["changes"]!).Select(n => ParseState((JsonObject)n!)).ToList());

    internal static RecordWriteResult ParseResult(JsonObject json) => new(
        (long)json["seq"]!, (long)json["ack"]!,
        ((JsonArray)json["applied"]!).Select(n => ParseState((JsonObject)n!)).ToList(),
        ((JsonArray)json["conflicts"]!).Select(n => (JsonObject)n!).Select(c => new RecordConflict(
            (long)c["n"]!, (string)c["c"]!, (string)c["id"]!, c["current"] is JsonObject current ? ParseState(current) : null,
            c["yours"] is JsonObject yours ? (JsonObject)yours.DeepClone() : null)).ToList());

    internal static RecordState ParseState(JsonObject json) => new(
        (string)json["c"]!, (string)json["id"]!, (long)json["rev"]!, (long)json["created"]!,
        DateTimeOffset.Parse((string)json["at"]!, System.Globalization.CultureInfo.InvariantCulture), (string)json["by"]!,
        json["v"] is JsonObject v ? (JsonObject)v.DeepClone() : null);

    internal static JsonObject WriteJson(RecordWrite write) => new()
    {
        ["tab"] = write.Writer,
        ["ops"] = new JsonArray(write.Ops.Select(o => (JsonNode)new JsonObject
        {
            ["n"] = o.N, ["c"] = o.Collection, ["id"] = o.Id, ["base"] = o.Base, ["v"] = o.Value?.DeepClone(),
        }).ToArray()),
    };

    private static async Task WriteAsync(HttpResponse response, JsonObject json, CancellationToken cancel)
    {
        response.ContentType = "application/json; charset=utf-8";
        await response.WriteAsync(json.ToJsonString(Wire), cancel).ConfigureAwait(false);
    }
}
