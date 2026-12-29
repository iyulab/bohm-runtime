using System.Net;
using System.Text;
using System.Text.Json;

namespace Bohm.Runtime.Tests.Host;

/// <summary>
/// Sources through the host: the shell declares a source and hands over what it read through the
/// control API; the application reads the rows at <c>/__bohm/sources/&lt;name&gt;</c> on its own origin.
/// </summary>
public sealed class AppSourcesServingTests : IAsyncLifetime
{
    private const string Rule = """{"rule":{"site":"https://shop.example/items","selector":"#prices","columns":["Item","Price"]},"granted":true}""";
    private const string Reading = """{"source":"https://shop.example/items?page=1","columns":["Item","Price"],"rows":[["Pen","1.20"],["Ink","3.00"]]}""";

    private RunningHost _host = null!;
    private string _out = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await RunningHost.StartAsync();
        _out = Directory.CreateTempSubdirectory("bohm-sources-export-").FullName;
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        Directory.Delete(_out, recursive: true);
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private async Task<string> AppWithSourceAsync(string declare = Rule)
    {
        var id = await _host.AdoptAsync("<!doctype html><title>Prices</title>");
        using var declared = await _host.ControlClient().PutAsync($"/__control/apps/{id}/sources/prices", Json(declare));
        HttpAssert.Status(HttpStatusCode.OK, declared);
        return id;
    }

    private async Task<HttpResponseMessage> RecordAsync(string id, string reading = Reading, string name = "prices") =>
        await _host.ControlClient().PostAsync($"/__control/apps/{id}/sources/{name}/readings", Json(reading));

    private async Task<HttpResponseMessage> AppGetAsync(string id, string path, string? cookie, string? origin = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        if (origin is not null) request.Headers.Add("Origin", origin);
        return await _host.ClientForApp(id).SendAsync(request);
    }

