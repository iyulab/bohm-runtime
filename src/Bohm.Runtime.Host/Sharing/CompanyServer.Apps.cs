using System.Text.Json;
using System.Text.Json.Nodes;
using Bohm.Runtime.Sharing;
using LocalOrigin.AspNetCore;

namespace Bohm.Runtime.Host.Sharing;

/// <summary>
/// Applications shared on the company server (<see cref="SharedApps"/>):
/// <list type="table">
/// <item><term><c>POST /__share/v1/apps</c></term><description>A connected desktop (bearer token) shares an application:
/// <c>{ title, html, revision, records: { collection: [record] } }</c> → 201 <c>{ slug }</c>, the records written by that desktop's person.</description></item>
/// <item><term><c>GET /__share/v1/apps/{slug}</c></term><description>For the desktop that shared it: <c>{ slug, title, people: [{ id, name, viewing }] }</c>.</description></item>
/// <item><term><c>POST /__share/v1/apps/{slug}/people</c></term><description>For the desktop that shared it: <c>{ name }</c> → <c>{ id, name, key }</c> —
/// the invitation's key is said this once.</description></item>
/// <item><term><c>DELETE /__share/v1/apps/{slug}/people/{id}</c></term><description>For the desktop that shared it: takes the invitation
/// back — from then on its key reads, writes and opens nothing, and is told so (403 <c>{ reason: "revoked" }</c>). 204; 404 for no such invitation.</description></item>
/// <item><term><c>GET · POST /__share/v1/apps/{slug}/records</c></term><description>The records channel (<see cref="RecordsEndpoint"/>) for the
/// desktop that shared it (bearer token — written as its person) or an invited person (<c>X-Bohm-Key</c> — written as their name).
/// A page loaded from <c>/a/{slug}/app</c> runs with an origin of its own (<c>null</c>), so these answer it across origins.</description></item>
/// <item><term><c>GET /__share/v1/apps/{slug}/me</c></term><description>For an invited person (<c>X-Bohm-Key</c>): <c>{ title, inviter, me, viewing, ticket }</c>
/// — <c>ticket</c> loads the application's page once, within a minute. 403 for any other key, the same for an application that does not exist.</description></item>
/// <item><term><c>GET /a/{slug}/</c></term><description>The page an invitation link opens: it keeps the link's key for this browser and shows
/// the application in a frame, with a line saying who invited whom, where the records are kept and that the application cannot connect
/// outside. It names nothing before the key is checked.</description></item>
/// <item><term><c>GET /a/{slug}/app?t=&lt;ticket&gt;</c></term><description>The application's page, with the records channel in front, served as
/// a sandbox (no origin of its own to keep data in or reach another application's with) that can load and call nothing but this server.</description></item>
/// </list>
/// </summary>
internal sealed partial class CompanyServer
{
    private const string KeyHeader = "X-Bohm-Key";

    /// <summary>The header the owner's key of an application comes in.</summary>
    internal const string OwnerHeader = "X-Bohm-Owner";
    private const string AppPagePolicy = "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; connect-src 'self'; frame-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    private SharedApps? _apps;

    private SharedApps Apps => _apps ??= new SharedApps(_dataRoot, _options.Time);

    /// <summary>Answers the requests for shared applications; false when the request is not one.</summary>
    private async Task<bool> HandleAppsAsync(HttpContext context, string path, CancellationToken cancel)
    {
        var request = context.Request;
        var response = context.Response;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

        // /a/{slug}/ and /a/{slug}/app
        if (parts is ["a", var pageSlug, ..] && SharedApps.IsName(pageSlug) && (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)))
        {
            if (parts.Length == 2)
            {
                if (!path.EndsWith('/'))
                {
                    response.Redirect($"/a/{pageSlug}/");
                    return true;
                }

                await WriteResourceAsync(response, "server-app.html", "text/html; charset=utf-8", cancel, AppPagePolicy).ConfigureAwait(false);
                return true;
            }

            if (parts is [_, _, "app"])
            {
                await ServeAppPageAsync(context, pageSlug, cancel).ConfigureAwait(false);
                return true;
            }

            return false;
        }

