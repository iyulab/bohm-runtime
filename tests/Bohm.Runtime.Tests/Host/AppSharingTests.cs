using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Bohm.Runtime.Host;
using Bohm.Runtime.Host.Sharing;
using Bohm.Runtime.Sharing;
using Bohm.Runtime.Tests.Sharing;
using Microsoft.Extensions.DependencyInjection;

namespace Bohm.Runtime.Tests.Host;

/// <summary>
/// An application shared from a desktop on its company server, end to end over HTTP: the person who shares it keeps using it on
/// their computer, an invited colleague opens it from a link in a browser, and both write the same records.
/// </summary>
public sealed partial class AppSharingTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private const string RecordsApp = """
        <!doctype html><html><head><meta charset="utf-8"><title>대출 장부</title></head>
        <body><ul id="list"></ul><script>bohmRecords.subscribe("loans", function () {});</script></body></html>
        """;

    private const string ListApp = """
        <!doctype html><html><head><meta charset="utf-8"><title>대출 장부</title></head>
        <body><script>var loans = JSON.parse(localStorage.getItem("loans") || "[]");</script></body></html>
        """;

    private static Task<RunningHost> StartServerAsync() =>
        RunningHost.StartAsync(configure: o => o with
        {
            Server = new CompanyServerOptions { Port = 0, Address = IPAddress.Loopback, Name = "Test server", Time = TimeProvider.System },
        });

    private static HttpClient NetworkClient(RunningHost server) =>
        new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = new Uri($"http://127.0.0.1:{server.NetworkPort}/") };

    private static async Task<JsonElement> AdminAsync(RunningHost server)
    {
        var company = server.Services.GetRequiredService<CompanyServer>();
        using var network = NetworkClient(server);
        using var session = new HttpRequestMessage(HttpMethod.Post, "/__share/v1/admin/session") { Content = JsonContent.Create(new { token = company.AdminToken }) };
        session.Headers.Add("X-Bohm-Request", "1");
        using var opened = await network.SendAsync(session, Cancel);
        var cookie = opened.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        using var admin = new HttpRequestMessage(HttpMethod.Get, "/__share/v1/admin");
        admin.Headers.Add("Cookie", cookie);
        using var view = await network.SendAsync(admin, Cancel);
        return JsonDocument.Parse(await view.Content.ReadAsStringAsync(Cancel)).RootElement;
    }

    private static async Task ConnectAsync(RunningHost server, RunningHost desktop, string name)
    {
        var code = (await AdminAsync(server)).GetProperty("code").GetString();
        using var control = desktop.ControlClient();
        using var connected = await control.PostAsync("/__control/sharing/server",
            new StringContent(JsonSerializer.Serialize(new { connection = $"{code} http://127.0.0.1:{server.NetworkPort}", name }), Encoding.UTF8, "application/json"), Cancel);
        Assert.Equal(HttpStatusCode.OK, connected.StatusCode);
    }

    private static async Task<(HttpStatusCode Status, JsonObject Body)> ControlAsync(RunningHost desktop, HttpMethod method, string path, object? body = null)
    {
        using var control = desktop.ControlClient();
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await control.SendAsync(request, Cancel);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        return (response.StatusCode, text.Length == 0 ? [] : (JsonObject)JsonNode.Parse(text)!);
    }

    /// <summary>The page's records as the desktop gives them to its own page: read and write on the app's origin.</summary>
    private static async Task<JsonObject> DesktopRecordsAsync(RunningHost desktop, string appId, HttpMethod method, JsonObject? body = null, string query = "?since=0&wait=0")
    {
        using var client = desktop.ClientForApp(appId);
        using var request = new HttpRequestMessage(method, "/__bohm/records" + (method == HttpMethod.Get ? query : ""));
        request.Headers.Add("X-Bohm-Request", "1");
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request, Cancel);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (JsonObject)JsonNode.Parse(await response.Content.ReadAsStringAsync(Cancel))!;
    }

    private static JsonObject Write(string tab, long n, string id, long @base, string title, string who) => new()
    {
        ["tab"] = tab,
        ["ops"] = new JsonArray(new JsonObject { ["n"] = n, ["c"] = "loans", ["id"] = id, ["base"] = @base, ["v"] = new JsonObject { ["title"] = title, ["who"] = who } }),
    };

    [Fact]
    public async Task A_shared_application_opens_from_the_link_and_both_people_write_the_same_records()
    {
        await using var server = await StartServerAsync();
        await using var desktop = await RunningHost.StartAsync();
        await ConnectAsync(server, desktop, "박지민");
        var appId = await desktop.AdoptAsync(RecordsApp);

        // Before sharing, the records are kept on this computer.
        await DesktopRecordsAsync(desktop, appId, HttpMethod.Post, Write("t1", 1, "r1", 0, "데미안", "이영희"));
        Assert.Equal("ready", (string?)(await ControlAsync(desktop, HttpMethod.Get, $"/__control/apps/{appId}/sharing")).Body["state"]);

        var (sharedStatus, shared) = await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{appId}/sharing");
        Assert.Equal(HttpStatusCode.OK, sharedStatus);
        Assert.Equal("shared", (string?)shared["state"]);
        var (_, invited) = await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{appId}/sharing/people", new { name = "한현우" });
        var link = (string)invited["invited"]!["link"]!;
        var match = LinkShape().Match(link);
        Assert.True(match.Success, link);
        var (slug, key) = (match.Groups["slug"].Value, match.Groups["key"].Value);
        Assert.DoesNotContain("대출", link, StringComparison.Ordinal);

        // The colleague's browser: the wrapper names nothing, the key opens who they are and a one-time ticket.
        using var browser = NetworkClient(server);
        var wrapper = await browser.GetStringAsync($"/a/{slug}/", Cancel);
        Assert.DoesNotContain("대출", wrapper, StringComparison.Ordinal);
        using var me = new HttpRequestMessage(HttpMethod.Get, $"/__share/v1/apps/{slug}/me");
        me.Headers.Add("X-Bohm-Key", key);
        using var meAnswer = await browser.SendAsync(me, Cancel);
        var who = (JsonObject)JsonNode.Parse(await meAnswer.Content.ReadAsStringAsync(Cancel))!;
        Assert.Equal(("대출 장부", "박지민", "한현우"), ((string?)who["title"], (string?)who["inviter"], (string?)who["me"]));

        using var pageResponse = await browser.GetAsync($"/a/{slug}/app?t={who["ticket"]}", Cancel);
        Assert.Equal(HttpStatusCode.OK, pageResponse.StatusCode);
        Assert.Contains("sandbox allow-scripts", pageResponse.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        var page = await pageResponse.Content.ReadAsStringAsync(Cancel);
        Assert.Contains("\\uB370\\uBBF8\\uC548", page, StringComparison.Ordinal); // 데미안, the record the sharer had, given to the page
        using var again = await browser.GetAsync($"/a/{slug}/app?t={who["ticket"]}", Cancel);
        Assert.Equal(HttpStatusCode.Forbidden, again.StatusCode);

        // The colleague writes as a sandboxed page does: from the origin "null", with the key.
        using var colleagueWrite = new HttpRequestMessage(HttpMethod.Post, $"/__share/v1/apps/{slug}/records")
        {
            Content = new StringContent(Write("p1", 1, "r2", 0, "모모", "한현우").ToJsonString(), Encoding.UTF8, "application/json"),
        };
        colleagueWrite.Headers.Add("X-Bohm-Key", key);
        colleagueWrite.Headers.Add("X-Bohm-Request", "1");
        colleagueWrite.Headers.Add("Origin", "null");
        using var written = await browser.SendAsync(colleagueWrite, Cancel);
        Assert.Equal(HttpStatusCode.OK, written.StatusCode);
        Assert.Equal("null", written.Headers.GetValues("Access-Control-Allow-Origin").Single());

        // The sharer's own page, on their computer, now reads the server: both records, each with its author.
        var both = await DesktopRecordsAsync(desktop, appId, HttpMethod.Get);
        var byId = ((JsonArray)both["changes"]!).OfType<JsonObject>().ToDictionary(r => (string)r["id"]!, r => (string)r["by"]!);
        Assert.Equal("박지민", byId["r1"]);
        Assert.Equal("한현우", byId["r2"]);

        // And the sharer sees the colleague looking.
        var view = (await ControlAsync(desktop, HttpMethod.Get, $"/__control/apps/{appId}/sharing")).Body;
        Assert.True((bool)view["people"]![0]!["viewing"]!);
    }

    [Fact]
    public async Task A_key_that_was_not_given_opens_nothing_and_says_nothing()
    {
        await using var server = await StartServerAsync();
        await using var desktop = await RunningHost.StartAsync();
        await ConnectAsync(server, desktop, "박지민");
        var appId = await desktop.AdoptAsync(RecordsApp);
        await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{appId}/sharing");
        var link = (string)(await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{appId}/sharing/people", new { name = "한현우" })).Body["invited"]!["link"]!;
        var slug = LinkShape().Match(link).Groups["slug"].Value;

        using var browser = NetworkClient(server);
        foreach (var path in new[] { $"/__share/v1/apps/{slug}/me", "/__share/v1/apps/abcdefghjk/me", $"/__share/v1/apps/{slug}/records" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("X-Bohm-Key", "not-a-key-that-was-given");
            using var refused = await browser.SendAsync(request, Cancel);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Empty(await refused.Content.ReadAsStringAsync(Cancel));
        }

        using var noTicket = await browser.GetAsync($"/a/{slug}/app?t=made-up", Cancel);
        Assert.Equal(HttpStatusCode.Forbidden, noTicket.StatusCode);
    }

    [Fact]
    public async Task An_invitation_taken_back_reads_writes_and_opens_nothing_and_its_holder_is_told_why()
    {
        await using var server = await StartServerAsync();
        await using var desktop = await RunningHost.StartAsync();
        await ConnectAsync(server, desktop, "박지민");
        var appId = await desktop.AdoptAsync(RecordsApp);
        await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{appId}/sharing");
        var (_, invited) = await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{appId}/sharing/people", new { name = "한현우" });
        await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{appId}/sharing/people", new { name = "이영희" });
        var match = LinkShape().Match((string)invited["invited"]!["link"]!);
        var (slug, key, person) = (match.Groups["slug"].Value, match.Groups["key"].Value, (string)invited["invited"]!["id"]!);

        using var browser = NetworkClient(server);
        async Task<HttpResponseMessage> AsColleagueAsync(HttpMethod method, string path, JsonObject? body = null)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Add("X-Bohm-Key", key);
            request.Headers.Add("X-Bohm-Request", "1");
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            return await browser.SendAsync(request, Cancel);
        }

        using (var before = await AsColleagueAsync(HttpMethod.Get, $"/__share/v1/apps/{slug}/me")) Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        using var first = await AsColleagueAsync(HttpMethod.Get, $"/__share/v1/apps/{slug}/records?since=0&wait=0");
        var since = (long)JsonNode.Parse(await first.Content.ReadAsStringAsync(Cancel))!["seq"]!;
        // The open page is waiting for news when the invitation is taken back.
        var waiting = AsColleagueAsync(HttpMethod.Get, $"/__share/v1/apps/{slug}/records?since={since}&wait=20");
        await Task.Delay(300, Cancel);

        var (status, view) = await ControlAsync(desktop, HttpMethod.Delete, $"/__control/apps/{appId}/sharing/people/{person}");
        Assert.Equal(HttpStatusCode.OK, status);
        // What is added after that never reaches it: the waiting read ends there, refused, without news.
        await DesktopRecordsAsync(desktop, appId, HttpMethod.Post, Write("d1", 1, "r8", 0, "거둔 뒤", "박지민"));
        using (var ended = await waiting.WaitAsync(TimeSpan.FromSeconds(5), Cancel))
        {
            Assert.Equal(HttpStatusCode.Forbidden, ended.StatusCode);
            Assert.DoesNotContain("거둔 뒤", await ended.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        }
        Assert.Equal(["이영희"], ((JsonArray)view["people"]!).Select(p => (string?)p!["name"]));

        // The open page's next write and read, and the link opened again: refused, and the holder is told the invitation was taken back.
        foreach (var (method, path, body) in new[]
        {
            (HttpMethod.Post, $"/__share/v1/apps/{slug}/records", Write("p1", 1, "r9", 0, "모모", "한현우")),
            (HttpMethod.Get, $"/__share/v1/apps/{slug}/records?since=0&wait=0", null),
            (HttpMethod.Get, $"/__share/v1/apps/{slug}/me", null),
        })
        {
            using var refused = await AsColleagueAsync(method, path, body);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("revoked", (string?)JsonNode.Parse(await refused.Content.ReadAsStringAsync(Cancel))!["reason"]);
        }

        var records = await DesktopRecordsAsync(desktop, appId, HttpMethod.Get);
        Assert.DoesNotContain(((JsonArray)records["changes"]!).OfType<JsonObject>(), r => (string?)r["id"] == "r9");
        // Taking it back twice is no error on this computer: the person is already gone.
        Assert.Equal(HttpStatusCode.Conflict, (await ControlAsync(desktop, HttpMethod.Delete, $"/__control/apps/{appId}/sharing/people/{person}")).Status);
    }

    [Fact]
    public async Task A_new_revision_reaches_the_people_and_ending_brings_every_record_back_with_who_wrote_it()
    {
        await using var server = await StartServerAsync();
        await using var desktop = await RunningHost.StartAsync();
        await ConnectAsync(server, desktop, "박지민");
        var appId = await desktop.AdoptAsync(RecordsApp);
        await DesktopRecordsAsync(desktop, appId, HttpMethod.Post, Write("d0", 1, "r0", 0, "어린 왕자", "박지민"));
        await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{appId}/sharing");
        var (_, invited) = await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{appId}/sharing/people", new { name = "한현우" });
        var match = LinkShape().Match((string)invited["invited"]!["link"]!);
        var (slug, key) = (match.Groups["slug"].Value, match.Groups["key"].Value);

        using var browser = NetworkClient(server);
        async Task<(HttpStatusCode Status, JsonObject? Body, string Text)> AsColleagueAsync(HttpMethod method, string path, JsonObject? body = null)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Add("X-Bohm-Key", key);
            request.Headers.Add("X-Bohm-Request", "1");
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await browser.SendAsync(request, Cancel);
            var text = await response.Content.ReadAsStringAsync(Cancel);
            return (response.StatusCode, text.StartsWith('{') ? JsonNode.Parse(text) as JsonObject : null, text);
        }

        var before = (await AsColleagueAsync(HttpMethod.Get, $"/__share/v1/apps/{slug}/me")).Body!;

        // The owner changes the application: the server has the new revision, and the person's page learns of it.
        using (var revised = await desktop.ControlClient().PostAsync($"/__control/apps/{appId}/revisions",
            new ByteArrayContent(Encoding.UTF8.GetBytes(RecordsApp.Replace("</ul>", "</ul><p>반납일</p>", StringComparison.Ordinal))), Cancel))
            Assert.Equal(HttpStatusCode.Created, revised.StatusCode);
        var after = (await AsColleagueAsync(HttpMethod.Get, $"/__share/v1/apps/{slug}/me")).Body!;
        Assert.True((int)after["revision"]! > (int)before["revision"]!);
        Assert.Contains("반납일", (await AsColleagueAsync(HttpMethod.Get, $"/a/{slug}/app?t={(string)after["ticket"]!}")).Text, StringComparison.Ordinal);
        Assert.False((bool)(await ControlAsync(desktop, HttpMethod.Get, $"/__control/apps/{appId}/sharing")).Body["revisionUnsent"]!);

        // The person adds a record; then the owner ends sharing.
        Assert.Equal(HttpStatusCode.OK, (await AsColleagueAsync(HttpMethod.Post, $"/__share/v1/apps/{slug}/records", Write("p1", 1, "r1", 0, "총, 균, 쇠", "한현우"))).Status);
        var listed = Assert.Single((await AdminAsync(server)).GetProperty("apps").EnumerateArray());
        Assert.Equal(("박지민", 1), (listed.GetProperty("ownerName").GetString(), listed.GetProperty("invited").GetInt32()));
        var (status, ended) = await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{appId}/sharing/end");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty((await AdminAsync(server)).GetProperty("apps").EnumerateArray());
        Assert.Equal(2, (int)ended["took"]!);
        Assert.NotEqual("shared", (string?)ended["state"]);

        // Every record is on this computer again, with who wrote it — the application reads them here now.
        var records = ((JsonArray)(await DesktopRecordsAsync(desktop, appId, HttpMethod.Get))["changes"]!).OfType<JsonObject>().ToList();
        Assert.Equal(["어린 왕자", "총, 균, 쇠"], records.Select(r => (string?)r["v"]!["title"]));
        Assert.Equal(["박지민", "한현우"], records.Select(r => (string?)r["by"]));

        // The person's page can no longer write or read, and is told who ended it.
        foreach (var (method, path, body) in new[]
        {
            (HttpMethod.Post, $"/__share/v1/apps/{slug}/records", Write("p1", 2, "r2", 0, "모모", "한현우")),
            (HttpMethod.Get, $"/__share/v1/apps/{slug}/me", null),
        })
        {
            var refused = await AsColleagueAsync(method, path, body);
            Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
            Assert.Equal("ended", (string?)refused.Body!["reason"]);
            Assert.Equal("박지민", (string?)refused.Body["by"]);
        }

        // Shared again, each record still says who wrote it.
        Assert.Equal(HttpStatusCode.OK, (await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{appId}/sharing")).Status);
        var (_, again) = await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{appId}/sharing/people", new { name = "정하늘" });
        var second = LinkShape().Match((string)again["invited"]!["link"]!);
        using var read = new HttpRequestMessage(HttpMethod.Get, $"/__share/v1/apps/{second.Groups["slug"].Value}/records?since=0&wait=0");
        read.Headers.Add("X-Bohm-Key", second.Groups["key"].Value);
        read.Headers.Add("X-Bohm-Request", "1");
        using var answer = await browser.SendAsync(read, Cancel);
        var shared = ((JsonArray)JsonNode.Parse(await answer.Content.ReadAsStringAsync(Cancel))!["changes"]!).OfType<JsonObject>().ToList();
        Assert.Equal([("어린 왕자", "박지민"), ("총, 균, 쇠", "한현우")], shared.Select(r => ((string?)r["v"]!["title"], (string?)r["by"])));
    }

    [Fact]
    public async Task A_shared_application_is_not_changed_to_a_version_whose_entries_the_server_would_not_keep_until_sharing_ends()
    {
        await using var server = await StartServerAsync();
        await using var desktop = await RunningHost.StartAsync();
        await ConnectAsync(server, desktop, "박지민");
        using var control = desktop.ControlClient();
        async Task<(HttpStatusCode Status, string? Reason)> ChangeAsync(string id, string path, string? html = null)
        {
            using var answer = await control.PostAsync($"/__control/apps/{id}/{path}", html is null ? null : new ByteArrayContent(Encoding.UTF8.GetBytes(html)), Cancel);
            return (answer.StatusCode, (string?)(JsonNode.Parse(await answer.Content.ReadAsStringAsync(Cancel)) as JsonObject)?["reason"]);
        }

        var id = await desktop.AdoptAsync(ListApp);
        Assert.Equal(HttpStatusCode.Created, (await ChangeAsync(id, "revisions", RecordsApp)).Status);
        await DesktopRecordsAsync(desktop, id, HttpMethod.Post, Write("d0", 1, "r0", 0, "어린 왕자", "박지민"));
        Assert.Equal(HttpStatusCode.OK, (await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{id}/sharing")).Status);

        // Back one step, back by the history, a new version: each is refused with the reason, and the version in use stays.
        foreach (var (path, html) in new[] { ("revisions/revert", null), ("revisions/1/restore", null), ("revisions", ListApp + "<!-- new -->") })
            Assert.Equal((HttpStatusCode.Conflict, "shared-needs-records"), await ChangeAsync(id, path, html));
        using (var app = desktop.ClientForApp(id))
            Assert.Contains("bohmRecords.subscribe", await app.GetStringAsync(new Uri("/", UriKind.Relative), Cancel), StringComparison.Ordinal);

        // One that keeps its records one by one is taken in as before; the same bytes again are still only «not a new version».
        Assert.Equal(HttpStatusCode.Created, (await ChangeAsync(id, "revisions", RecordsApp + "<!-- new -->")).Status);
        Assert.Equal((HttpStatusCode.Conflict, "conflict"), await ChangeAsync(id, "revisions", RecordsApp + "<!-- new -->"));

        // Sharing ended, the records are here again and the earlier version can be gone back to.
        Assert.Equal(HttpStatusCode.OK, (await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{id}/sharing/end")).Status);
        Assert.Equal(HttpStatusCode.Created, (await ChangeAsync(id, "revisions/1/restore")).Status);

        // A page that keeps nothing is shared without records: another such page may follow it, one that keeps things in storage may not.
        const string Plain = "<!doctype html><title>계산기</title><p>1 + 1</p>";
        var plain = await desktop.AdoptAsync(Plain);
        Assert.Equal(HttpStatusCode.OK, (await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{plain}/sharing")).Status);
        Assert.Equal(HttpStatusCode.Created, (await ChangeAsync(plain, "revisions", Plain + "<p>2</p>")).Status);
        Assert.Equal((HttpStatusCode.Conflict, "shared-needs-records"), await ChangeAsync(plain, "revisions", ListApp));
    }

    [Fact]
    public async Task Ending_while_the_server_is_out_of_reach_changes_nothing_and_asking_again_goes_on()
    {
        var server = await StartServerAsync();
        await using var desktop = await RunningHost.StartAsync();
        await ConnectAsync(server, desktop, "박지민");
        var appId = await desktop.AdoptAsync(RecordsApp);
        await DesktopRecordsAsync(desktop, appId, HttpMethod.Post, Write("d0", 1, "r0", 0, "어린 왕자", "박지민"));
        await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{appId}/sharing");
        await DesktopRecordsAsync(desktop, appId, HttpMethod.Get);
        await server.DisposeAsync();

        var (status, _) = await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{appId}/sharing/end");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        var view = (await ControlAsync(desktop, HttpMethod.Get, $"/__control/apps/{appId}/sharing")).Body;
        Assert.Equal("shared", (string?)view["state"]);
        Assert.True((bool)view["ending"]!);
    }

    [Fact]
    public async Task A_shared_application_restored_on_another_computer_is_its_owners_there_with_the_records_on_the_server()
    {
        await using var server = await StartServerAsync();
        var place = Directory.CreateTempSubdirectory("bohm-backups-").FullName;
        string appId, slug, key;
        await using (var desktop = await RunningHost.StartAsync())
        {
            await ConnectAsync(server, desktop, "박지민");
            appId = await desktop.AdoptAsync(RecordsApp);
            await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{appId}/sharing");
            var (_, invited) = await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{appId}/sharing/people", new { name = "한현우" });
            var match = LinkShape().Match((string)invited["invited"]!["link"]!);
            (slug, key) = (match.Groups["slug"].Value, match.Groups["key"].Value);
            await DesktopRecordsAsync(desktop, appId, HttpMethod.Post, Write("d1", 1, "r1", 0, "어린 왕자", "박지민"));
            using var made = await desktop.ControlClient().PostAsync("/__control/backup", JsonContent.Create(new { to = place }), Cancel);
            HttpAssert.Status(HttpStatusCode.OK, made);
            // The copy says the application is shared and its records are on the server, not counted as the copy's.
            var summary = JsonNode.Parse(await made.Content.ReadAsStringAsync(Cancel))!;
            Assert.Equal((1, 0, 1), ((int)summary["apps"]!, (int)summary["records"]!, (int)summary["shared"]!));
        }

        // The colleague goes on adding while the person moves to a new computer.
        using var browser = NetworkClient(server);
        using (var add = new HttpRequestMessage(HttpMethod.Post, $"/__share/v1/apps/{slug}/records") { Content = new StringContent(Write("p1", 1, "r2", 0, "모모", "한현우").ToJsonString(), Encoding.UTF8, "application/json") })
        {
            add.Headers.Add("X-Bohm-Key", key);
            add.Headers.Add("X-Bohm-Request", "1");
            HttpAssert.Status(HttpStatusCode.OK, await browser.SendAsync(add, Cancel));
        }

        var copy = Directory.EnumerateDirectories(place).Single();
        var fresh = Directory.CreateTempSubdirectory("bohm-fresh-").FullName;
        foreach (var file in Directory.EnumerateFiles(copy, "*", SearchOption.AllDirectories).Where(f => Path.GetFileName(f) != "backup.json"))
        {
            var into = Path.Combine(fresh, Path.GetRelativePath(copy, file));
            Directory.CreateDirectory(Path.GetDirectoryName(into)!);
            File.Copy(file, into);
        }

        // Not connected to the server again yet: the application is shared, its records are the server's (the colleague's too, written
        // as theirs), what the person adds is theirs, and the people and their links are the person's to manage.
        await using var restored = await RunningHost.StartAsync(fresh);
        var records = await DesktopRecordsAsync(restored, appId, HttpMethod.Get);
        Assert.Equal(["어린 왕자", "모모"], ((JsonArray)records["changes"]!).Select(r => (string?)r!["v"]!["title"]));
        Assert.Equal("한현우", (string?)records["changes"]![1]!["by"]);
        var added = await DesktopRecordsAsync(restored, appId, HttpMethod.Post, Write("d2", 1, "r3", 0, "데미안", "박지민"));
        Assert.Empty((JsonArray)added["conflicts"]!);
        var (status, view) = await ControlAsync(restored, HttpMethod.Get, $"/__control/apps/{appId}/sharing");
        Assert.Equal(("shared", "한현우"), ((string?)view["state"], (string?)view["people"]![0]!["name"]));
        var (_, more) = await ControlAsync(restored, HttpMethod.Post, $"/__control/apps/{appId}/sharing/people", new { name = "이영희" });
        Assert.Equal(["한현우", "이영희"], ((JsonArray)more["people"]!).Select(p => (string?)p!["name"]));
    }

    [Fact]
    public async Task A_shared_application_opened_while_its_server_is_out_of_reach_starts_from_what_was_last_heard_from_it()
    {
        var server = await StartServerAsync();
        await using var desktop = await RunningHost.StartAsync();
        await ConnectAsync(server, desktop, "박지민");
        var appId = await desktop.AdoptAsync(RecordsApp);
        await DesktopRecordsAsync(desktop, appId, HttpMethod.Post, Write("d0", 1, "r0", 0, "Before sharing", "박지민"));
        await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{appId}/sharing");
        var shared = await DesktopRecordsAsync(desktop, appId, HttpMethod.Get);
        var rev = (long)shared["changes"]![0]!["rev"]!;
        await DesktopRecordsAsync(desktop, appId, HttpMethod.Post, Write("d1", 1, "r0", rev, "Changed on the server", "박지민"));
        await DesktopRecordsAsync(desktop, appId, HttpMethod.Post, Write("d1", 2, "r1", 0, "Added on the server", "박지민"));
        await DesktopRecordsAsync(desktop, appId, HttpMethod.Get);
        await server.DisposeAsync();

        // The page opens with the records as last heard — not the copy this computer had before it was shared.
        var page = await desktop.ClientForApp(appId).GetStringAsync("/", Cancel);
        Assert.Contains("Changed on the server", page, StringComparison.Ordinal);
        Assert.Contains("Added on the server", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Before sharing", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_copy_of_a_shared_application_sent_or_exported_does_not_carry_its_owners_key()
    {
        await using var server = await StartServerAsync();
        await using var desktop = await RunningHost.StartAsync();
        await ConnectAsync(server, desktop, "박지민");
        var appId = await desktop.AdoptAsync(RecordsApp);
        await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{appId}/sharing");
        var exported = Path.Combine(Directory.CreateTempSubdirectory("bohm-export-").FullName, "app");
        await desktop.Catalog.ExportAsync(appId, exported, null, withData: true, Cancel);
        Assert.True(Directory.Exists(exported));
        Assert.False(File.Exists(Path.Combine(exported, "sharing.json")));
    }

    // What goes with it is told in the person's words: the label the page puts on the control that writes a field — not the
    // field's own name — «book · person · day» where the page says «책 제목 · 빌린 사람 · 빌린 날».
    [Fact]
    public async Task The_fields_that_go_with_it_are_named_as_the_page_labels_them()
    {
        await using var server = await StartServerAsync();
        await using var desktop = await RunningHost.StartAsync();
        await ConnectAsync(server, desktop, "박지민");
        var appId = await desktop.AdoptAsync("""
            <!doctype html><html><head><meta charset="utf-8"><title>대출 장부</title></head><body>
            <label for="bookInput">책 제목</label><input id="bookInput">
            <label>빌린 사람: <input name="person"></label>
            <input id="day" type="date" aria-label="빌린 날">
            <input id="extra" placeholder="메모">
            <script>var loans = JSON.parse(localStorage.getItem("loans") || "[]");</script></body></html>
            """);
        var page = await desktop.LoadAsync(appId);
        using (await desktop.PostStorageAsync(appId, page,
            """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"loans","value":"[{\"book\":\"어린 왕자\",\"person\":\"김\",\"day\":\"12-01\",\"code\":\"A1\",\"id\":7,\"createdAt\":\"2026-12-01\"}]"}]}""")) { }

        var view = (await ControlAsync(desktop, HttpMethod.Get, $"/__control/apps/{appId}/sharing")).Body;
        var collection = view["collections"]![0]!;
        Assert.Equal(["book", "person", "day", "code", "id", "createdAt"], ((JsonArray)collection["fields"]!).Select(f => (string?)f));
        Assert.Equal(["책 제목", "빌린 사람", "빌린 날", "code"], ((JsonArray)collection["labels"]!).Select(f => (string?)f));

        // No label on the control: the header of the column its script draws it in.
        var table = await desktop.AdoptAsync("""
            <!doctype html><html><head><meta charset="utf-8"><title>비품</title></head><body>
            <input id="item" placeholder="비품"><input id="day" type="date">
            <table><thead><tr><th>비품</th><th>빌린 날</th><th></th></tr></thead><tbody id="rows"></tbody></table>
            <script>var rent = JSON.parse(localStorage.getItem("rent") || "[]");
            rows.innerHTML = rent.map(l => '<tr><td>' + esc(l.item) + '</td><td>' + esc(l.day) + '</td><td><button>x</button></td></tr>').join('');</script></body></html>
            """);
        page = await desktop.LoadAsync(table);
        using (await desktop.PostStorageAsync(table, page,
            """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"rent","value":"[{\"item\":\"노트북\",\"day\":\"12-01\"}]"}]}""")) { }
        var rent = (await ControlAsync(desktop, HttpMethod.Get, $"/__control/apps/{table}/sharing")).Body["collections"]![0]!;
        Assert.Equal(["비품", "빌린 날"], ((JsonArray)rent["labels"]!).Select(f => (string?)f));
    }

    [Fact]
    public async Task An_application_that_keeps_a_list_whole_is_not_shared_until_it_keeps_records_and_then_its_list_comes_in()
    {
        await using var server = await StartServerAsync();
        await using var desktop = await RunningHost.StartAsync();
        await ConnectAsync(server, desktop, "박지민");
        var appId = await desktop.AdoptAsync(ListApp);
        var page = await desktop.LoadAsync(appId);
        using (await desktop.PostStorageAsync(appId, page,
            """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"loans","value":"[{\"title\":\"어린 왕자\"},{\"title\":\"코스모스\"}]"}]}""")) { }

        var (status, needs) = await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{appId}/sharing");
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("needs-records", (string?)needs["state"]);
        Assert.Equal("loans", (string?)needs["lists"]![0]);

        // The version that keeps them record by record is taken in: the list comes in as records, the key stays.
        using var control = desktop.ControlClient();
        using var revised = await control.PostAsync($"/__control/apps/{appId}/revisions", new ByteArrayContent(Encoding.UTF8.GetBytes(RecordsApp)), Cancel);
        Assert.Equal(HttpStatusCode.Created, revised.StatusCode);
        var records = await DesktopRecordsAsync(desktop, appId, HttpMethod.Get);
        Assert.Equal(["어린 왕자", "코스모스"], ((JsonArray)records["changes"]!).Select(r => (string?)r!["v"]!["title"]));
        Assert.Equal("ready", (string?)(await ControlAsync(desktop, HttpMethod.Get, $"/__control/apps/{appId}/sharing")).Body["state"]);
    }

    [Fact]
    public async Task An_application_that_keeps_things_in_storage_in_a_shape_not_recognised_is_still_changed_first_and_told_what_stays()
    {
        await using var server = await StartServerAsync();
        await using var desktop = await RunningHost.StartAsync();
        await ConnectAsync(server, desktop, "박지민");

        // Records kept one key each: not recognised as a list, so named as staying — and the application is changed before it goes.
        var perKey = await desktop.AdoptAsync(ListApp);
        var page = await desktop.LoadAsync(perKey);
        using (await desktop.PostStorageAsync(perKey, page,
            """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"rental:a","value":"{\"item\":\"모니터\"}"},{"seq":2,"op":"set","key":"rental:b","value":"{\"item\":\"의자\"}"},{"seq":3,"op":"set","key":"theme","value":"dark"}]}""")) { }
        var (status, needs) = await ControlAsync(desktop, HttpMethod.Post, $"/__control/apps/{perKey}/sharing");
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("needs-records", (string?)needs["state"]);
        Assert.Empty((JsonArray)needs["lists"]!);
        Assert.Equal(["rental:a", "rental:b"], ((JsonArray)needs["unrecognized"]!).Select(k => (string?)k));

        // Changed to keep records, it carries those itself when it opens: until something comes in, it is said to be carrying.
        using (var revised = await desktop.ControlClient().PostAsync($"/__control/apps/{perKey}/revisions", new ByteArrayContent(Encoding.UTF8.GetBytes(RecordsApp)), Cancel))
            Assert.Equal(HttpStatusCode.Created, revised.StatusCode);
        Assert.Equal("carrying", (string?)(await ControlAsync(desktop, HttpMethod.Get, $"/__control/apps/{perKey}/sharing")).Body["state"]);
        await DesktopRecordsAsync(desktop, perKey, HttpMethod.Post, Write("d0", 1, "r0", 0, "모니터", "박지민"));
        Assert.Equal("ready", (string?)(await ControlAsync(desktop, HttpMethod.Get, $"/__control/apps/{perKey}/sharing")).Body["state"]);

        // Nothing stored yet, but it writes storage: what people add there would not last on the server — changed first too.
        var empty = await desktop.AdoptAsync(ListApp);
        Assert.Equal("needs-records", (string?)(await ControlAsync(desktop, HttpMethod.Get, $"/__control/apps/{empty}/sharing")).Body["state"]);

        // Keeping nothing at all: nothing to change.
        var plain = await desktop.AdoptAsync("<!doctype html><title>계산기</title><p>1 + 1</p>");
        Assert.Equal("ready", (string?)(await ControlAsync(desktop, HttpMethod.Get, $"/__control/apps/{plain}/sharing")).Body["state"]);
    }

    [Fact]
    public async Task Records_kept_as_text_or_in_a_store_the_runtime_does_not_read_are_never_shared_as_none_without_saying_so()
    {
        await using var server = await StartServerAsync();
        await using var desktop = await RunningHost.StartAsync();
        await ConnectAsync(server, desktop, "박지민");
        async Task<JsonObject> SharingAsync(string id) => (await ControlAsync(desktop, HttpMethod.Get, $"/__control/apps/{id}/sharing")).Body;
        async Task ReviseAsync(string id, string html)
        {
            using var revised = await desktop.ControlClient().PostAsync($"/__control/apps/{id}/revisions", new ByteArrayContent(Encoding.UTF8.GetBytes(html)), Cancel);
            Assert.Equal(HttpStatusCode.Created, revised.StatusCode);
        }

        // Records written as lines of text: named as not recognised, and the changed version is carrying them until some come in.
        var text = await desktop.AdoptAsync(ListApp);
        var page = await desktop.LoadAsync(text);
        using (await desktop.PostStorageAsync(text, page,
            """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"ledgerText","value":"노트북\t김\t12-01\n모니터\t이\t12-02"},{"seq":2,"op":"set","key":"theme","value":"dark"}]}""")) { }
        var needs = await SharingAsync(text);
        Assert.Equal("needs-records", (string?)needs["state"]);
        Assert.Equal(["ledgerText"], ((JsonArray)needs["unrecognized"]!).Select(k => (string?)k));
        await ReviseAsync(text, RecordsApp);
        Assert.Equal("carrying", (string?)(await SharingAsync(text))["state"]);

        // IndexedDB — however it is reached: an alias, a storage library loaded by name — or cookies, or session storage written as a
        // property: nothing the runtime reads. Changed first, the store named, and the changed version that still reads it is carrying
        // until records come in.
        foreach (var (store, code) in new[]
        {
            ("indexeddb", "indexedDB.open('loans', 1);"),
            ("indexeddb", "const s = window.indexedDB; s.open('loans', 1);"),
            ("indexeddb", "</script><script src=\"https://cdn.example/localforage.min.js\"></script><script>localforage.setItem('loans', rows);"),
            ("cookies", "document.cookie = 'loans=' + rows;"),
            ("session-storage", "sessionStorage.draft = rows;"),
        })
        {
            var id = await desktop.AdoptAsync($"<!doctype html><title>우산 대여</title><script>{code}</script>");
            needs = await SharingAsync(id);
            Assert.Equal("needs-records", (string?)needs["state"]);
            Assert.Equal([store], ((JsonArray)needs["stores"]!).Select(k => (string?)k));
            await ReviseAsync(id, RecordsApp.Replace("</script>", code + "</script>", StringComparison.Ordinal));
            Assert.Equal("carrying", (string?)(await SharingAsync(id))["state"]);
        }

        // Web Storage reached by a built name: changed first too.
        var built = await desktop.AdoptAsync("<!doctype html><title>장부</title><script>const box = window['local' + 'Storage'];</script>");
        Assert.Equal("needs-records", (string?)(await SharingAsync(built))["state"]);

        // Script, and nowhere it keeps things found: ready, but said as not found — never as holding no records.
        var calc = await desktop.AdoptAsync("<!doctype html><title>계산기</title><script>document.title = String(1 + 1);</script>");
        var ready = await SharingAsync(calc);
        Assert.Equal("ready", (string?)ready["state"]);
        Assert.True((bool?)ready["unseen"]);
        var plain = await desktop.AdoptAsync("<!doctype html><title>안내</title><p>1 + 1</p>");
        Assert.False((bool?)(await SharingAsync(plain))["unseen"]);

        // Changed while it kept nothing, gone back to the earlier code, and records added there: changed first again — not shared as
        // it stands — and the empty ledger the first change left takes them in.
        var back = await desktop.AdoptAsync(ListApp);
        await ReviseAsync(back, RecordsApp);
        using (var restored = await desktop.ControlClient().PostAsync($"/__control/apps/{back}/revisions/1/restore", null, Cancel))
            Assert.Equal(HttpStatusCode.Created, restored.StatusCode);
        page = await desktop.LoadAsync(back);
        using (await desktop.PostStorageAsync(back, page,
            """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"loans","value":"[{\"title\":\"어린 왕자\"},{\"title\":\"코스모스\"}]"}]}""")) { }
        Assert.Equal("needs-records", (string?)(await SharingAsync(back))["state"]);
        await ReviseAsync(back, RecordsApp);
        var records = await DesktopRecordsAsync(desktop, back, HttpMethod.Get);
        Assert.Equal(["어린 왕자", "코스모스"], ((JsonArray)records["changes"]!).Select(r => (string?)r!["v"]!["title"]));
        Assert.Equal("ready", (string?)(await SharingAsync(back))["state"]);

        // Every record deleted, then gone back and changed again: the earlier version's list, still in its keys, does not come back.
        var ops = new JsonArray([.. ((JsonArray)records["changes"]!).Select((r, i) => (JsonNode)new JsonObject
            { ["n"] = i + 1, ["c"] = (string?)r!["c"], ["id"] = (string?)r["id"], ["base"] = (long)r["rev"]!, ["v"] = null })]);
        await DesktopRecordsAsync(desktop, back, HttpMethod.Post, new JsonObject { ["tab"] = "del", ["ops"] = ops });
        using (var restored = await desktop.ControlClient().PostAsync($"/__control/apps/{back}/revisions/1/restore", null, Cancel))
            Assert.Equal(HttpStatusCode.Created, restored.StatusCode);
        await ReviseAsync(back, RecordsApp);
        var left = (JsonArray)(await DesktopRecordsAsync(desktop, back, HttpMethod.Get))["changes"]!;
        Assert.DoesNotContain(left, r => r!["v"] is JsonObject);

        // Changed with three records, gone back, one more added there, changed again: four records, each once — and changing it
        // once more brings none in twice — the earlier copy's items must not come in again on every change.
        var again = await desktop.AdoptAsync(ListApp);
        page = await desktop.LoadAsync(again);
        using (await desktop.PostStorageAsync(again, page,
            """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"loans","value":"[{\"title\":\"노트북\"},{\"title\":\"모니터\"},{\"title\":\"키보드\"}]"}]}""")) { }
        await ReviseAsync(again, RecordsApp);
        // The version that keeps records is not given the list it was carried from — its own code cannot carry it again.
        Assert.DoesNotContain("loans", (await desktop.LoadAsync(again)).Items, StringComparison.Ordinal);
        using (var restored = await desktop.ControlClient().PostAsync($"/__control/apps/{again}/revisions/1/restore", null, Cancel))
            Assert.Equal(HttpStatusCode.Created, restored.StatusCode);
        page = await desktop.LoadAsync(again);
        Assert.Contains("loans", page.Items, StringComparison.Ordinal);   // the earlier version finds its list where it left it
        using (await desktop.PostStorageAsync(again, page,
            """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"loans","value":"[{\"title\":\"노트북\"},{\"title\":\"모니터\"},{\"title\":\"키보드\"},{\"title\":\"마우스\"}]"}]}""")) { }
        await ReviseAsync(again, RecordsApp);
        await ReviseAsync(again, RecordsApp.Replace("</script>", "/* once more */</script>", StringComparison.Ordinal));
        var titles = ((JsonArray)(await DesktopRecordsAsync(desktop, again, HttpMethod.Get))["changes"]!)
            .Where(r => r!["v"] is JsonObject).Select(r => (string?)r!["v"]!["title"]).Order(StringComparer.Ordinal);
        Assert.Equal(["노트북", "마우스", "모니터", "키보드"], titles);
    }

    [Fact]
    public async Task What_is_changed_or_deleted_in_a_list_after_going_back_is_so_in_the_records_and_the_number_said_is_the_number_kept()
    {
        await using var server = await StartServerAsync();
        await using var desktop = await RunningHost.StartAsync();
        await ConnectAsync(server, desktop, "박지민");
        var id = await desktop.AdoptAsync(ListApp);
        async Task PostAsync(string path, string? html)
        {
            using var done = await desktop.ControlClient().PostAsync($"/__control/apps/{id}/{path}", html is null ? null : new ByteArrayContent(Encoding.UTF8.GetBytes(html)), Cancel);
            Assert.Equal(HttpStatusCode.Created, done.StatusCode);
        }
        async Task KeepAsync(params string[] titles)
        {
            var value = new JsonArray([.. titles.Select(t => (JsonNode)new JsonObject { ["title"] = t, ["to"] = "김", ["back"] = false })]).ToJsonString();
            var ops = new JsonObject { ["tab"] = "TAB", ["ops"] = new JsonArray(new JsonObject { ["seq"] = 1, ["op"] = "set", ["key"] = "loans", ["value"] = value }) };
            using var done = await desktop.PostStorageAsync(id, await desktop.LoadAsync(id), ops.ToJsonString());
            Assert.True(done.IsSuccessStatusCode);
        }
        async Task<(int Count, bool Merged)> SaidAsync()
        {
            var view = (await ControlAsync(desktop, HttpMethod.Get, $"/__control/apps/{id}/sharing")).Body;
            Assert.Equal("needs-records", (string?)view["state"]);
            return (((JsonArray)view["collections"]!).Sum(c => (int)c!["count"]!), (bool)view["merged"]!);
        }
        async Task<List<JsonNode>> LiveAsync() => [.. ((JsonArray)(await DesktopRecordsAsync(desktop, id, HttpMethod.Get))["changes"]!).Where(r => r!["v"] is JsonObject).Select(r => r!)];
        async Task<List<string>> TitlesAsync() => [.. (await LiveAsync()).OrderBy(r => (long)r["created"]!).Select(r => (string)r["v"]!["title"]!)];

        await KeepAsync("노트북", "모니터", "키보드");
        Assert.Equal((3, false), await SaidAsync());
        await PostAsync("revisions", RecordsApp);

        await PostAsync("revisions/1/restore", null);
        await KeepAsync("노트북", "모니터 27인치");
        Assert.Equal((2, false), await SaidAsync());
        await PostAsync("revisions", RecordsApp + "<!-- 2 -->");
        Assert.Equal(["노트북", "모니터 27인치"], await TitlesAsync());

        // The version that keeps records writes over the list's key: what is then missing there was not deleted by anyone.
        using (await desktop.PostStorageAsync(id, await desktop.LoadAsync(id), """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"loans","value":"[]"}]}""")) { }
        await PostAsync("revisions/1/restore", null);
        Assert.Equal((2, true), await SaidAsync());
        await KeepAsync("마우스");
        Assert.Equal((3, true), await SaidAsync());
        await PostAsync("revisions", RecordsApp + "<!-- 3 -->");
        Assert.Equal(["노트북", "모니터 27인치", "마우스"], await TitlesAsync());
    }

    private static string Mirror(string records, string more = "") =>
        $$"""{"databases":[{"name":"desk","version":1,"stores":[{"name":"keys","keyPath":"id","autoIncrement":true,"indexes":[],"records":[{{records}}]}{{more}}]}]}""";

    [Fact]
    public async Task Records_kept_in_IndexedDB_come_in_and_what_the_earlier_version_adds_or_changes_after_going_back_comes_in_too()
    {
        await using var server = await StartServerAsync();
        await using var desktop = await RunningHost.StartAsync();
        await ConnectAsync(server, desktop, "박지민");
        const string earlier = "<!doctype html><title>열쇠 대장</title><script>indexedDB.open('desk', 1);</script>";
        var changed = RecordsApp.Replace("</script>", "indexedDB.open('desk', 1);</script>", StringComparison.Ordinal);
        var id = await desktop.AdoptAsync(earlier);
        async Task<JsonObject> SharingAsync() => (await ControlAsync(desktop, HttpMethod.Get, $"/__control/apps/{id}/sharing")).Body;
        async Task PostAsync(string path, string? html)
        {
            using var done = await desktop.ControlClient().PostAsync($"/__control/apps/{id}/{path}", html is null ? null : new ByteArrayContent(Encoding.UTF8.GetBytes(html)), Cancel);
            Assert.Equal(HttpStatusCode.Created, done.StatusCode);
        }
        async Task MirrorAsync(string mirror)
        {
            using var app = desktop.ClientForApp(id);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/__bohm/stores") { Content = new StringContent(mirror, Encoding.UTF8, "application/json") };
            request.Headers.Add("X-Bohm-Request", "1");
            using var kept = await app.SendAsync(request, Cancel);
            Assert.Equal(HttpStatusCode.NoContent, kept.StatusCode);
        }
        async Task<List<string>> NamesAsync() => [.. ((JsonArray)(await DesktopRecordsAsync(desktop, id, HttpMethod.Get))["changes"]!)
            .Where(r => r!["v"] is JsonObject).Select(r => (string)r!["v"]!["who"]!).Order(StringComparer.Ordinal)];

        const string one = """[1,{"id":1,"who":"A","at":{"$b":"d","v":"2026-12-07T09:00:00.000Z"}}]""";
        const string two = """[2,{"id":2,"who":"B"}]""";
        await MirrorAsync(Mirror(one + "," + two));
        var needs = await SharingAsync();
        Assert.Equal("needs-records", (string?)needs["state"]);
        Assert.Empty((JsonArray)needs["stores"]!);
        Assert.Equal(("keys", 2), ((string?)needs["collections"]![0]!["name"], (int)needs["collections"]![0]!["count"]!));

        // A preview of the change starts with them, and says in which collections.
        using (var preview = await desktop.ControlClient().PostAsync($"/__control/apps/{id}/previews", new ByteArrayContent(Encoding.UTF8.GetBytes(changed)), Cancel))
        {
            var token = (string)JsonNode.Parse(await preview.Content.ReadAsStringAsync(Cancel))!["token"]!;
            Assert.Equal("[\"keys\"]", await desktop.ControlClient().GetStringAsync(new Uri($"/__control/apps/{id}/previews/{token}/collections", UriKind.Relative), Cancel));
        }

        // In at once, before the page opens; the page is given a database of its own in the place of the one they came from.
        await PostAsync("revisions", changed);
        Assert.Equal(["A", "B"], await NamesAsync());
        Assert.Equal("2026-12-07T09:00:00.000Z", (string?)(await DesktopRecordsAsync(desktop, id, HttpMethod.Get))["changes"]![0]!["v"]!["at"]);
        using (var app = desktop.ClientForApp(id))
            Assert.Contains("\"asideStores\":[\"desk\"]", await app.GetStringAsync(new Uri("/", UriKind.Relative), Cancel), StringComparison.Ordinal);

        // Gone back: the earlier version has its own database. One added there, one changed there — then changed again.
        await PostAsync("revisions/1/restore", null);
        using (var app = desktop.ClientForApp(id))
            Assert.DoesNotContain("\"asideStores\":[", await app.GetStringAsync(new Uri("/", UriKind.Relative), Cancel), StringComparison.Ordinal);
        await MirrorAsync(Mirror(one + "," + """[2,{"id":2,"who":"B2"}],[3,{"id":3,"who":"C"}]"""));
        await PostAsync("revisions", changed + "<!-- again -->");
        Assert.Equal(["A", "B2", "C"], await NamesAsync());
        Assert.Equal("ready", (string?)(await SharingAsync())["state"]);

        // A record changed here stays as it is when the earlier version changed it too: both are there. Going forward by the history carries as well.
        var second = ((JsonArray)(await DesktopRecordsAsync(desktop, id, HttpMethod.Get))["changes"]!).Single(r => (string?)r!["id"] == "2")!;
        await DesktopRecordsAsync(desktop, id, HttpMethod.Post, new JsonObject { ["tab"] = "d9", ["ops"] = new JsonArray(new JsonObject
            { ["n"] = 1, ["c"] = "keys", ["id"] = "2", ["base"] = (long)second["rev"]!, ["v"] = new JsonObject { ["id"] = 2, ["who"] = "B-here" } }) });
        await PostAsync("revisions/1/restore", null);
        await MirrorAsync(Mirror(one + "," + """[2,{"id":2,"who":"B-there"}],[3,{"id":3,"who":"C"}],[4,{"id":4,"who":"D"}]"""));
        await PostAsync("revisions/2/restore", null);
        Assert.Equal(["A", "B-here", "B-there", "C", "D"], await NamesAsync());

        // Deleted there: deleted here, one or all — and the number said before is the number there is after.
        await PostAsync("revisions/1/restore", null);
        await MirrorAsync(Mirror(one + "," + """[4,{"id":4,"who":"D"}]"""));
        needs = await SharingAsync();
        Assert.Equal((3, true), ((int)needs["collections"]![0]!["count"]!, (bool)needs["merged"]!));   // B-here is not in the earlier version
        await PostAsync("revisions", changed + "<!-- deleted -->");
        Assert.Equal(["A", "B-here", "D"], await NamesAsync());
        await PostAsync("revisions/1/restore", null);
        await MirrorAsync(Mirror(""));
        await PostAsync("revisions", changed + "<!-- emptied -->");
        Assert.Equal(["B-here"], await NamesAsync());
    }

    [Fact]
    public async Task What_is_not_read_as_records_and_changed_after_it_was_carried_is_said_before_sharing()
    {
        await using var server = await StartServerAsync();
        await using var desktop = await RunningHost.StartAsync();
        await ConnectAsync(server, desktop, "박지민");
        var id = await desktop.AdoptAsync(ListApp);
        async Task<bool?> BehindAsync() => (bool?)(await ControlAsync(desktop, HttpMethod.Get, $"/__control/apps/{id}/sharing")).Body["behind"];
        async Task PostAsync(string path, string? html)
        {
            using var done = await desktop.ControlClient().PostAsync($"/__control/apps/{id}/{path}", html is null ? null : new ByteArrayContent(Encoding.UTF8.GetBytes(html)), Cancel);
            Assert.Equal(HttpStatusCode.Created, done.StatusCode);
        }
        async Task KeepAsync(string value)
        {
            using var done = await desktop.PostStorageAsync(id, await desktop.LoadAsync(id), """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"lines","value":"VALUE"}]}""".Replace("VALUE", value, StringComparison.Ordinal));
        }

        await KeepAsync("노트북\\t김\\n모니터\\t이");
        await PostAsync("revisions", RecordsApp);
        await DesktopRecordsAsync(desktop, id, HttpMethod.Post, Write("d0", 1, "r0", 0, "노트북", "박지민"));   // the new version carried them itself
        Assert.False(await BehindAsync());
        await PostAsync("revisions/1/restore", null);
        await PostAsync("revisions", RecordsApp + "<!-- 2 -->");
        Assert.False(await BehindAsync());   // nothing changed there meanwhile
        await PostAsync("revisions/1/restore", null);
        await KeepAsync("노트북\\t김\\n모니터\\t이\\n마우스\\t한");
        await PostAsync("revisions", RecordsApp + "<!-- 3 -->");
        Assert.True(await BehindAsync());
    }

    [Fact]
    public async Task A_list_an_application_keeps_beside_its_records_stays_its_own_when_it_is_changed()
    {
        await using var desktop = await RunningHost.StartAsync();
        var id = await desktop.AdoptAsync(RecordsApp);
        using (await desktop.PostStorageAsync(id, await desktop.LoadAsync(id),
            """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"recent","value":"[{\"q\":\"모모\"}]"}]}""")) { }
        await DesktopRecordsAsync(desktop, id, HttpMethod.Post, Write("d0", 1, "r0", 0, "모모", "나"));
        using (var done = await desktop.ControlClient().PostAsync($"/__control/apps/{id}/revisions", new ByteArrayContent(Encoding.UTF8.GetBytes(RecordsApp + "<!-- 2 -->")), Cancel))
            Assert.Equal(HttpStatusCode.Created, done.StatusCode);

        Assert.Contains("recent", (await desktop.LoadAsync(id)).Items, StringComparison.Ordinal);
        Assert.Single((JsonArray)(await DesktopRecordsAsync(desktop, id, HttpMethod.Get))["changes"]!);
    }

    [GeneratedRegex(@"/a/(?<slug>[a-z0-9]+)/#k=(?<key>[a-z0-9]+)$")]
    private static partial Regex LinkShape();
}

/// <summary>The records contract, for a company server reached the way a desktop reaches it.</summary>
public sealed class CompanyServerRecordsTests : RecordStoreContract, IAsyncDisposable
{
    private RunningHost? _server;

    protected override string FirstAuthor => "박지민";

    protected override string SecondAuthor => "한현우";

    protected override async Task<(IRecordStore First, IRecordStore Second)> OpenAsync()
    {
        _server = await RunningHost.StartAsync(configure: o => o with
        {
            Server = new CompanyServerOptions { Port = 0, Address = IPAddress.Loopback, Name = "Test server", Time = TimeProvider.System },
        });
        var company = _server.Services.GetRequiredService<CompanyServer>();
        var code = await company.State.CurrentCodeAsync(renew: false, TestContext.Current.CancellationToken);
        var (_, token) = (await company.State.PairAsync(code.Code, FirstAuthor, TestContext.Current.CancellationToken))!.Value;
        var address = $"http://127.0.0.1:{_server.NetworkPort}";
        var clients = _server.Services.GetRequiredService<IHttpClientFactory>();

        // The first person shares an empty application; the second is invited.
        using var http = new HttpClient { BaseAddress = new Uri(address) };
        using var share = new HttpRequestMessage(HttpMethod.Post, "/__share/v1/apps") { Content = JsonContent.Create(new { title = "장부", html = "<p>x</p>" }) };
        share.Headers.Authorization = new("Bearer", token);
        share.Headers.Add("X-Bohm-Request", "1");
        using var shared = await http.SendAsync(share, TestContext.Current.CancellationToken);
        var answer = JsonNode.Parse(await shared.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        var (slug, owner) = ((string)answer["slug"]!, (string)answer["owner"]!);
        using var invite = new HttpRequestMessage(HttpMethod.Post, $"/__share/v1/apps/{slug}/people") { Content = JsonContent.Create(new { name = SecondAuthor }) };
        invite.Headers.Add("X-Bohm-Owner", owner);
        invite.Headers.Add("X-Bohm-Request", "1");
        using var invited = await http.SendAsync(invite, TestContext.Current.CancellationToken);
        var key = (string)JsonNode.Parse(await invited.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["key"]!;

        return (new RemoteRecordStore(clients, address, owner, slug), new KeyedRecordStore(address, slug, key));
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
    }

    /// <summary>An invited person's page, calling with its key as the sandboxed page does.</summary>
    private sealed class KeyedRecordStore(string address, string slug, string key) : IRecordStore
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(40) };

        public async Task<RecordPage> ReadAsync(long since, TimeSpan wait, CancellationToken cancel = default)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{address}/__share/v1/apps/{slug}/records?since={since}&wait={(int)wait.TotalSeconds}");
            request.Headers.Add("X-Bohm-Key", key);
            using var response = await Http.SendAsync(request, cancel);
            response.EnsureSuccessStatusCode();
            return RecordsEndpoint.ParsePage((JsonObject)JsonNode.Parse(await response.Content.ReadAsStringAsync(cancel))!);
        }

        public async Task<RecordWriteResult> WriteAsync(RecordWrite write, CancellationToken cancel = default)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{address}/__share/v1/apps/{slug}/records")
            {
                Content = new StringContent(RecordsEndpoint.WriteJson(write).ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("X-Bohm-Key", key);
            request.Headers.Add("X-Bohm-Request", "1");
            using var response = await Http.SendAsync(request, cancel);
            response.EnsureSuccessStatusCode();
            return RecordsEndpoint.ParseResult((JsonObject)JsonNode.Parse(await response.Content.ReadAsStringAsync(cancel))!);
        }
    }
}
