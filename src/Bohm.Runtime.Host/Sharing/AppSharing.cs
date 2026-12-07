using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Bohm.Runtime.Adoption;
using Bohm.Runtime.Host.Adoption;
using Bohm.Runtime.Sharing;

namespace Bohm.Runtime.Host.Sharing;

/// <summary>
/// Sharing an application on the company server this computer is connected to:
/// <list type="table">
/// <item><term><c>GET /__control/apps/{id}/sharing</c></term><description><c>{ state }</c>: <c>needs-server</c> (not connected),
/// <c>needs-records</c> (it keeps its lists whole under storage keys — <c>lists: [key]</c> — so two people's writes would replace
/// each other: it needs the change that keeps them record by record first), <c>ready</c> (it can be shared), the two with the server
/// (<c>serverName</c>, <c>address</c>) and what would go with it (<c>collections: [{ name, count, fields }]</c>), or <c>shared</c>
/// with <c>{ address, title, people: [{ id, name, link, viewing }] }</c> — <c>viewing</c> asked of the server, false when it does not answer.</description></item>
/// <item><term><c>POST /__control/apps/{id}/sharing</c></term><description>Shares it: its code and its records go to the server, and
/// from then on its pages read and write the records there. The view as above; 409 with the state when it is not <c>ready</c>, 503 when the server does not answer.</description></item>
/// <item><term><c>POST /__control/apps/{id}/sharing/people</c></term><description><c>{ name }</c> — invites a person: the view, with
/// the new person's link (it opens the application for them alone; it is kept here so it can be sent again).</description></item>
/// <item><term><c>DELETE /__control/apps/{id}/sharing/people/{person}</c></term><description>Takes the person's invitation back on the
/// server — their link, and a page they have open, stop reading and writing — and drops them from the view. The view; 503 when the server does not answer.</description></item>
/// <item><term><c>POST /__control/apps/{id}/sharing/end</c></term><description>Ends sharing it: the server stops taking anyone's
/// writes and opening it by any link, its records as they finally are there become this computer's again (with who wrote each and
/// when), and the application is kept on this computer only. The view, with <c>took</c> (how many records came back); 503 when the
/// server does not answer — asked again, it goes on where it stopped.</description></item>
/// </list>
/// <para>A new revision of a shared application's code goes to the server as it is made (<see cref="SendRevisionAsync"/>): the
/// pages people have open there learn of it. One the server did not take is shown (<c>revisionUnsent</c>) and sent again.</para>
/// </summary>
internal static class AppSharing
{
    public static async Task HandleAsync(HttpContext context, string appId, string[] rest)
    {
        var request = context.Request;
        var response = context.Response;
        var cancel = context.RequestAborted;
        var services = context.RequestServices;
        var catalog = services.GetRequiredService<AdoptionCatalog>();
        if (await catalog.GetAsync(appId, cancel).ConfigureAwait(false) is not { ArchivedAt: null } adopted)
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var app = await services.GetRequiredService<OpenApps>().GetAsync(appId).ConfigureAwait(false);
        var server = services.GetRequiredService<CompanyServerClient>();
        var clients = services.GetRequiredService<IHttpClientFactory>();
        switch (request.Method, rest)
        {
            case ("GET", []):
                await WriteAsync(response, await ViewAsync(app, catalog, appId, server, clients, cancel, services).ConfigureAwait(false), cancel).ConfigureAwait(false);
                return;

            case ("POST", []):
            {
                var view = await ViewAsync(app, catalog, appId, server, clients, cancel).ConfigureAwait(false);
                if ((string?)view["state"] is not ("ready" or "carrying") || await server.ConnectionAsync(cancel).ConfigureAwait(false) is not { } connection)
                {
                    response.StatusCode = StatusCodes.Status409Conflict;
                    await WriteAsync(response, view, cancel).ConfigureAwait(false);
                    return;
                }

                var html = await catalog.ReadHtmlAsync(appId, cancel).ConfigureAwait(false);
                var records = new JsonObject();
                if (app.Records.HasLedger)
                    foreach (var group in (await app.Records.LedgerAsync(cancel).ConfigureAwait(false)).List().GroupBy(r => r.Collection, StringComparer.Ordinal))
                        records[group.Key] = new JsonArray(group.Select(r =>
                        {
                            var row = (JsonObject)r.Value!.DeepClone();
                            row["_id"] = r.Id;
                            // Who wrote it stays with it — an application shared again, after its sharing ended, keeps its authors.
                            row["_changedBy"] = r.By == RecordStores.Me ? connection.PersonName : r.By;
                            row["_changedAt"] = r.At.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
                            return (JsonNode)row;
                        }).ToArray());
                var title = adopted.Title ?? TitleOf(html) ?? "앱";
                var body = new JsonObject { ["title"] = title, ["html"] = Encoding.UTF8.GetString(html), ["revision"] = adopted.Revision, ["records"] = records };
                JsonObject? answer;
                try
                {
                    answer = await SendAsync(clients, connection.Address, ("Authorization", "Bearer " + connection.Token), HttpMethod.Post, "/__share/v1/apps", body, cancel).ConfigureAwait(false);
                }
                catch (HttpRequestException)
                {
                    answer = null;
                }

                if ((string?)answer?["slug"] is not { } slug || (string?)answer["owner"] is not { } ownerKey)
                {
                    response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteAsync(response, new JsonObject { ["state"] = "unreachable" }, cancel).ConfigureAwait(false);
                    return;
                }

                await app.Records.SaveShareAsync(new AppShare(connection.Address, slug, title, DateTimeOffset.UtcNow, [], ownerKey,
                    (string?)answer["ownerName"] ?? connection.PersonName, adopted.Revision), cancel).ConfigureAwait(false);
                await WriteAsync(response, await ViewAsync(app, catalog, appId, server, clients, cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
                return;
            }

            case ("POST", ["people"]):
            {
                string? name;
                try
                {
                    name = (await JsonNode.ParseAsync(request.Body, cancellationToken: cancel).ConfigureAwait(false))?["name"]?.GetValue<string>()?.Trim();
                }
                catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException)
                {
                    name = null;
                }

                if (string.IsNullOrEmpty(name) || name.Length > 80)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                if (await app.Records.ShareAsync(cancel).ConfigureAwait(false) is not { } share)
                {
                    response.StatusCode = StatusCodes.Status409Conflict;
                    await WriteAsync(response, await ViewAsync(app, catalog, appId, server, clients, cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
                    return;
                }

                JsonObject? invited;
                try
                {
                    invited = await AsOwnerAsync(clients, share, HttpMethod.Post, "/people", new JsonObject { ["name"] = name }, cancel).ConfigureAwait(false);
                }
                catch (HttpRequestException)
                {
                    invited = null;
                }

                if ((string?)invited?["key"] is not { } key || (string?)invited["id"] is not { } id)
                {
                    response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteAsync(response, new JsonObject { ["state"] = "unreachable" }, cancel).ConfigureAwait(false);
                    return;
                }

                var link = $"{share.Address.TrimEnd('/')}/a/{share.Slug}/#k={key}";
                await app.Records.SaveShareAsync(share with { People = [.. share.People, new AppSharePerson(id, name, link, DateTimeOffset.UtcNow)] }, cancel).ConfigureAwait(false);
                var view = await ViewAsync(app, catalog, appId, server, clients, cancel).ConfigureAwait(false);
                view["invited"] = new JsonObject { ["id"] = id, ["name"] = name, ["link"] = link };
                await WriteAsync(response, view, cancel).ConfigureAwait(false);
                return;
            }

            case ("DELETE", ["people", var personId]):
            {
                if (await app.Records.ShareAsync(cancel).ConfigureAwait(false) is not { } share || share.People.All(p => p.Id != personId))
                {
                    response.StatusCode = StatusCodes.Status409Conflict;
                    await WriteAsync(response, await ViewAsync(app, catalog, appId, server, clients, cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
                    return;
                }

                try
                {
                    await AsOwnerAsync(clients, share, HttpMethod.Delete, $"/people/{Uri.EscapeDataString(personId)}", null, cancel).ConfigureAwait(false);
                }
                catch (HttpRequestException exception) when (exception.StatusCode != HttpStatusCode.NotFound)
                {
                    // Not taken back: the person keeps it here until the server says it is done. (404: the server has no such invitation — nothing to take back.)
                    response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteAsync(response, new JsonObject { ["state"] = "unreachable" }, cancel).ConfigureAwait(false);
                    return;
                }

                await app.Records.SaveShareAsync(share with { People = [.. share.People.Where(p => p.Id != personId)] }, cancel).ConfigureAwait(false);
                await WriteAsync(response, await ViewAsync(app, catalog, appId, server, clients, cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
                return;
            }

            case ("POST", ["end"]):
            {
                if (await app.Records.ShareAsync(cancel).ConfigureAwait(false) is not { } share)
                {
                    response.StatusCode = StatusCodes.Status409Conflict;
                    await WriteAsync(response, await ViewAsync(app, catalog, appId, server, clients, cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
                    return;
                }

                // In this order, so no one's record is left behind: the server stops taking writes first, then the records are read
                // as they finally are and kept here, and only then is the share let go. Stopped on the way, asking again goes on.
                if (!share.Ending) await app.Records.SaveShareAsync(share = share with { Ending = true }, cancel).ConfigureAwait(false);
                RecordPage final;
                try
                {
                    await AsOwnerAsync(clients, share, HttpMethod.Post, "/end", null, cancel).ConfigureAwait(false);
                    final = await new RemoteRecordStore(clients, share.Address, share.OwnerKey, share.Slug).ReadAsync(0, TimeSpan.Zero, cancel).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancel.IsCancellationRequested)
                {
                    response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await WriteAsync(response, new JsonObject { ["state"] = "unreachable" }, cancel).ConfigureAwait(false);
                    return;
                }

                await app.Records.EndShareAsync(final.Changes, cancel).ConfigureAwait(false);
                var ended = await ViewAsync(app, catalog, appId, server, clients, cancel).ConfigureAwait(false);
                ended["took"] = final.Changes.Count;
                await WriteAsync(response, ended, cancel).ConfigureAwait(false);
                return;
            }

            default:
                response.StatusCode = StatusCodes.Status404NotFound;
                return;
        }
    }

    /// <summary>
    /// Whether an application running <paramref name="before"/> may run <paramref name="after"/> as far as sharing goes. Shared, its
    /// people open it from the server, where a page's storage lasts only as long as the page: a version that keeps things there, or
    /// one that leaves the records the people write unread, is not taken until sharing has ended and the records are here again.
    /// </summary>
    internal static async Task<bool> TakesAsync(IServiceProvider services, string appId, byte[] before, byte[] after, CancellationToken cancel)
    {
        if (AdoptedAppServing.UsesRecords(after)) return true;
        if (!AdoptedAppServing.UsesRecords(before) && !RecordLists.KeepsInStorage(Encoding.UTF8.GetString(after))) return true;
        var app = await services.GetRequiredService<OpenApps>().GetAsync(appId).ConfigureAwait(false);
        return await app.Records.ShareAsync(cancel).ConfigureAwait(false) is null;
    }

    /// <summary>
    /// Sends <paramref name="appId"/>'s code as it now is to the company server it is shared on, when it is: the pages people have
    /// open there learn of the new revision. When the server does not take it, the share notes so, and it is sent again later.
    /// </summary>
    internal static async Task SendRevisionAsync(IServiceProvider services, string appId, CancellationToken cancel)
    {
        var app = await services.GetRequiredService<OpenApps>().GetAsync(appId).ConfigureAwait(false);
        if (await app.Records.ShareAsync(cancel).ConfigureAwait(false) is not { Ending: false } share) return;
        var catalog = services.GetRequiredService<AdoptionCatalog>();
        if (await catalog.GetAsync(appId, cancel).ConfigureAwait(false) is not { } adopted) return;
        var html = await catalog.ReadHtmlAsync(appId, cancel).ConfigureAwait(false);
        var asked = (await catalog.ListRevisionsAsync(appId, cancel).ConfigureAwait(false)).FirstOrDefault(r => r.InUse)?.Request;
        bool sent;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Put,
                new Uri(new Uri(share.Address), $"/__share/v1/apps/{share.Slug}/app?revision={adopted.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
                + (string.IsNullOrWhiteSpace(asked) ? "" : "&note=" + Uri.EscapeDataString(asked.Length > 200 ? asked[..200] : asked))));
            request.Headers.TryAddWithoutValidation(CompanyServer.OwnerHeader, share.OwnerKey);
            request.Headers.Add("X-Bohm-Request", "1");
            request.Content = new ByteArrayContent(html);
            using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(RemoteRecordStore.ClientName);
            using var answer = await client.SendAsync(request, cancel).ConfigureAwait(false);
            sent = answer.IsSuccessStatusCode;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancel.IsCancellationRequested)
        {
            sent = false;
        }

        await app.Records.SaveShareAsync(share with { Revision = sent ? adopted.Revision : share.Revision, RevisionUnsent = !sent }, cancel).ConfigureAwait(false);
    }

    private static async Task<JsonObject> ViewAsync(OpenApp app, AdoptionCatalog catalog, string appId, CompanyServerClient server, IHttpClientFactory clients,
        CancellationToken cancel, IServiceProvider? resend = null)
    {
        var connection = await server.ConnectionAsync(cancel).ConfigureAwait(false);
        if (resend is not null && await app.Records.ShareAsync(cancel).ConfigureAwait(false) is { RevisionUnsent: true })
            await SendRevisionAsync(resend, appId, cancel).ConfigureAwait(false);
        if (await app.Records.ShareAsync(cancel).ConfigureAwait(false) is { } share)
        {
            var viewing = new Dictionary<string, bool>(StringComparer.Ordinal);
            var reachable = true;
            try
            {
                if (await AsOwnerAsync(clients, share, HttpMethod.Get, "", null, cancel).ConfigureAwait(false) is { } told
                    && told["people"] is JsonArray people)
                    foreach (var person in people.OfType<JsonObject>())
                        viewing[(string)person["id"]!] = (bool?)person["viewing"] ?? false;
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancel.IsCancellationRequested)
            {
                // Out of reach: nobody is shown as looking.
                reachable = false;
            }

            return new JsonObject
            {
                ["state"] = "shared",
                ["address"] = share.Address,
                ["title"] = share.Title,
                ["ownerName"] = share.OwnerName,
                ["reachable"] = reachable,
                // As this computer last heard them: how many records ending it would bring back.
                ["records"] = app.Records.Mirror.Page().Changes.Count,
                ["revisionUnsent"] = share.RevisionUnsent,
                ["ending"] = share.Ending,
                ["people"] = new JsonArray(share.People.Select(p => (JsonNode)new JsonObject
                {
                    ["id"] = p.Id, ["name"] = p.Name, ["link"] = p.Link, ["viewing"] = viewing.GetValueOrDefault(p.Id),
                }).ToArray()),
            };
        }

        if (connection is null) return new JsonObject { ["state"] = "needs-server" };
        // An application that does not keep its records one by one is changed first — whether or not what it keeps is recognised,
        // and whether or not it kept them one by one before (a version gone back to). On the server its storage lasts only as long
        // as a page: anything it keeps there would be lost. What is recognised comes along as records; what is not — and the
        // stores the runtime does not read — is named, as staying here until the changed version carries it.
        var items = app.Storage.GetItems();
        var html = Encoding.UTF8.GetString(await catalog.ReadHtmlAsync(appId, cancel).ConfigureAwait(false));
        var stores = Bohm.Runtime.Adoption.PageCompatibility.OtherStores(html);
        var labels = new FieldLabels(await catalog.GetCollectionsAsync(appId, cancel).ConfigureAwait(false), html);
        if (!AdoptedAppServing.UsesRecords(Encoding.UTF8.GetBytes(html)) && (RecordLists.KeepsInStorage(html) || items.Count > 0))
        {
            var found = await RecordMigration.FindAsync(app.Records, items, cancel).ConfigureAwait(false);
            var lists = found.Lists;
            // Counted as they would be once it is changed — what goes up — and not as the lists stand: gone back to from a version
            // that kept records, it has what was done there too.
            var taken = await RecordMigration.TakenInAsync(app.Records, items, DateTimeOffset.UtcNow, cancel).ConfigureAwait(false);
            return new JsonObject
            {
                ["state"] = "needs-records", ["serverName"] = connection.ServerName, ["address"] = connection.Address,
                ["lists"] = new JsonArray([.. lists.Select(l => l.Database is null ? l.Key : l.Collection).Distinct(StringComparer.Ordinal).Select(k => (JsonNode)k)]),
                ["collections"] = Collections([.. taken.Live.GroupBy(r => r.Collection, StringComparer.Ordinal)
                    .Select(g => (g.Key, g.Count(), g.SelectMany(r => r.Value!.Select(f => f.Key))))], labels),
                ["merged"] = taken.Merged,
                ["unrecognized"] = new JsonArray([.. RecordLists.Unrecognized(items, [.. lists.Where(l => l.Database is null)]).Select(k => (JsonNode)k)]),
                ["stores"] = new JsonArray([.. stores.Where(k => k != PageCompatibility.IndexedDb || !found.Stores.ReadsAll).Select(k => (JsonNode)k)]),
            };
        }
        var kept = app.Records.HasLedger ? (await app.Records.LedgerAsync(cancel).ConfigureAwait(false)).List() : [];
        // Changed to keep records one by one, it carries what was kept in a shape not recognised — or in a store the runtime does not
        // read — itself, when it first opens: until then those records are still only on this computer, not shared yet. With none
        // carried, nothing says there were none: the person is told before anything goes up.
        var carrying = kept.Count == 0 && (RecordLists.Unrecognized(items, RecordLists.Find(items)).Count > 0 || stores.Count > 0);
        return new JsonObject
        {
            ["state"] = carrying ? "carrying" : "ready", ["serverName"] = connection.ServerName, ["address"] = connection.Address,
            // Not keeping records one by one, running script, and keeping nothing found: where it keeps things — if it does — was not
            // found. Said as such, never as no records.
            ["unseen"] = !AdoptedAppServing.UsesRecords(Encoding.UTF8.GetBytes(html)) && RecordLists.RunsScript(html),
            // What it could not carry was added to in the earlier version after it was carried: not among these records, it may be.
            ["behind"] = AdoptedAppServing.UsesRecords(Encoding.UTF8.GetBytes(html)) && await app.Records.UnreadAsync(cancel).ConfigureAwait(false) is { Behind: true },
            ["collections"] = Collections([.. kept.GroupBy(r => r.Collection, StringComparer.Ordinal)
                .Select(g => (g.Key, g.Count(), g.SelectMany(r => r.Value!.Select(f => f.Key))))], labels),
        };
    }

    /// <summary>
    /// What goes with the application: each collection, how many records, the fields they have (in first-seen order) and, beside them,
    /// the person's name for each (<see cref="FieldLabels"/> — the field's own name where none is found, and nothing for one only the application uses).
    /// </summary>
    private static JsonArray Collections(IReadOnlyList<(string Name, int Count, IEnumerable<string> Fields)> collections, FieldLabels labels) =>
        new([.. collections.Select(c =>
        {
            var fields = c.Fields.Where(f => !f.StartsWith('_')).Distinct(StringComparer.Ordinal).Take(8).ToList();
            return (JsonNode)new JsonObject
            {
                ["name"] = c.Name, ["count"] = c.Count,
                ["fields"] = new JsonArray([.. fields.Select(f => (JsonNode)f)]),
                ["labels"] = new JsonArray([.. fields.Select(f => labels.Of(c.Name, f) ?? (FieldLabels.IsBookkeeping(f) ? null : f)).OfType<string>().Select(l => (JsonNode)l)]),
            };
        })]);

    // As the application's owner, by its owner's key: no connection of this computer's is needed — a computer the application was
    // restored on is its owner as the one it was shared from.
    private static Task<JsonObject?> AsOwnerAsync(IHttpClientFactory clients, AppShare share, HttpMethod method, string path, JsonObject? body, CancellationToken cancel) =>
        SendAsync(clients, share.Address, (CompanyServer.OwnerHeader, share.OwnerKey), method, $"/__share/v1/apps/{share.Slug}{path}", body, cancel);

    private static async Task<JsonObject?> SendAsync(IHttpClientFactory clients, string address, (string Name, string Value) credential, HttpMethod method, string path, JsonObject? body, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(method, new Uri(new Uri(address), path));
        request.Headers.TryAddWithoutValidation(credential.Name, credential.Value);
        if (method != HttpMethod.Get) request.Headers.Add("X-Bohm-Request", "1");
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        // The person waits on a look: the short client, as for the connection itself. Sending an application and all its records
        // can take longer on a slow network, so writes get the records' client.
        using var client = clients.CreateClient(method == HttpMethod.Get ? CompanyServerClient.ClientName : RemoteRecordStore.ClientName);
        using var response = await client.SendAsync(request, cancel).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"The company server answered {(int)response.StatusCode}.", null, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
        return text.Length == 0 ? null : JsonNode.Parse(text) as JsonObject;
    }

    /// <summary>What the document calls itself, when it says (its <c>title</c> element).</summary>
    internal static string? TitleOf(byte[] html)
    {
        var text = Encoding.UTF8.GetString(html, 0, Math.Min(html.Length, 64 * 1024));
        var match = System.Text.RegularExpressions.Regex.Match(text, "<title[^>]*>(?<t>[^<]*)</title>", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var title = match.Success ? WebUtility.HtmlDecode(match.Groups["t"].Value).Trim() : "";
        return title.Length is > 0 and <= 200 ? title : null;
    }

    private static async Task WriteAsync(HttpResponse response, JsonObject json, CancellationToken cancel)
    {
        response.ContentType = "application/json; charset=utf-8";
        await response.WriteAsync(json.ToJsonString(), cancel).ConfigureAwait(false);
    }
}