    [Fact]
    public async Task A_declared_source_is_listed_for_the_shell_with_its_rule_and_permission()
    {
        var id = await AppWithSourceAsync();

        var list = JsonElement.Parse(await _host.ControlClient().GetStringAsync($"/__control/apps/{id}/sources"));

        var source = Assert.Single(list.EnumerateArray());
        Assert.Equal("prices", source.GetProperty("name").GetString());
        Assert.Equal("#prices", source.GetProperty("rule").GetProperty("selector").GetString());
        Assert.Equal(["Item", "Price"], source.GetProperty("rule").GetProperty("columns").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal("https://shop.example/items", source.GetProperty("grant").GetProperty("site").GetString());
        Assert.Equal(JsonValueKind.Null, source.GetProperty("lastReadAt").ValueKind);
    }

    [Fact]
    public async Task The_application_reads_the_latest_rows_with_its_session_and_a_plain_fetch()
    {
        var id = await AppWithSourceAsync();
        using (var recorded = await RecordAsync(id)) HttpAssert.Status(HttpStatusCode.OK, recorded);
        var page = await _host.LoadAsync(id);

        using var response = await AppGetAsync(id, "/__bohm/sources/prices", page.Cookie);   // no X-Bohm-Request: a generated fetch cannot add it

        HttpAssert.Status(HttpStatusCode.OK, response);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Contains("default-src 'self'", string.Join(' ', response.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
        var latest = JsonElement.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("https://shop.example/items?page=1", latest.GetProperty("source").GetString());
        Assert.True(latest.GetProperty("readAt").TryGetDateTimeOffset(out _));
        var rows = latest.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal("Pen", rows[0].GetProperty("Item").GetString());
        Assert.Equal("3.00", rows[1].GetProperty("Price").GetString());
    }

    [Fact]
    public async Task Every_reading_is_there_for_the_application_oldest_first()
    {
        var id = await AppWithSourceAsync();
        (await RecordAsync(id)).Dispose();
        (await RecordAsync(id, """{"source":"https://shop.example/items","columns":["Item","Price"],"rows":[["Pen","1.25"]]}""")).Dispose();
        var page = await _host.LoadAsync(id);

        using var response = await AppGetAsync(id, "/__bohm/sources/prices/readings", page.Cookie);

        HttpAssert.Status(HttpStatusCode.OK, response);
        var readings = JsonElement.Parse(await response.Content.ReadAsStringAsync()).EnumerateArray().ToList();
        Assert.Equal(["1.20", "1.25"], readings.Select(r => r.GetProperty("rows")[0].GetProperty("Price").GetString()));
    }

    [Fact]
    public async Task A_page_looked_at_again_with_the_same_rows_tells_the_application_when_it_was_looked_at()
    {
        var id = await AppWithSourceAsync();
        using (var scheduled = await _host.ControlClient().PutAsync($"/__control/apps/{id}/sources/prices/schedule", Json("""{"everyMinutes":60}""")))
            HttpAssert.Status(HttpStatusCode.OK, scheduled);
        var onSchedule = Reading.Replace("\"rows\"", "\"scheduled\":true,\"rows\"", StringComparison.Ordinal);
        (await RecordAsync(id, onSchedule)).Dispose();
        var page = await _host.LoadAsync(id);
        async Task<(DateTimeOffset ReadAt, DateTimeOffset CheckedAt)> LatestAsync()
        {
            using var response = await AppGetAsync(id, "/__bohm/sources/prices", page.Cookie);
            var latest = JsonElement.Parse(await response.Content.ReadAsStringAsync());
            return (latest.GetProperty("readAt").GetDateTimeOffset(), latest.GetProperty("checkedAt").GetDateTimeOffset());
        }

        var first = await LatestAsync();
        Assert.Equal(first.ReadAt, first.CheckedAt);
        await Task.Delay(20, TestContext.Current.CancellationToken);
        (await RecordAsync(id, onSchedule)).Dispose();
        var same = await LatestAsync();

        Assert.Equal(first.ReadAt, same.ReadAt);
        Assert.True(same.CheckedAt > first.CheckedAt);
        using var all = await AppGetAsync(id, "/__bohm/sources/prices/readings", page.Cookie);
        Assert.Single(JsonElement.Parse(await all.Content.ReadAsStringAsync()).EnumerateArray());
    }

    [Fact]
    public async Task A_source_not_read_yet_answers_with_no_rows()
    {
        var id = await AppWithSourceAsync();
        var page = await _host.LoadAsync(id);

        using var response = await AppGetAsync(id, "/__bohm/sources/prices", page.Cookie);

        HttpAssert.Status(HttpStatusCode.OK, response);
        var latest = JsonElement.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, latest.GetProperty("readAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, latest.GetProperty("checkedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, latest.GetProperty("source").ValueKind);
        Assert.Empty(latest.GetProperty("rows").EnumerateArray());
    }

    [Fact]
    public async Task Only_the_applications_own_page_reads_its_sources()
    {
        var id = await AppWithSourceAsync();
        (await RecordAsync(id)).Dispose();
        var page = await _host.LoadAsync(id);
        var other = await _host.AdoptAsync("<p>other</p>");
        var otherPage = await _host.LoadAsync(other);

        using (var noSession = await AppGetAsync(id, "/__bohm/sources/prices", cookie: null)) HttpAssert.Status(HttpStatusCode.Forbidden, noSession);
        using (var foreign = await AppGetAsync(id, "/__bohm/sources/prices", page.Cookie, origin: "http://evil.example")) HttpAssert.Status(HttpStatusCode.Forbidden, foreign);
        using (var anotherApp = await AppGetAsync(id, "/__bohm/sources/prices", otherPage.Cookie)) HttpAssert.Status(HttpStatusCode.Forbidden, anotherApp);
        using (var unknown = await AppGetAsync(id, "/__bohm/sources/stock", page.Cookie)) HttpAssert.Status(HttpStatusCode.NotFound, unknown);
        using (var elsewhere = await AppGetAsync(other, "/__bohm/sources/prices", otherPage.Cookie)) HttpAssert.Status(HttpStatusCode.NotFound, elsewhere);

        using var post = new HttpRequestMessage(HttpMethod.Post, "/__bohm/sources/prices") { Content = Json(Reading) };
        post.Headers.Add("Cookie", page.Cookie);
        post.Headers.Add("X-Bohm-Request", "1");
        using (var write = await _host.ClientForApp(id).SendAsync(post)) HttpAssert.Status(HttpStatusCode.MethodNotAllowed, write);   // the page reads; only the shell writes
    }

    [Fact]
    public async Task A_reading_the_permission_does_not_cover_is_refused_with_a_reason()
    {
        var id = await AppWithSourceAsync();

        using var outside = await RecordAsync(id, """{"source":"https://shop.example.evil/items","columns":["Item","Price"],"rows":[]}""");
        HttpAssert.Status(HttpStatusCode.Forbidden, outside);
        Assert.Equal("outside-grant", JsonElement.Parse(await outside.Content.ReadAsStringAsync()).GetProperty("reason").GetString());

        using (var revoked = await _host.ControlClient().DeleteAsync($"/__control/apps/{id}/sources/prices/grant")) HttpAssert.Status(HttpStatusCode.NoContent, revoked);
        using var notGranted = await RecordAsync(id);
        HttpAssert.Status(HttpStatusCode.Forbidden, notGranted);
        Assert.Equal("not-granted", JsonElement.Parse(await notGranted.Content.ReadAsStringAsync()).GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_reading_of_another_shape_is_refused_and_told_the_rules_columns()
    {
        var id = await AppWithSourceAsync();

        using var response = await RecordAsync(id, """{"source":"https://shop.example/items","columns":["Item","Cost"],"rows":[["Pen","1.20"]]}""");

        HttpAssert.Status(HttpStatusCode.Conflict, response);
        // The control surface's one refusal shape: an RFC 9457 problem with a reason, a next step, and the route's own data beside them.
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = JsonElement.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(409, body.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("detail").GetString()));
        Assert.Equal("shape-mismatch", body.GetProperty("reason").GetString());
        Assert.Equal(["Item", "Price"], body.GetProperty("columns").EnumerateArray().Select(c => c.GetString()));
    }

    [Fact]
    public async Task Unknown_applications_sources_and_malformed_requests_are_told_apart()
    {
        var id = await AppWithSourceAsync();
        var client = _host.ControlClient();

        using (var noApp = await client.PutAsync($"/__control/apps/{new string('0', 32)}/sources/prices", Json(Rule))) HttpAssert.Status(HttpStatusCode.NotFound, noApp);
        using (var noSource = await RecordAsync(id, name: "stock")) HttpAssert.Status(HttpStatusCode.NotFound, noSource);
        using (var badName = await client.PutAsync($"/__control/apps/{id}/sources/Prices", Json(Rule))) HttpAssert.Status(HttpStatusCode.BadRequest, badName);
        using (var badRule = await client.PutAsync($"/__control/apps/{id}/sources/stock", Json("""{"rule":{"site":"shop.example","selector":"#t","columns":["A"]},"granted":true}"""))) HttpAssert.Status(HttpStatusCode.BadRequest, badRule);
        using (var notJson = await RecordAsync(id, "rows")) HttpAssert.Status(HttpStatusCode.BadRequest, notJson);
        using (var noRevoke = await client.DeleteAsync($"/__control/apps/{id}/sources/stock/grant")) HttpAssert.Status(HttpStatusCode.NotFound, noRevoke);
        using (var noSecret = await _host.ControlClient(secret: null).GetAsync($"/__control/apps/{id}/sources")) HttpAssert.Status(HttpStatusCode.Unauthorized, noSecret);
    }

    [Fact]
    public async Task A_preview_reads_the_applications_sources_as_they_are()
    {
        var id = await AppWithSourceAsync();
        (await RecordAsync(id)).Dispose();
        using var created = await _host.ControlClient().PostAsync($"/__control/apps/{id}/previews", new StringContent("<p>proposed</p>", Encoding.UTF8, "text/html"));
        HttpAssert.Status(HttpStatusCode.Created, created);
        var token = JsonElement.Parse(await created.Content.ReadAsStringAsync()).GetProperty("token").GetString();

        using var response = await _host.ClientFor($"pv-{token}.localhost").GetAsync("/__bohm/sources/prices");

        HttpAssert.Status(HttpStatusCode.OK, response);
        Assert.Equal("Pen", JsonElement.Parse(await response.Content.ReadAsStringAsync()).GetProperty("rows")[0].GetProperty("Item").GetString());
    }

    [Fact]
    public async Task Exporting_without_the_data_leaves_out_what_was_read_and_the_permission()
    {
        var id = await AppWithSourceAsync();
        (await RecordAsync(id)).Dispose();
        var page = await _host.LoadAsync(id);
        (await _host.PostStorageAsync(id, page, """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"notes","value":"mine"}]}""")).Dispose();
        var folder = Path.Combine(_out, "Prices (Bohm)");

        using (var exported = await _host.ControlClient().PostAsync($"/__control/apps/{id}/export?data=leave", new StringContent(folder, Encoding.UTF8)))
            HttpAssert.Status(HttpStatusCode.OK, exported);

        Assert.True(File.Exists(Path.Combine(folder, "app.html")));
        Assert.True(File.Exists(Path.Combine(folder, "app.json")));
        Assert.False(Directory.Exists(Path.Combine(folder, "storage")));
        Assert.False(Directory.Exists(Path.Combine(folder, "sources")));
        Assert.False(File.Exists(Path.Combine(folder, "usage.ndjson")));
        var rules = await File.ReadAllTextAsync(Path.Combine(folder, "sources.json"), TestContext.Current.CancellationToken);
        Assert.Contains("#prices", rules, StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, JsonElement.Parse(rules).GetProperty("sources")[0].GetProperty("grant").ValueKind);

        // Taken in elsewhere, it opens with no data and asks for its own permission before reading.
        await using var other = await RunningHost.StartAsync();
        using (var imported = await other.ControlClient().PostAsync("/__control/apps/import", new StringContent(folder, Encoding.UTF8))) HttpAssert.Status(HttpStatusCode.Created, imported);
        Assert.Equal("{}", (await other.LoadAsync(id)).Items);
        var source = Assert.Single(JsonElement.Parse(await other.ControlClient().GetStringAsync($"/__control/apps/{id}/sources")).EnumerateArray());
        Assert.Equal(JsonValueKind.Null, source.GetProperty("grant").ValueKind);
        using var refused = await other.ControlClient().PostAsync($"/__control/apps/{id}/sources/prices/readings", Json(Reading));
        HttpAssert.Status(HttpStatusCode.Forbidden, refused);
    }

    [Fact]
    public async Task Exporting_with_the_data_keeps_what_was_read()
    {
        var id = await AppWithSourceAsync();
        (await RecordAsync(id)).Dispose();
        var folder = Path.Combine(_out, "Prices (Bohm)");

        using (var exported = await _host.ControlClient().PostAsync($"/__control/apps/{id}/export", new StringContent(folder, Encoding.UTF8)))
            HttpAssert.Status(HttpStatusCode.OK, exported);

        Assert.True(File.Exists(Path.Combine(folder, "sources", "prices.ndjson")));
        Assert.Equal(JsonValueKind.Object, JsonElement.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "sources.json"), TestContext.Current.CancellationToken))
            .GetProperty("sources")[0].GetProperty("grant").ValueKind);
    }

    private async Task<HttpResponseMessage> ScheduleAsync(string id, string everyMinutes) =>
        await _host.ControlClient().PutAsync($"/__control/apps/{id}/sources/prices/schedule", Json($$"""{"everyMinutes":{{everyMinutes}}}"""));

    private async Task<JsonElement> DueAsync() =>
        JsonElement.Parse(await _host.ControlClient().GetStringAsync("/__control/sources/due"));

    [Fact]
    public async Task A_schedule_the_person_sets_makes_a_source_never_read_due_at_once_and_none_is_shorter_than_a_minute()
    {
        var id = await AppWithSourceAsync();

        using var tooOften = await ScheduleAsync(id, "0");
        using var set = await ScheduleAsync(id, "5");

        HttpAssert.Status(HttpStatusCode.BadRequest, tooOften);
        Assert.Equal("too-often", JsonElement.Parse(await tooOften.Content.ReadAsStringAsync()).GetProperty("reason").GetString());
        HttpAssert.Status(HttpStatusCode.OK, set);
        var source = JsonElement.Parse(await set.Content.ReadAsStringAsync());
        Assert.Equal("00:05:00", source.GetProperty("grant").GetProperty("every").GetString());
        Assert.False(source.GetProperty("watch").GetProperty("halted").GetBoolean());
        var due = Assert.Single((await DueAsync()).EnumerateArray());
        Assert.Equal(id, due.GetProperty("app").GetString());
        Assert.Equal("prices", due.GetProperty("source").GetProperty("name").GetString());
    }

    [Fact]
    public async Task A_source_without_permission_cannot_be_put_on_a_schedule()
    {
        var id = await AppWithSourceAsync(Rule.Replace("\"granted\":true", "\"granted\":false", StringComparison.Ordinal));

        using var response = await ScheduleAsync(id, "5");

        HttpAssert.Status(HttpStatusCode.Conflict, response);
        Assert.Empty((await DueAsync()).EnumerateArray());
    }

    [Fact]
    public async Task A_source_read_by_the_model_goes_on_a_schedule_only_with_the_yes_to_sending_its_text()
    {
        var id = await AppWithSourceAsync("""{"rule":{"site":"https://forum.example/","selector":"","read":"each post's title and text","columns":["Title","Text"]},"granted":true}""");
        var client = _host.ControlClient();

        using var asked = await ScheduleAsync(id, "5");
        using var set = await client.PutAsync($"/__control/apps/{id}/sources/prices/schedule", Json("""{"everyMinutes":5,"aiRead":true}"""));

        HttpAssert.Status(HttpStatusCode.Conflict, asked);
        Assert.Equal("ai-read-ask", JsonElement.Parse(await asked.Content.ReadAsStringAsync()).GetProperty("reason").GetString());
        HttpAssert.Status(HttpStatusCode.OK, set);
        Assert.True(JsonElement.Parse(await set.Content.ReadAsStringAsync()).GetProperty("grant").GetProperty("aiRead").GetBoolean());
    }

    [Fact]
    public async Task A_source_read_from_picked_pages_takes_any_page_under_its_site_one_at_a_time_and_has_no_schedule()
    {
        var id = await AppWithSourceAsync("""{"rule":{"site":"https://blog.example/","selector":"","read":"the post's title and first paragraph","columns":["Title","Text"],"pick":true},"granted":true}""");
        var client = _host.ControlClient();

        using var first = await client.PostAsync($"/__control/apps/{id}/sources/prices/readings",
            Json("""{"source":"https://blog.example/2026/a","columns":["Title","Text"],"rows":[["A","first"]]}"""));
        using var second = await client.PostAsync($"/__control/apps/{id}/sources/prices/readings",
            Json("""{"source":"https://blog.example/2026/b","columns":["Title","Text"],"rows":[["B","second"]]}"""));
        using var elsewhere = await client.PostAsync($"/__control/apps/{id}/sources/prices/readings",
            Json("""{"source":"https://other.example/a","columns":["Title","Text"],"rows":[["C","third"]]}"""));
        using var schedule = await ScheduleAsync(id, "5");

        HttpAssert.Status(HttpStatusCode.OK, first);
        HttpAssert.Status(HttpStatusCode.OK, second);
        HttpAssert.Status(HttpStatusCode.Forbidden, elsewhere);
        HttpAssert.Status(HttpStatusCode.Conflict, schedule);
        Assert.Equal("picked-only", JsonElement.Parse(await schedule.Content.ReadAsStringAsync()).GetProperty("reason").GetString());
        Assert.Empty((await DueAsync()).EnumerateArray());
        var listed = JsonElement.Parse(await client.GetStringAsync($"/__control/apps/{id}/sources"));
        Assert.True(listed[0].GetProperty("rule").GetProperty("pick").GetBoolean());
    }

    [Fact]
    public async Task A_scheduled_reading_says_whether_the_rows_changed_and_keeps_nothing_when_they_did_not()
    {
        var id = await AppWithSourceAsync();
        (await ScheduleAsync(id, "5")).Dispose();
        var scheduled = Reading.Replace("{", "{\"scheduled\":true,", StringComparison.Ordinal);

        using var first = await RecordAsync(id, scheduled);
        using var again = await RecordAsync(id, scheduled);

        Assert.True(JsonElement.Parse(await first.Content.ReadAsStringAsync()).GetProperty("changed").GetBoolean());
        var unchanged = JsonElement.Parse(await again.Content.ReadAsStringAsync());
        Assert.False(unchanged.GetProperty("changed").GetBoolean());
        Assert.Equal("Pen", unchanged.GetProperty("reading").GetProperty("rows")[0].GetProperty("Item").GetString());
        var page = await _host.LoadAsync(id);
        using var readings = await AppGetAsync(id, "/__bohm/sources/prices/readings", page.Cookie);
        Assert.Single(JsonElement.Parse(await readings.Content.ReadAsStringAsync()).EnumerateArray());
        Assert.Empty((await DueAsync()).EnumerateArray());
    }

    [Fact]
    public async Task A_failure_that_wants_the_person_stops_the_schedule_and_a_reading_they_ask_for_starts_it_again()
    {
        var id = await AppWithSourceAsync();
        (await ScheduleAsync(id, "5")).Dispose();

        using var failed = await _host.ControlClient().PostAsync($"/__control/apps/{id}/sources/prices/failures", Json("""{"kind":"needs-person","reason":"sign-in"}"""));

        HttpAssert.Status(HttpStatusCode.OK, failed);
        var watch = JsonElement.Parse(await failed.Content.ReadAsStringAsync()).GetProperty("watch");
        Assert.True(watch.GetProperty("halted").GetBoolean());
        Assert.Equal("needs-person", watch.GetProperty("lastFailure").GetString());
        Assert.Equal("sign-in", watch.GetProperty("reason").GetString());
        Assert.Empty((await DueAsync()).EnumerateArray());

        (await RecordAsync(id)).Dispose();
        var list = JsonElement.Parse(await _host.ControlClient().GetStringAsync($"/__control/apps/{id}/sources"));
        Assert.False(list[0].GetProperty("watch").GetProperty("halted").GetBoolean());
    }

    [Theory]
    [InlineData("""{"kind":"sometimes"}""")]
    [InlineData("""{"reason":"x"}""")]
    [InlineData("""{"kind":"transient","retryAfterSeconds":-1}""")]
    public async Task A_failure_report_of_another_shape_is_refused(string body)
    {
        var id = await AppWithSourceAsync();
        (await ScheduleAsync(id, "5")).Dispose();

        using var response = await _host.ControlClient().PostAsync($"/__control/apps/{id}/sources/prices/failures", Json(body));

        HttpAssert.Status(HttpStatusCode.BadRequest, response);
    }

    [Fact]
    public async Task A_failure_of_a_source_not_on_a_schedule_is_not_found()
    {
        var id = await AppWithSourceAsync();

        using var response = await _host.ControlClient().PostAsync($"/__control/apps/{id}/sources/prices/failures", Json("""{"kind":"transient"}"""));

        HttpAssert.Status(HttpStatusCode.NotFound, response);
    }
}
