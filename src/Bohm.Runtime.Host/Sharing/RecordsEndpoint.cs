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
    // What the records channel says to the person itself — the card shown when someone else changed a record first. {0} is a name
    // or a record's first text. The page's language picks the set; English otherwise.
    private static readonly JsonObject CardWords = new()
    {
        ["ko"] = Words(
            editedFirst: "{0} 님이 이 기록을 먼저 고쳤습니다", editedBeforeRemove: "{0} 님이 이 기록을 먼저 고쳐, 아직 지우지 않았습니다",
            removedFirst: "{0} 님이 이 기록을 먼저 지웠습니다", removedFirstSomeone: "다른 분이 이 기록을 먼저 지웠습니다",
            whichOf: "«{0}» — 두 분이 같은 기록을 다르게 바꿨습니다. 어느 쪽을 남길까요?", which: "두 분이 같은 기록을 다르게 바꿨습니다. 어느 쪽을 남길까요?",
            theirs: "{0} 님", someone: "다른 분", mine: "내 입력 · 아직 저장 안 됨", removed: "(지움)",
            keepTheirs: "{0} 님 것 남기기", keepRemoved: "지운 대로 두기", keepRecord: "지우지 않고 두기",
            useMine: "내 것으로 바꾸기", restoreMine: "내 것으로 되살리기", removeAnyway: "그래도 지우기"),
        ["en"] = Words(
            editedFirst: "{0} changed this record first", editedBeforeRemove: "{0} changed this record first, so it was not removed",
            removedFirst: "{0} removed this record first", removedFirstSomeone: "Someone removed this record first",
            whichOf: "“{0}” — you both changed the same record differently. Which one should stay?", which: "You both changed the same record differently. Which one should stay?",
            theirs: "{0}", someone: "Someone else", mine: "Yours · not saved yet", removed: "(removed)",
            keepTheirs: "Keep {0}’s", keepRemoved: "Leave it removed", keepRecord: "Keep the record",
            useMine: "Use mine", restoreMine: "Bring mine back", removeAnyway: "Remove anyway"),
        ["ja"] = Words(
            editedFirst: "{0}さんがこの記録を先に変更しました", editedBeforeRemove: "{0}さんがこの記録を先に変更したため、まだ削除していません",
            removedFirst: "{0}さんがこの記録を先に削除しました", removedFirstSomeone: "ほかの人がこの記録を先に削除しました",
            whichOf: "「{0}」— 同じ記録をお二人が違う内容に変更しました。どちらを残しますか？", which: "同じ記録をお二人が違う内容に変更しました。どちらを残しますか？",
            theirs: "{0}さん", someone: "ほかの人", mine: "自分の入力 · まだ保存されていません", removed: "（削除）",
            keepTheirs: "{0}さんの内容を残す", keepRemoved: "削除のままにする", keepRecord: "削除せずに残す",
            useMine: "自分の内容にする", restoreMine: "自分の内容で戻す", removeAnyway: "それでも削除する"),
        ["zh"] = Words(
            editedFirst: "{0} 先修改了这条记录", editedBeforeRemove: "{0} 先修改了这条记录，因此尚未删除",
            removedFirst: "{0} 先删除了这条记录", removedFirstSomeone: "其他人先删除了这条记录",
            whichOf: "“{0}”— 你们把同一条记录改成了不同的内容。保留哪一个？", which: "你们把同一条记录改成了不同的内容。保留哪一个？",
            theirs: "{0}", someone: "其他人", mine: "我的输入 · 尚未保存", removed: "（已删除）",
            keepTheirs: "保留 {0} 的", keepRemoved: "保持删除", keepRecord: "保留这条记录",
            useMine: "改用我的", restoreMine: "用我的恢复", removeAnyway: "仍然删除"),
    };

    private static JsonObject Words(string editedFirst, string editedBeforeRemove, string removedFirst, string removedFirstSomeone, string whichOf,
        string which, string theirs, string someone, string mine, string removed, string keepTheirs, string keepRemoved, string keepRecord,
        string useMine, string restoreMine, string removeAnyway) => new()
    {
        ["editedFirst"] = editedFirst, ["editedBeforeRemove"] = editedBeforeRemove, ["removedFirst"] = removedFirst,
        ["removedFirstSomeone"] = removedFirstSomeone, ["whichOf"] = whichOf, ["which"] = which, ["theirs"] = theirs, ["someone"] = someone,
        ["mine"] = mine, ["removed"] = removed, ["keepTheirs"] = keepTheirs, ["keepRemoved"] = keepRemoved, ["keepRecord"] = keepRecord,
        ["useMine"] = useMine, ["restoreMine"] = restoreMine, ["removeAnyway"] = removeAnyway,
    };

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
            ["words"] = CardWords.DeepClone(),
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