        if (parts is ["__share", "app.js"] && HttpMethods.IsGet(request.Method))
        {
            await WriteResourceAsync(response, "server-app.js", "text/javascript; charset=utf-8", cancel).ConfigureAwait(false);
            return true;
        }

        if (parts is not ["__share", "v1", "apps", ..]) return false;

        if (parts is [_, _, _] && HttpMethods.IsPost(request.Method))
        {
            await ShareAsync(context, cancel).ConfigureAwait(false);
            return true;
        }

        if (parts.Length < 4 || !SharedApps.IsName(parts[3]))
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return true;
        }

        var slug = parts[3];
        switch (request.Method, parts.Length > 4 ? parts[4] : null)
        {
            case ("PUT", "app") when parts.Length == 5:
            {
                if (await OwnerAsync(request, slug, cancel).ConfigureAwait(false) is null)
                {
                    response.StatusCode = StatusCodes.Status401Unauthorized;
                    return true;
                }

                using var buffer = new MemoryStream();
                await request.Body.CopyToAsync(buffer, cancel).ConfigureAwait(false);
                var revision = int.TryParse(request.Query["revision"], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var given) ? given : 0;
                response.StatusCode = buffer.Length == 0 ? StatusCodes.Status400BadRequest
                    : await Apps.ReviseAsync(slug, buffer.ToArray(), revision, Note(request.Query["note"]), cancel).ConfigureAwait(false) ? StatusCodes.Status204NoContent : StatusCodes.Status409Conflict;
                return true;
            }
            case ("POST", "end") when parts.Length == 5:
            {
                if (await OwnerAsync(request, slug, cancel).ConfigureAwait(false) is null)
                {
                    response.StatusCode = StatusCodes.Status401Unauthorized;
                    return true;
                }

                await Apps.EndAsync(slug, cancel).ConfigureAwait(false);
                response.StatusCode = StatusCodes.Status204NoContent;
                return true;
            }
            case ("OPTIONS", "records" or "me"):
                AllowFrame(context);
                response.Headers.AccessControlAllowMethods = "GET, POST";
                response.Headers.AccessControlAllowHeaders = $"Content-Type, X-Bohm-Request, {KeyHeader}";
                response.Headers.AccessControlMaxAge = "600";
                response.StatusCode = StatusCodes.Status204NoContent;
                return true;
            case ("GET" or "POST", "records"):
                await RecordsAsync(context, slug, cancel).ConfigureAwait(false);
                return true;
            case ("GET", "me"):
                await MeAsync(context, slug, cancel).ConfigureAwait(false);
                return true;
            case ("DELETE", "people") when parts.Length == 6:
                if (await OwnerAsync(request, slug, cancel).ConfigureAwait(false) is null)
                {
                    response.StatusCode = StatusCodes.Status401Unauthorized;
                    return true;
                }

                response.StatusCode = await Apps.RevokeAsync(slug, parts[5], cancel).ConfigureAwait(false) ? StatusCodes.Status204NoContent : StatusCodes.Status404NotFound;
                return true;
            case ("GET", null):
            case ("POST", "people") when parts.Length == 5:
                if (await OwnerAsync(request, slug, cancel).ConfigureAwait(false) is not { } app)
                {
                    response.StatusCode = StatusCodes.Status401Unauthorized;
                    return true;
                }

                if (HttpMethods.IsPost(request.Method)) await InviteAsync(context, app, cancel).ConfigureAwait(false);
                else await WriteJsonAsync(response, OwnerView(app), cancel).ConfigureAwait(false);
                return true;
            default:
                response.StatusCode = StatusCodes.Status404NotFound;
                return true;
        }
    }

    // What the owner asked for, as a line people read: one line, not too long.
    private static string? Note(string? note) =>
        string.IsNullOrWhiteSpace(note) ? null : string.Join(' ', note.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) is var line && line.Length > 120 ? line[..119] + "\u2026" : line;

    /// <summary>Whether <paramref name="request"/> may skip the <c>X-Bohm-Request</c> check: a browser's question before a call across origins.</summary>
    private static bool IsPreflight(HttpRequest request, string path) =>
        HttpMethods.IsOptions(request.Method) && path.StartsWith("/__share/v1/apps/", StringComparison.Ordinal);

    private async Task ShareAsync(HttpContext context, CancellationToken cancel)
    {
        var response = context.Response;
        if (await DeviceAsync(context.Request, cancel).ConfigureAwait(false) is not { } device)
        {
            response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        JsonObject? body;
        try
        {
            body = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: cancel).ConfigureAwait(false) as JsonObject;
        }
        catch (JsonException)
        {
            body = null;
        }

        if (body?["title"] is not JsonValue titleValue || !titleValue.TryGetValue<string>(out var title) || string.IsNullOrWhiteSpace(title)
            || body["html"] is not JsonValue htmlValue || !htmlValue.TryGetValue<string>(out var html) || html.Length == 0)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var records = new Dictionary<string, IReadOnlyList<JsonObject>>(StringComparer.Ordinal);
        if (body["records"] is JsonObject collections)
            foreach (var (name, rows) in collections)
            {
                if (name.Length is 0 or > RecordLedger.MaxNameLength || rows is not JsonArray array || array.Any(r => r is not JsonObject))
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                records[name] = array.Select(r => (JsonObject)r!.DeepClone()).ToList();
            }

        var revision = body["revision"] is JsonValue r && r.TryGetValue<int>(out var n) ? n : 1;
        var (app, ownerKey) = await Apps.CreateAsync(title.Trim(), System.Text.Encoding.UTF8.GetBytes(html), device.PersonName, revision, records, cancel).ConfigureAwait(false);
        response.StatusCode = StatusCodes.Status201Created;
        await WriteJsonAsync(response, new JsonObject { ["slug"] = app.Slug, ["owner"] = ownerKey, ["ownerName"] = app.OwnerName }, cancel).ConfigureAwait(false);
    }

    // The owner is whoever holds the application's owner key — not a computer: the key goes with a backup to a new one.
    private Task<SharedApp?> OwnerAsync(HttpRequest request, string slug, CancellationToken cancel) =>
        Apps.ByOwnerKeyAsync(slug, request.Headers[OwnerHeader], cancel);

    private JsonObject OwnerView(SharedApp app) => new()
    {
        ["slug"] = app.Slug,
        ["title"] = app.Title,
        ["people"] = new JsonArray(app.Invites.Where(i => i.RevokedAt is null).Select(i => (JsonNode)new JsonObject
        {
            ["id"] = i.Id, ["name"] = i.Name, ["viewing"] = Apps.Viewing(app.Slug, i.Id),
        }).ToArray()),
    };

    private async Task InviteAsync(HttpContext context, SharedApp app, CancellationToken cancel)
    {
        var response = context.Response;
        string? name;
        try
        {
            name = (await JsonNode.ParseAsync(context.Request.Body, cancellationToken: cancel).ConfigureAwait(false))?["name"]?.GetValue<string>()?.Trim();
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            name = null;
        }

        if (string.IsNullOrEmpty(name) || name.Length > 80)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var (invite, key) = await Apps.InviteAsync(app.Slug, name, cancel).ConfigureAwait(false);
        await WriteJsonAsync(response, new JsonObject { ["id"] = invite.Id, ["name"] = invite.Name, ["key"] = key }, cancel).ConfigureAwait(false);
    }

    private async Task RecordsAsync(HttpContext context, string slug, CancellationToken cancel)
    {
        var request = context.Request;
        string author;
        string? inviteId = null;
        if (request.Headers.ContainsKey(KeyHeader))
        {
            AllowFrame(context);
            if (await Apps.ByKeyAsync(slug, request.Headers[KeyHeader], cancel).ConfigureAwait(false) is not var (_, invite))
            {
                await RefuseAsync(context, slug, cancel).ConfigureAwait(false);
                return;
            }

            author = invite.Name;
            inviteId = invite.Id;
            if (HttpMethods.IsGet(request.Method)) Apps.Seen(slug, invite.Id);
        }
        else if (await OwnerAsync(request, slug, cancel).ConfigureAwait(false) is { } app)
        {
            // Sharing ended: its owner reads the records as they finally are; nobody writes them any more.
            if (app.EndedAt is not null && !HttpMethods.IsGet(request.Method))
            {
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                return;
            }

            author = app.OwnerName;
        }
        else
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        IRecordStore store = new AuthoredLedger(await Apps.LedgerAsync(slug).ConfigureAwait(false), author);
        if (inviteId is null)
        {
            await RecordsEndpoint.HandleAsync(context, store).ConfigureAwait(false);
            return;
        }

        try
        {
            await RecordsEndpoint.HandleAsync(context, new InvitedStore(store, Apps.Revocation(slug, inviteId))).ConfigureAwait(false);
        }
        catch (InvitationTakenBackException) when (!context.Response.HasStarted)
        {
            await RefuseAsync(context, slug, cancel).ConfigureAwait(false);
        }
    }

    private async Task MeAsync(HttpContext context, string slug, CancellationToken cancel)
    {
        AllowFrame(context);
        if (await Apps.ByKeyAsync(slug, context.Request.Headers[KeyHeader], cancel).ConfigureAwait(false) is not var (app, invite))
        {
            await RefuseAsync(context, slug, cancel).ConfigureAwait(false);
            return;
        }

        Apps.Seen(slug, invite.Id);
        await WriteJsonAsync(context.Response, new JsonObject
        {
            ["title"] = app.Title,
            ["inviter"] = app.OwnerName,
            ["me"] = invite.Name,
            ["viewing"] = app.Invites.Count(i => i.RevokedAt is null && Apps.Viewing(slug, i.Id)),
            ["revision"] = app.Revision,
            ["note"] = app.RevisionNote,
            ["ticket"] = Apps.Ticket(slug, invite.Id),
        }, cancel).ConfigureAwait(false);
    }

    private async Task ServeAppPageAsync(HttpContext context, string slug, CancellationToken cancel)
    {
        var request = context.Request;
        var response = context.Response;
        if (!Apps.UseTicket(slug, request.Query["t"], out var inviteId) || await Apps.GetAsync(slug, cancel).ConfigureAwait(false) is not { EndedAt: null } app
            || app.Invites.FirstOrDefault(i => i.Id == inviteId && i.RevokedAt is null) is not { } invite)
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var ledger = await Apps.LedgerAsync(slug).ConfigureAwait(false);
        var page = await ledger.ReadAsync(0, TimeSpan.Zero, cancel).ConfigureAwait(false);
        var records = RecordsEndpoint.Script($"/__share/v1/apps/{slug}/records", new Dictionary<string, string> { ["X-Bohm-Request"] = "1" }, "omit",
            "p" + Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)), invite.Name, page, keyFromHash: KeyHeader);
        var html = await Apps.HtmlAsync(slug, cancel).ConfigureAwait(false);
        var (body, charset) = DocumentInjector.Inject(html, "<script>" + MemoryStorageScript + "</script><script>" + records + "</script>");

        var origin = $"{request.Scheme}://{request.Host}";
        response.Headers.ContentSecurityPolicy =
            "sandbox allow-scripts allow-forms allow-modals allow-downloads; " +
            $"default-src 'self' {origin}; script-src 'self' {origin} 'unsafe-inline'; style-src 'self' {origin} 'unsafe-inline'; " +
            $"img-src 'self' {origin} data: blob:; font-src 'self' {origin} data:; media-src 'self' {origin} data: blob:; connect-src 'self' {origin}; " +
            $"frame-ancestors {origin}; base-uri 'none'; form-action 'none'";
        response.ContentType = $"text/html; charset={charset}";
        response.ContentLength = body.Length;
        if (HttpMethods.IsGet(request.Method)) await response.Body.WriteAsync(body, cancel).ConfigureAwait(false);
    }

    // A sandboxed page has no storage of its own: reading localStorage would throw and stop the application. What it keeps there
    // lasts for the page; its records are what the people share.
    private const string MemoryStorageScript =
        "(function(){function make(){var d=new Map();var s={getItem:function(k){k=String(k);return d.has(k)?d.get(k):null}," +
        "setItem:function(k,v){d.set(String(k),String(v))},removeItem:function(k){d.delete(String(k))},clear:function(){d.clear()}," +
        "key:function(i){var a=Array.from(d.keys());return i>=0&&i<a.length?a[i]:null}};Object.defineProperty(s,'length',{get:function(){return d.size}});return s}" +
        "['localStorage','sessionStorage'].forEach(function(n){try{window[n].length}catch(e){try{Object.defineProperty(window,n,{value:make(),configurable:true})}catch(x){}}})})();";

    // 403 for a key that opens nothing here. The holder of a key that was taken back, or of one to an application whose sharing
    // ended, is told so (and who ended it) — they had the application already; anyone else learns nothing, not even whether it exists.
    private async Task RefuseAsync(HttpContext context, string slug, CancellationToken cancel)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        if (await Apps.ClosedForAsync(slug, context.Request.Headers[KeyHeader], cancel).ConfigureAwait(false) is var (reason, app))
            await WriteJsonAsync(context.Response, reason == "ended"
                ? new JsonObject { ["reason"] = reason, ["by"] = app.OwnerName }
                : new JsonObject { ["reason"] = reason }, cancel).ConfigureAwait(false);
    }

    // A page loaded as a sandbox calls this server from the origin "null"; it carries the invitation's key, never a cookie.
    private static void AllowFrame(HttpContext context)
    {
        if (context.Request.Headers.Origin == "null") context.Response.Headers.AccessControlAllowOrigin = "null";
    }

    private static async Task WriteJsonAsync(HttpResponse response, JsonObject json, CancellationToken cancel)
    {
        response.ContentType = "application/json; charset=utf-8";
        await response.WriteAsync(json.ToJsonString(), cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// Records read and written with an invitation: a read waiting for news when the invitation is taken back ends there, and
    /// one that got news after it was taken back gives nothing - what was added after that never reaches the window.
    /// </summary>
    private sealed class InvitedStore(IRecordStore inner, CancellationToken revoked) : IRecordStore
    {
        public async Task<RecordPage> ReadAsync(long since, TimeSpan wait, CancellationToken cancel = default)
        {
            using var both = CancellationTokenSource.CreateLinkedTokenSource(cancel, revoked);
            RecordPage page;
            try
            {
                page = await inner.ReadAsync(since, wait, both.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (revoked.IsCancellationRequested && !cancel.IsCancellationRequested)
            {
                throw new InvitationTakenBackException();
            }

            return revoked.IsCancellationRequested ? throw new InvitationTakenBackException() : page;
        }

        // A write still waiting its turn when the invitation is taken back (or sharing ends) is not applied: the owner may be
        // reading the records as they finally are.
        public async Task<RecordWriteResult> WriteAsync(RecordWrite write, CancellationToken cancel = default)
        {
            using var both = CancellationTokenSource.CreateLinkedTokenSource(cancel, revoked);
            try
            {
                return revoked.IsCancellationRequested ? throw new InvitationTakenBackException() : await inner.WriteAsync(write, both.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (revoked.IsCancellationRequested && !cancel.IsCancellationRequested)
            {
                throw new InvitationTakenBackException();
            }
        }
    }

    private sealed class InvitationTakenBackException : Exception;
}
