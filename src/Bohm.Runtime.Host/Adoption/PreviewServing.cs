using System.Text.Json;
using Bohm.Runtime.Adoption;
using Bohm.Runtime.Pages;
using LocalOrigin.AspNetCore.Previews;
using LocalOrigin.AspNetCore.Storage;
using LocalOrigin.Origins;

namespace Bohm.Runtime.Host.Adoption;

/// <summary>
/// Serves a proposed document (<see cref="AppPreviews"/>) from its own origin, the way the
/// application's document is served — same injected script, same policy, the application's data
/// as it is now — so that whatever breaks while it loads shows before anyone takes it in.
/// </summary>
/// <remarks>
/// Nothing the preview does reaches the application: it has another origin (its own browser
/// storage, no session cookie of the application), its writes are acknowledged and dropped, it
/// reads the application's sources as they are,
/// records no use, asks no model (a call to one is declined and noted) and adds nothing to what the application is told it is missing.
/// Load errors and refused requests are kept on the preview, for the caller to read, with what its origin is serving
/// right now (<see cref="ScopeActivity"/> — requests in flight, and when that last changed): a caller waits for the
/// page to go quiet rather than a fixed time.
/// A proposed new application is tried with pages the person sends it (<see cref="AppPreviews.Preview.Pages"/>):
/// once one has arrived, its calls to a model are relayed as the application's would be — sending a page to
/// try it with is the person asking it to do its work — and it is served with a session of its own, so that
/// only its own page can make them.
/// </remarks>
internal static class PreviewServing
{
    public static async Task ServeAsync(HttpContext context, string token)
    {
        var response = context.Response;
        var previews = context.RequestServices.GetRequiredService<AppPreviews>();
        var catalog = context.RequestServices.GetRequiredService<AdoptionCatalog>();
        if (previews.Find(token) is not { } preview
            || preview.AppId is { } previewed && await catalog.GetAsync(previewed, context.RequestAborted).ConfigureAwait(false) is not { ArchivedAt: null })
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using var serving = context.RequestServices.GetRequiredService<ScopeActivity>().Begin(token);
        AdoptedAppServing.Profile.Apply(response);
        if (AdoptedAppServing.Profile.Refuses(context.Request))
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var request = context.Request;
        var path = request.Path;
        // A proposed new application has none behind it: no data, no cached code, the rows just read for its sources.
        var app = preview.AppId is { } appId ? await context.RequestServices.GetRequiredService<OpenApps>().GetAsync(appId).ConfigureAwait(false) : null;
        if (path == AdoptedAppServing.StoragePath)
        {
            var writes = context.RequestServices.GetRequiredService<StorageChannel>();
            // A proposed new application keeps what the person writes while trying it — it goes with the application when
            // taken in. A preview of an existing application acknowledges its writes as applied, so the page goes on as it
            // would, and keeps them nowhere.
            if (preview.AppId is null) await writes.HandleAsync(context, preview.Scope, _ => previews.ScratchAsync(preview, token)).ConfigureAwait(false);
            else await writes.DiscardAsync(context).ConfigureAwait(false);
            return;
        }

        if (path == Sharing.RecordsEndpoint.Path)
        {
            await PreviewRecordsAsync(context, app).ConfigureAwait(false);
            return;
        }

        if (path == AdoptedAppServing.ProblemsPath)
        {
            if (await context.RequestServices.GetRequiredService<ProblemReports>().ReceiveAsync(context).ConfigureAwait(false) is { } problem)
                ProblemReports.AddTo(preview.Report, problem);
            return;
        }

        if (path == AdoptedAppServing.UsagePath)
        {
            await IgnoreUsageAsync(context).ConfigureAwait(false);
            return;
        }

        if (path.StartsWithSegments("/__bohm/llm"))
        {
            if (preview.Pages is { Any: true }) await Llm.LlmProxy.HandleAsync(context, preview.Scope, app: null).ConfigureAwait(false);
            else await DeclineModelAsync(context, preview).ConfigureAwait(false);
            return;
        }

        if (path.StartsWithSegments("/__bohm/asset"))
        {
            if (app is null) response.StatusCode = StatusCodes.Status404NotFound;
            else await AssetServing.ServeCachedAsync(context, app).ConfigureAwait(false);
            return;
        }

        if (path.StartsWithSegments(SourcesServing.PathPrefix))
        {
            await (app is null ? SourcesServing.ServeToPreviewAsync(context, preview.Readings, preview.Unread) : SourcesServing.ServeToPreviewAsync(context, app)).ConfigureAwait(false);
            return;
        }

        if (path.StartsWithSegments(PagesServing.PathPrefix))
        {
            await PagesServing.ServeToPreviewAsync(context, (ReceivedPages?)preview.Pages ?? app?.Pages).ConfigureAwait(false);
            return;
        }

        if (path != "/" || !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var channel = context.RequestServices.GetRequiredService<StorageChannel>();
        var items = app is null ? AppPreviews.Written(preview) : app.Storage.GetItems();
        // A version that keeps records one by one sees the lists as the records the runtime carries — not again under their keys.
        if (app is not null && AdoptedAppServing.UsesRecords(preview.Html)) items = Bohm.Runtime.Sharing.RecordLists.Without(items, Bohm.Runtime.Sharing.RecordLists.Find(items));
        // One that pages can be sent to gets a session, as an application's page does — what lets its own page, and no
        // other, call a model once a page has arrived, and write to the store kept with it.
        var page = preview.Pages is null ? new ChannelPage("preview", channel.Script("preview", items)) : channel.Open(context, preview.Scope, items);
        var records = AdoptedAppServing.UsesRecords(preview.Html)
            ? Sharing.RecordsEndpoint.Script(Sharing.RecordsEndpoint.Path, new Dictionary<string, string> { [AdoptedAppServing.RequestHeader] = "1" }, "same-origin",
                page.Tab, Sharing.RecordStores.Me, await PreviewSeedAsync(context, app).ConfigureAwait(false))
            : null;
        var (body, charset) = AdoptedAppServing.Inject(context, preview.Html, page, app, preview.AppId ?? "preview", records);
        response.Headers.CacheControl = "no-store";
        response.ContentType = $"text/html; charset={charset}";
        response.ContentLength = body.Length;
        if (HttpMethods.IsGet(request.Method))
            await response.Body.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// The records a preview starts with: the application's own, or — for an application that keeps its lists whole, looked at
    /// in the version that keeps them record by record — those lists as records, as taking the version in would make them; with
    /// records already kept, those and the list items not carried yet.
    /// </summary>
    private static async Task<Bohm.Runtime.Sharing.RecordPage> PreviewSeedAsync(HttpContext context, OpenApp? app)
    {
        var time = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        if (app is null) return new Bohm.Runtime.Sharing.RecordPage(0, []);
        var pending = Bohm.Runtime.Sharing.RecordLists.AsPage(await Sharing.RecordMigration.Pending(app.Records, app.Storage, context.RequestAborted).ConfigureAwait(false),
            Sharing.RecordStores.Me, time.GetUtcNow());
        if (!app.Records.HasLedger) return pending;
        // Kept records, then the list items taking the version in would add (gone back, items added there since): what it would show.
        var kept = await (await app.Records.LedgerAsync(context.RequestAborted).ConfigureAwait(false)).ReadAsync(0, TimeSpan.Zero, context.RequestAborted).ConfigureAwait(false);
        var added = pending.Changes.Select(s => s with { Id = "p" + (kept.Seq + s.Rev), Rev = kept.Seq + s.Rev, Created = kept.Seq + s.Created }).ToList();
        return new Bohm.Runtime.Sharing.RecordPage(kept.Seq + added.Count, [.. kept.Changes, .. added]);
    }

    /// <summary>
    /// The records channel of a preview: it reads what it was given, and a write is answered as kept without being kept — a
    /// look at a version changes no data, as the preview's storage writes are dropped.
    /// </summary>
    private static async Task PreviewRecordsAsync(HttpContext context, OpenApp? app)
    {
        var request = context.Request;
        var response = context.Response;
        if (request.Headers[AdoptedAppServing.RequestHeader] != "1")
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        response.ContentType = "application/json; charset=utf-8";
        if (HttpMethods.IsGet(request.Method))
        {
            var since = long.TryParse(request.Query["since"], out var s) ? s : 0;
            var seed = await PreviewSeedAsync(context, app).ConfigureAwait(false);
            if (since > 0)
            {
                // Nothing changes under a preview: the page is kept waiting, as for a ledger nobody writes.
                try
                {
                    await Task.Delay(Sharing.RecordsEndpoint.MaxWait, context.RequestAborted).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                seed = new Bohm.Runtime.Sharing.RecordPage(since, []);
            }

            await response.WriteAsync(Sharing.RecordsEndpoint.PageJson(seed).ToJsonString(), context.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (await Sharing.RecordsEndpoint.ReadWriteAsync(request, context.RequestAborted).ConfigureAwait(false) is not { } write)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var at = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        var rev = 1_000_000L;
        var applied = write.Ops.Select(o => new Bohm.Runtime.Sharing.RecordState(o.Collection, o.Id, ++rev, rev, at, Sharing.RecordStores.Me, o.Value)).ToList();
        var result = new Bohm.Runtime.Sharing.RecordWriteResult(rev, write.Ops.Count == 0 ? 0 : write.Ops.Max(o => o.N), applied, []);
        await response.WriteAsync(Sharing.RecordsEndpoint.ResultJson(result).ToJsonString(), context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// A call the application's page would relay to a model. The preview relays none — it would spend
    /// the person's key and send their data for a look — and answers at once, the way a provider
    /// answers a request it cannot serve, so the page goes on as it does when a model is unavailable.
    /// That it asked is kept on the preview: what followed from the answer is not what taking it in would show.
    /// </summary>
    private static async Task DeclineModelAsync(HttpContext context, AppPreviews.Preview preview)
    {
        preview.MarkAskedModel();
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync("""{"error":{"type":"preview","message":"No model is asked while a revision is previewed."}}""",
            context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>Use the page reports is not use of the application: answered (see <see cref="UsageEndpoint"/> for why with a body) and dropped.</summary>
    private static async Task IgnoreUsageAsync(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method) || !PageRequests.IsFromThePage(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        await context.Response.WriteAsync("{}", context.RequestAborted).ConfigureAwait(false);
    }
}
