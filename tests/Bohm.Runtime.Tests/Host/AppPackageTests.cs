using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bohm.Runtime.Sources;
using Microsoft.Extensions.DependencyInjection;

namespace Bohm.Runtime.Tests.Host;

/// <summary>
/// Packing one application: a zip of its manifest and the folder an export makes, with the paths of
/// the person's files cut to their names, every file hashed and the published version counted.
/// </summary>
public sealed class AppPackageTests : IAsyncLifetime
{
    private RunningHost _host = null!;
    private string _out = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await RunningHost.StartAsync();
        _out = Directory.CreateTempSubdirectory("bohm-package-").FullName;
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        Directory.Delete(_out, recursive: true);
    }

    [Fact]
    public async Task The_package_is_the_manifest_then_the_exported_folder_and_that_folder_is_taken_in_elsewhere()
    {
        var id = await _host.AdoptAsync("<!doctype html><title>Books</title>");
        var page = await _host.LoadAsync(id);
        using (var wrote = await _host.PostStorageAsync(id, page, """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"books","value":"[1,2]"}]}""")) HttpAssert.Status(HttpStatusCode.OK, wrote);
        var target = Path.Combine(_out, "Books.bohm");

        using var response = await PackAsync(id, target, "all");

        HttpAssert.Status(HttpStatusCode.OK, response);
        var answer = JsonElement.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(target, answer.GetProperty("path").GetString());
        Assert.Equal("1", answer.GetProperty("version").GetString());
        Assert.Empty(Directory.EnumerateFiles(_out, "*.partial-*"));

        using var zip = ZipFile.OpenRead(target);
        Assert.Equal("manifest.json", zip.Entries[0].FullName);
        var manifest = ReadManifest(zip);
        Assert.Equal("bohm.package/0", manifest.GetProperty("format").GetString());
        Assert.Equal("0", manifest.GetProperty("manifestVersion").GetString());
        Assert.Equal(id, manifest.GetProperty("id").GetString());
        Assert.Equal("all", manifest.GetProperty("data").GetString());
        Assert.Contains("storage", Strings(manifest.GetProperty("includes")));
        Assert.Equal(1, manifest.GetProperty("contents").GetProperty("bohm.adopted").GetInt32());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(await _host.Catalog.ReadHtmlAsync(id, TestContext.Current.CancellationToken))),
            manifest.GetProperty("provenance").GetProperty("contentSha256").GetString());

        // Every file but the manifest is listed with its hash, and nothing else is.
        var hashes = manifest.GetProperty("provenance").GetProperty("files").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
        var entries = zip.Entries.Skip(1).ToList();
        Assert.Equal(hashes.Keys.Order(StringComparer.Ordinal), entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
        foreach (var entry in entries)
        {
            using var stream = entry.Open();
            Assert.Equal(hashes[entry.FullName], "sha256:" + Convert.ToHexStringLower(SHA256.HashData(stream)));
        }

        // Unpacked, it is the folder an export makes — which the import that exists today takes in as the same app with its data.
        var unpacked = Path.Combine(_out, "unpacked");
        zip.ExtractToDirectory(unpacked);
        File.Delete(Path.Combine(unpacked, "manifest.json"));
        var exported = Path.Combine(_out, "exported");
        using (var export = await _host.ControlClient().PostAsync($"/__control/apps/{id}/export", new StringContent(exported, Encoding.UTF8))) HttpAssert.Status(HttpStatusCode.OK, export);
        Assert.Equal(Files(exported), Files(unpacked));
        foreach (var file in Files(exported))
            Assert.Equal(File.ReadAllBytes(Path.Combine(exported, file)), File.ReadAllBytes(Path.Combine(unpacked, file)));

        await using var other = await RunningHost.StartAsync();
        using var imported = await other.ControlClient().PostAsync("/__control/apps/import", new StringContent(unpacked, Encoding.UTF8));
        HttpAssert.Status(HttpStatusCode.Created, imported);
        Assert.Contains("[1,2]", (await other.LoadAsync(id)).Items, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_data_the_package_holds_only_what_makes_the_app()
    {
        var id = await _host.AdoptAsync("<p>x</p>");
        var page = await _host.LoadAsync(id);
        using (var wrote = await _host.PostStorageAsync(id, page, """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"secret","value":"mine"}]}""")) HttpAssert.Status(HttpStatusCode.OK, wrote);
        var target = Path.Combine(_out, "x.bohm");

        using var response = await PackAsync(id, target, "none");

        HttpAssert.Status(HttpStatusCode.OK, response);
        using var zip = ZipFile.OpenRead(target);
        var manifest = ReadManifest(zip);
        Assert.Equal("none", manifest.GetProperty("data").GetString());
        Assert.Empty(Strings(manifest.GetProperty("includes")));
        Assert.DoesNotContain(zip.Entries, e => e.FullName.StartsWith("storage/", StringComparison.Ordinal) || e.FullName == "usage.ndjson");
        Assert.Contains(zip.Entries, e => e.FullName == "app.html");
    }

    [Fact]
    public async Task Where_the_persons_file_was_is_cut_to_its_name()
    {
        var app = await _host.Catalog.AdoptAsync(Encoding.UTF8.GetBytes("<p>books</p>"), @"C:\Users\someone\Desktop\books.html", cancellationToken: TestContext.Current.CancellationToken);
        var target = Path.Combine(_out, "books.bohm");

        using var response = await PackAsync(app.Id, target, "none");

        HttpAssert.Status(HttpStatusCode.OK, response);
        using var zip = ZipFile.OpenRead(target);
        Assert.Equal("books", ReadManifest(zip).GetProperty("name").GetString());
        foreach (var entry in zip.Entries.Where(e => e.FullName.EndsWith(".json", StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(entry.Open());
            var text = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
            Assert.DoesNotContain("someone", text, StringComparison.Ordinal);
        }

        var record = JsonSerializer.Deserialize<JsonElement>(zip.GetEntry("app.json")!.Open());
        Assert.Equal("books.html", record.GetProperty("source").GetProperty("originalPath").GetString());
        // The application's own record keeps the full path.
        Assert.Equal(@"C:\Users\someone\Desktop\books.html", (await _host.Catalog.GetAsync(app.Id, TestContext.Current.CancellationToken))!.Source.OriginalPath);
    }

    [Fact]
    public async Task The_published_version_goes_up_only_when_the_code_changes()
    {
        var id = await _host.AdoptAsync("<p>one</p>");

        Assert.Equal("1", await VersionAsync(id, "a.bohm"));
        Assert.Equal("1", await VersionAsync(id, "b.bohm"));
        using (var revised = await _host.ControlClient().PostAsync($"/__control/apps/{id}/revisions", new StringContent("<p>two</p>", Encoding.UTF8)))
            HttpAssert.Status(HttpStatusCode.Created, revised);
        Assert.Equal("2", await VersionAsync(id, "c.bohm"));

        // Without data, the count still travels with the code.
        using var zip = ZipFile.OpenRead(Path.Combine(_out, "c.bohm"));
        var published = JsonSerializer.Deserialize<JsonElement>(zip.GetEntry("published.json")!.Open());
        Assert.Equal(2, published.GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task The_manifest_names_the_AI_the_page_calls_and_the_sites_its_sources_read()
    {
        var id = await _host.AdoptAsync("""<script>fetch("https://api.openai.com/v1/chat/completions", { method: "POST" })</script>""");
        using (var sources = AppSources.Open(Path.Combine(_host.DataRoot, "adopted", id)))
            await sources.DeclareAsync("list", new SourceRule("https://intra.example/list", "table", ["name"]), granted: true, TestContext.Current.CancellationToken);
        var target = Path.Combine(_out, "ai.bohm");

        using var response = await PackAsync(id, target, "none");

        HttpAssert.Status(HttpStatusCode.OK, response);
        using var zip = ZipFile.OpenRead(target);
        var permissions = ReadManifest(zip).GetProperty("permissions");
        Assert.Equal(["openai"], Strings(permissions.GetProperty("ai")));
        Assert.Equal(["https://intra.example/list"], Strings(permissions.GetProperty("tabs")));
        Assert.Empty(Strings(permissions.GetProperty("network")));
        Assert.Empty(Strings(permissions.GetProperty("shared")));
        Assert.True(permissions.GetProperty("storage").GetBoolean());
        // A package without data carries the rules, never the permission to read.
        Assert.Contains(zip.Entries, e => e.FullName == "sources.json");
    }

    [Fact]
    public async Task Bad_requests_are_refused_and_nothing_is_overwritten()
    {
        var id = await _host.AdoptAsync("<p>x</p>");
        var taken = Path.Combine(_out, "taken.bohm");
        await File.WriteAllTextAsync(taken, "keep me", TestContext.Current.CancellationToken);

        using (var relative = await PackAsync(id, "x.bohm", "all")) HttpAssert.Status(HttpStatusCode.BadRequest, relative);
        using (var notBohm = await PackAsync(id, Path.Combine(_out, "x.zip"), "all")) HttpAssert.Status(HttpStatusCode.BadRequest, notBohm);
        using (var noData = await PackAsync(id, Path.Combine(_out, "x.bohm"), null)) HttpAssert.Status(HttpStatusCode.BadRequest, noData);
        using (var leave = await PackAsync(id, Path.Combine(_out, "x.bohm"), "leave")) HttpAssert.Status(HttpStatusCode.BadRequest, leave);
        using (var exists = await PackAsync(id, taken, "all")) HttpAssert.Status(HttpStatusCode.Conflict, exists);
        using (var noFolder = await PackAsync(id, Path.Combine(_out, "no", "x.bohm"), "all")) HttpAssert.Status(HttpStatusCode.Conflict, noFolder);
        using (var unknown = await PackAsync(new string('b', 32), Path.Combine(_out, "y.bohm"), "all")) HttpAssert.Status(HttpStatusCode.NotFound, unknown);

        Assert.Equal("keep me", await File.ReadAllTextAsync(taken, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Path.Combine(_out, "x.bohm")));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(_host.DataRoot, "adopted"), ".packing-*"));
    }

    [Fact]
    public async Task A_package_is_taken_in_on_another_computer_as_the_same_app_with_its_data()
    {
        var id = await _host.AdoptAsync("<!doctype html><title>Books</title>");
        var page = await _host.LoadAsync(id);
        using (var wrote = await _host.PostStorageAsync(id, page, """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"books","value":"[1,2]"}]}""")) HttpAssert.Status(HttpStatusCode.OK, wrote);
        var package = Path.Combine(_out, "Books.bohm");
        using (var packed = await PackAsync(id, package, "all")) HttpAssert.Status(HttpStatusCode.OK, packed);

        await using var other = await RunningHost.StartAsync();
        using var imported = await ImportAsync(other, package);

        HttpAssert.Status(HttpStatusCode.Created, imported);
        Assert.Equal(id, JsonElement.Parse(await imported.Content.ReadAsStringAsync()).GetProperty("id").GetString());
        Assert.Contains("[1,2]", (await other.LoadAsync(id)).Items, StringComparison.Ordinal);
        Assert.True(File.Exists(package), "the package is only read");
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(other.DataRoot, "adopted"), ".unpacking-*"));
    }

    [Fact]
    public async Task When_a_package_was_taken_in_is_noted_here_and_does_not_travel_on()
    {
        var cancel = TestContext.Current.CancellationToken;
        var id = await _host.AdoptAsync("<!doctype html><title>Books</title>");
        var adopted = (await _host.Catalog.GetAsync(id, cancel))!;
        Assert.Null(adopted.ReceivedAt);
        var package = Path.Combine(_out, "Books.bohm");
        using (var packed = await PackAsync(id, package, "all")) HttpAssert.Status(HttpStatusCode.OK, packed);

        await using var other = await RunningHost.StartAsync();
        var before = DateTimeOffset.UtcNow;
        using var imported = await ImportAsync(other, package);

        HttpAssert.Status(HttpStatusCode.Created, imported);
        var view = JsonElement.Parse(await imported.Content.ReadAsStringAsync());
        Assert.Equal(adopted.AdoptedAt, view.GetProperty("adoptedAt").GetDateTimeOffset());
        Assert.InRange(view.GetProperty("receivedAt").GetDateTimeOffset(), before, DateTimeOffset.UtcNow);
        var kept = (await other.Catalog.GetAsync(id, cancel))!;
        Assert.Equal(view.GetProperty("receivedAt").GetDateTimeOffset(), kept.ReceivedAt);

        // Passed on, the record says nothing of when this computer received it; a separate copy is simply adopted now.
        var onward = Path.Combine(_out, "Onward.bohm");
        using (var packed = await other.ControlClient().PostAsync($"/__control/apps/{id}/package?data=all", new StringContent(onward, Encoding.UTF8)))
            HttpAssert.Status(HttpStatusCode.OK, packed);
        using (var zip = ZipFile.OpenRead(onward))
        using (var record = new StreamReader(zip.GetEntry("app.json")!.Open()))
            Assert.DoesNotContain("receivedAt", await record.ReadToEndAsync(cancel), StringComparison.Ordinal);
        using var separately = await ImportSeparatelyAsync(other, onward);
        var copy = JsonElement.Parse(await separately.Content.ReadAsStringAsync()).GetProperty("id").GetString()!;
        Assert.Null((await other.Catalog.GetAsync(copy, cancel))!.ReceivedAt);

        // A folder taken back in keeps what it said: it is the same application coming back, not one received.
        var folder = Path.Combine(_out, "folder");
        using (var exported = await other.ControlClient().PostAsync($"/__control/apps/{id}/export", new StringContent(folder, Encoding.UTF8)))
            HttpAssert.Status(HttpStatusCode.OK, exported);
        await using var third = await RunningHost.StartAsync();
        Assert.Equal(kept.ReceivedAt, (await third.Catalog.ImportAsync(folder, cancel)).ReceivedAt);
    }

    [Fact]
    public async Task A_package_with_data_brings_its_sources_rules_but_not_what_the_person_there_allowed()
    {
        // Allowed and read every minute here — the package with data carries that file — yet on the computer that takes it
        // in, the person there has allowed nothing: the rule comes, the permission, schedule and last reading do not.
        var id = await _host.AdoptAsync("<!doctype html><title>Prices</title>");
        var folder = Path.Combine(_host.DataRoot, "adopted", id);
        using (var sources = AppSources.Open(folder))
        {
            await sources.DeclareAsync("prices", new SourceRule("https://supplier.example/prices", "table", ["item", "price"]), granted: true, TestContext.Current.CancellationToken);
            await sources.RecordAsync("prices", "https://supplier.example/prices", ["item", "price"], [["a", "1"]], TestContext.Current.CancellationToken);
            Assert.Equal(ScheduleOutcome.Scheduled, (await sources.ScheduleAsync("prices", TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken)).Outcome);
        }

        var package = Path.Combine(_out, "Prices.bohm");
        using (var packed = await PackAsync(id, package, "all")) HttpAssert.Status(HttpStatusCode.OK, packed);

        await using var other = await RunningHost.StartAsync();
        using (var imported = await ImportAsync(other, package)) HttpAssert.Status(HttpStatusCode.Created, imported);
        using var separately = await _host.ControlClient().PostAsync("/__control/apps/import?as=separate", new StringContent(package, Encoding.UTF8));
        HttpAssert.Status(HttpStatusCode.Created, separately);
        var copy = JsonElement.Parse(await separately.Content.ReadAsStringAsync()).GetProperty("id").GetString()!;

        foreach (var taken in new[] { Path.Combine(other.DataRoot, "adopted", id), Path.Combine(_host.DataRoot, "adopted", copy) })
        {
            using var sources = AppSources.Open(taken);
            var source = Assert.Single(await sources.ListAsync(TestContext.Current.CancellationToken));
            Assert.Equal("https://supplier.example/prices", source.Rule.Site);
            Assert.Null(source.Grant);
            Assert.Null(source.Watch);
            Assert.Null(source.LastReadAt);
            Assert.Empty(await sources.DueAsync(TestContext.Current.CancellationToken));
        }

        // The application here keeps what its person allowed.
        using (var here = AppSources.Open(folder))
            Assert.NotNull(Assert.Single(await here.ListAsync(TestContext.Current.CancellationToken)).Grant);
    }

    [Fact]
    public async Task An_app_already_here_is_not_replaced_and_the_answer_says_whether_its_code_is_here()
    {
        var id = await _host.AdoptAsync("<p>one</p>");
        var package = Path.Combine(_out, "one.bohm");
        using (var packed = await PackAsync(id, package, "none")) HttpAssert.Status(HttpStatusCode.OK, packed);

        using (var same = await ImportAsync(_host, package))
        {
            HttpAssert.Status(HttpStatusCode.Conflict, same);
            var answer = JsonElement.Parse(await same.Content.ReadAsStringAsync());
            Assert.Equal(id, answer.GetProperty("id").GetString());
            Assert.True(answer.GetProperty("sameCode").GetBoolean());
            Assert.True(answer.GetProperty("sameCodeInUse").GetBoolean());
        }

        using (var revised = await _host.ControlClient().PostAsync($"/__control/apps/{id}/revisions", new StringContent("<p>two</p>", Encoding.UTF8)))
            HttpAssert.Status(HttpStatusCode.Created, revised);
        using (var older = await ImportAsync(_host, package))
        {
            HttpAssert.Status(HttpStatusCode.Conflict, older);
            var answer = JsonElement.Parse(await older.Content.ReadAsStringAsync());
            Assert.True(answer.GetProperty("sameCode").GetBoolean());
            Assert.False(answer.GetProperty("sameCodeInUse").GetBoolean());
        }

        Assert.Equal("<p>two</p>", Encoding.UTF8.GetString(await _host.Catalog.ReadHtmlAsync(id, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task A_package_that_did_not_arrive_whole_is_refused_and_nothing_lands()
    {
        var id = await _host.AdoptAsync("<p>whole</p>");
        var package = Path.Combine(_out, "whole.bohm");
        using (var packed = await PackAsync(id, package, "none")) HttpAssert.Status(HttpStatusCode.OK, packed);
        await using var other = await RunningHost.StartAsync();

        var changed = Rewrite(package, "changed.bohm", (name, bytes) => name == "app.html" ? Encoding.UTF8.GetBytes("<p>evil</p>") : bytes);
        var unlisted = Rewrite(package, "unlisted.bohm", (_, bytes) => bytes, ("extra.js", "alert(1)"u8.ToArray()));
        var outside = Rewrite(package, "outside.bohm", (_, bytes) => bytes, ("../outside.txt", "x"u8.ToArray()));
        var missing = Rewrite(package, "missing.bohm", (name, bytes) => name == "app.html" ? null : bytes);

        foreach (var bad in new[] { changed, unlisted, outside, missing })
        {
            using var refused = await ImportAsync(other, bad);
            HttpAssert.Status(HttpStatusCode.BadRequest, refused);
            Assert.Equal("damaged", JsonElement.Parse(await refused.Content.ReadAsStringAsync()).GetProperty("reason").GetString());
        }

        Assert.False(Directory.Exists(Path.Combine(other.DataRoot, "adopted", id)));
        Assert.False(File.Exists(Path.Combine(other.DataRoot, "outside.txt")));
        Assert.False(File.Exists(Path.Combine(other.DataRoot, "adopted", "outside.txt")));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(other.DataRoot, "adopted"), ".unpacking-*"));
    }

    [Fact]
    public async Task A_file_that_is_not_a_package_of_a_known_format_is_refused()
    {
        var id = await _host.AdoptAsync("<p>x</p>");
        var package = Path.Combine(_out, "x.bohm");
        using (var packed = await PackAsync(id, package, "none")) HttpAssert.Status(HttpStatusCode.OK, packed);
        var text = Path.Combine(_out, "text.bohm");
        await File.WriteAllTextAsync(text, "not a zip", TestContext.Current.CancellationToken);
        var future = Rewrite(package, "future.bohm", (name, bytes) => name == "manifest.json"
            ? Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("bohm.package/0", "bohm.package/9", StringComparison.Ordinal))
            : bytes);
        await using var other = await RunningHost.StartAsync();

        using (var notZip = await ImportAsync(other, text))
            Assert.Equal("not-a-package", JsonElement.Parse(await notZip.Content.ReadAsStringAsync()).GetProperty("reason").GetString());
        using (var unknown = await ImportAsync(other, future))
        {
            HttpAssert.Status(HttpStatusCode.BadRequest, unknown);
            Assert.Equal("unknown-format", JsonElement.Parse(await unknown.Content.ReadAsStringAsync()).GetProperty("reason").GetString());
        }
    }

    [Fact]
    public async Task An_entry_that_cannot_be_decompressed_is_refused_as_damaged()
    {
        var id = await _host.AdoptAsync("<p>" + new string('a', 4000) + "</p>");
        var package = Path.Combine(_out, "headers.bohm");
        using (var packed = await PackAsync(id, package, "none")) HttpAssert.Status(HttpStatusCode.OK, packed);
        // app.html's compressed data starts with a block of the reserved type: it cannot be decompressed.
        var bytes = await File.ReadAllBytesAsync(package, TestContext.Current.CancellationToken);
        var name = "app.html"u8.ToArray();
        var header = Enumerable.Range(30, bytes.Length - 30 - name.Length)
            .First(i => bytes.AsSpan(i, name.Length).SequenceEqual(name) && bytes.AsSpan(i - 30, 4).SequenceEqual("PK\u0003\u0004"u8)) - 30;
        Assert.Equal(8, BitConverter.ToUInt16(bytes, header + 8));   // deflate
        var data = header + 30 + BitConverter.ToUInt16(bytes, header + 26) + BitConverter.ToUInt16(bytes, header + 28);
        bytes[data] = 0xFF;
        var broken = Path.Combine(_out, "broken.bohm");
        await File.WriteAllBytesAsync(broken, bytes, TestContext.Current.CancellationToken);
        await using var other = await RunningHost.StartAsync();

        using var refused = await ImportAsync(other, broken);

        HttpAssert.Status(HttpStatusCode.BadRequest, refused);
        Assert.Equal("damaged", JsonElement.Parse(await refused.Content.ReadAsStringAsync()).GetProperty("reason").GetString());
        Assert.False(Directory.Exists(Path.Combine(other.DataRoot, "adopted", id)));
    }

    [Fact]
    public async Task Inspecting_a_package_says_what_it_holds_and_takes_nothing_in()
    {
        var id = await _host.AdoptAsync("""<script>fetch("https://api.anthropic.com/v1/messages")</script>""");
        var package = Path.Combine(_out, "inspect.bohm");
        using (var packed = await PackAsync(id, package, "none")) HttpAssert.Status(HttpStatusCode.OK, packed);
        await using var other = await RunningHost.StartAsync();

        using (var fresh = await InspectAsync(other, package))
        {
            HttpAssert.Status(HttpStatusCode.OK, fresh);
            var answer = JsonElement.Parse(await fresh.Content.ReadAsStringAsync());
            Assert.Equal(id, answer.GetProperty("manifest").GetProperty("id").GetString());
            Assert.Equal(["anthropic"], Strings(answer.GetProperty("manifest").GetProperty("permissions").GetProperty("ai")));
            Assert.False(answer.GetProperty("alreadyHere").GetBoolean());
            Assert.Empty(Strings(answer.GetProperty("compatibility")));   // the AI service is relayed, not outside data
        }

        Assert.False(Directory.Exists(Path.Combine(other.DataRoot, "adopted", id)));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(other.DataRoot, "adopted"), ".unpacking-*"));

        using (var here = await InspectAsync(_host, package))
        {
            var answer = JsonElement.Parse(await here.Content.ReadAsStringAsync());
            Assert.True(answer.GetProperty("alreadyHere").GetBoolean());
            Assert.True(answer.GetProperty("sameCodeInUse").GetBoolean());
        }

        var changed = Rewrite(package, "inspect-changed.bohm", (name, bytes) => name == "app.html" ? "<p>evil</p>"u8.ToArray() : bytes);
        using var refused = await InspectAsync(other, changed);
        HttpAssert.Status(HttpStatusCode.BadRequest, refused);
        Assert.Equal("damaged", JsonElement.Parse(await refused.Content.ReadAsStringAsync()).GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Inspecting_a_package_says_what_in_its_page_will_not_work_as_written()
    {
        var id = await _host.AdoptAsync("""<script>indexedDB.open("notes", 1); fetch("https://rates.example.com/today");</script>""");
        var package = Path.Combine(_out, "notes.bohm");
        using (var packed = await PackAsync(id, package, "none")) HttpAssert.Status(HttpStatusCode.OK, packed);
        await using var other = await RunningHost.StartAsync();

        using var inspected = await InspectAsync(other, package);

        HttpAssert.Status(HttpStatusCode.OK, inspected);
        Assert.Equal(["indexeddb", "outside-data"], Strings(JsonElement.Parse(await inspected.Content.ReadAsStringAsync()).GetProperty("compatibility")));
    }

    [Fact]
    public async Task An_app_removed_here_and_taken_back_in_from_its_package_can_change_again()
    {
        // Put away, removed, then its package taken back in on the same computer: the same id, the same storage folder.
        var id = await _host.AdoptAsync("<p>one</p>");
        var page = await _host.LoadAsync(id);
        using (var wrote = await _host.PostStorageAsync(id, page, """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"mine","value":"kept"}]}""")) HttpAssert.Status(HttpStatusCode.OK, wrote);
        var package = Path.Combine(_out, "one.bohm");
        using (var packed = await PackAsync(id, package, "all")) HttpAssert.Status(HttpStatusCode.OK, packed);
        using (var archived = await _host.ControlClient().PostAsync($"/__control/apps/{id}/archive", null)) HttpAssert.Status(HttpStatusCode.OK, archived);
        using (var removed = await _host.ControlClient().DeleteAsync($"/__control/apps/{id}")) Assert.True(removed.IsSuccessStatusCode, removed.StatusCode.ToString());
        using (var imported = await ImportAsync(_host, package)) HttpAssert.Status(HttpStatusCode.Created, imported);

        using var revised = await _host.ControlClient().PostAsync($"/__control/apps/{id}/revisions", new StringContent("<p>two</p>", Encoding.UTF8));

        HttpAssert.Status(HttpStatusCode.Created, revised);
        Assert.Contains("kept", (await _host.LoadAsync(id)).Items, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_renamed_app_is_packaged_under_its_new_name()
    {
        var id = await _host.AdoptAsync("<!doctype html><title>One</title>");
        Task<HttpResponseMessage> Rename(string to, string body) => _host.ControlClient().PutAsync($"/__control/apps/{to}/name", new StringContent(body, Encoding.UTF8, "application/json"));

        using (var renamed = await Rename(id, """{"name":"Book loans"}"""))
        {
            HttpAssert.Status(HttpStatusCode.OK, renamed);
            Assert.Equal("Book loans", JsonElement.Parse(await renamed.Content.ReadAsStringAsync()).GetProperty("title").GetString());
        }
        using (var empty = await Rename(id, """{"name":" "}""")) HttpAssert.Status(HttpStatusCode.BadRequest, empty);
        using (var shapeless = await Rename(id, """{"name":3}""")) HttpAssert.Status(HttpStatusCode.BadRequest, shapeless);
        using (var unknown = await Rename("0123456789abcdef0123456789abcdef", """{"name":"x"}""")) HttpAssert.Status(HttpStatusCode.NotFound, unknown);

        var package = Path.Combine(_out, "renamed.bohm");
        using (var packed = await PackAsync(id, package, "all")) HttpAssert.Status(HttpStatusCode.OK, packed);
        using var zip = ZipFile.OpenRead(package);
        Assert.Equal("Book loans", ReadManifest(zip).GetProperty("name").GetString());
    }

    [Fact]
    public async Task A_package_made_while_the_app_is_open_holds_its_data_but_not_the_storage_writer_mark()
    {
        var id = await _host.AdoptAsync("<p>open</p>");
        var page = await _host.LoadAsync(id);
        using (var wrote = await _host.PostStorageAsync(id, page, """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"mine","value":"kept"}]}""")) HttpAssert.Status(HttpStatusCode.OK, wrote);
        Assert.True(File.Exists(Path.Combine(_host.DataRoot, "adopted", id, "storage", "writer.lock")), "the open storage is marked");
        var package = Path.Combine(_out, "open.bohm");

        using (var packed = await PackAsync(id, package, "all")) HttpAssert.Status(HttpStatusCode.OK, packed);

        using var zip = ZipFile.OpenRead(package);
        Assert.Contains(zip.Entries, e => e.FullName.StartsWith("storage/", StringComparison.Ordinal));
        Assert.DoesNotContain(zip.Entries, e => e.FullName.EndsWith("writer.lock", StringComparison.Ordinal));
        Assert.DoesNotContain("writer.lock", ReadManifest(zip).GetProperty("provenance").GetProperty("files").EnumerateObject().Select(f => f.Name).Aggregate("", (a, b) => a + " " + b), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_package_that_carries_a_storage_writer_mark_is_taken_in_without_it()
    {
        // As a build before this one packed an open app: the mark listed in the manifest like any file.
        var id = await _host.AdoptAsync("<p>marked</p>");
        var package = Path.Combine(_out, "marked.bohm");
        using (var packed = await PackAsync(id, package, "none")) HttpAssert.Status(HttpStatusCode.OK, packed);
        var mark = Encoding.UTF8.GetBytes("local-origin.writer/2\n" + Path.Combine(_host.DataRoot, "adopted", id, "storage", "writer.lock") + "\n" + Environment.MachineName + "\n" + Environment.ProcessId + "\n0");
        var marked = Rewrite(package, "marked-with-mark.bohm", (name, bytes) => name == "manifest.json" ? WithListed(bytes, "storage/writer.lock", mark) : bytes, ("storage/writer.lock", mark));
        // Taken back in at the same place: removed here first, so the mark names this running host and this very folder.
        using (var archived = await _host.ControlClient().PostAsync($"/__control/apps/{id}/archive", null)) HttpAssert.Status(HttpStatusCode.OK, archived);
        using (var removed = await _host.ControlClient().DeleteAsync($"/__control/apps/{id}")) Assert.True(removed.IsSuccessStatusCode, removed.StatusCode.ToString());

        using var imported = await ImportAsync(_host, marked);

        HttpAssert.Status(HttpStatusCode.Created, imported);
        Assert.False(File.Exists(Path.Combine(_host.DataRoot, "adopted", id, "storage", "writer.lock")), "the mark is not written");
        using var revised = await _host.ControlClient().PostAsync($"/__control/apps/{id}/revisions", new StringContent("<p>changed</p>", Encoding.UTF8));
        HttpAssert.Status(HttpStatusCode.Created, revised);
    }

    private static byte[] WithListed(byte[] manifest, string name, byte[] file)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(manifest)!;
        node["provenance"]!["files"]![name] = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file));
        return Encoding.UTF8.GetBytes(node.ToJsonString());
    }

    [Fact]
    public async Task A_package_of_an_app_already_here_comes_in_as_its_new_revision_keeping_the_data_here()
    {
        var id = await _host.AdoptAsync("<p>one</p>");
        var package = Path.Combine(_out, "one-v1.bohm");
        using (var packed = await PackAsync(id, package, "none")) HttpAssert.Status(HttpStatusCode.OK, packed);
        using (var revised = await _host.ControlClient().PostAsync($"/__control/apps/{id}/revisions", new StringContent("<p>two</p>", Encoding.UTF8)))
            HttpAssert.Status(HttpStatusCode.Created, revised);
        var page = await _host.LoadAsync(id);
        using (var wrote = await _host.PostStorageAsync(id, page, """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"mine","value":"kept"}]}""")) HttpAssert.Status(HttpStatusCode.OK, wrote);

        using var taken = await FromPackageAsync(id, package);

        HttpAssert.Status(HttpStatusCode.Created, taken);
        Assert.Equal(3, JsonElement.Parse(await taken.Content.ReadAsStringAsync()).GetProperty("revision").GetInt32());
        Assert.Equal("<p>one</p>", Encoding.UTF8.GetString(await _host.Catalog.ReadHtmlAsync(id, TestContext.Current.CancellationToken)));
        Assert.Contains("kept", (await _host.LoadAsync(id)).Items, StringComparison.Ordinal);

        // The same code again is not a new revision; a package of another app, or a damaged one, is refused.
        using (var again = await FromPackageAsync(id, package)) HttpAssert.Status(HttpStatusCode.Conflict, again);
        var other = await _host.AdoptAsync("<p>other</p>");
        using (var otherApp = await FromPackageAsync(other, package)) HttpAssert.Status(HttpStatusCode.Conflict, otherApp);
        var changed = Rewrite(package, "one-changed.bohm", (name, bytes) => name == "app.html" ? "<p>evil</p>"u8.ToArray() : bytes);
        using (var damaged = await FromPackageAsync(id, changed)) HttpAssert.Status(HttpStatusCode.BadRequest, damaged);
        Assert.Equal("<p>one</p>", Encoding.UTF8.GetString(await _host.Catalog.ReadHtmlAsync(id, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task The_new_revision_is_the_revision_the_package_was_using()
    {
        var id = await _host.AdoptAsync("<p>first</p>");
        using (var revised = await _host.ControlClient().PostAsync($"/__control/apps/{id}/revisions", new StringContent("<p>second</p>", Encoding.UTF8)))
            HttpAssert.Status(HttpStatusCode.Created, revised);
        var package = Path.Combine(_out, "second.bohm");
        using (var packed = await PackAsync(id, package, "none")) HttpAssert.Status(HttpStatusCode.OK, packed);
        using (var back = await _host.ControlClient().PostAsync($"/__control/apps/{id}/revisions", new StringContent("<p>third</p>", Encoding.UTF8)))
            HttpAssert.Status(HttpStatusCode.Created, back);

        using var taken = await FromPackageAsync(id, package);

        HttpAssert.Status(HttpStatusCode.Created, taken);
        Assert.Equal("<p>second</p>", Encoding.UTF8.GetString(await _host.Catalog.ReadHtmlAsync(id, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task Packing_and_exporting_wait_while_the_apps_code_is_being_fetched()
    {
        // A fetch runs after every adoption and new revision and rewrites the assets index through a temporary file;
        // a copy listing the folder meanwhile failed now and then with a 409.
        var id = await _host.AdoptAsync("<p>one</p>");
        var open = await _host.Services.GetRequiredService<Bohm.Runtime.Host.Adoption.OpenApps>().GetAsync(id);
        await open.AssetFetch.WaitAsync(TestContext.Current.CancellationToken);
        Task<HttpResponseMessage> packing, exporting;
        try
        {
            packing = PackAsync(id, Path.Combine(_out, "waits.bohm"), "none");
            exporting = _host.ControlClient().PostAsync($"/__control/apps/{id}/export", new StringContent(Path.Combine(_out, "waits"), Encoding.UTF8));
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.False(packing.IsCompleted, "packing waits for the fetch");
            Assert.False(exporting.IsCompleted, "exporting waits for the fetch");
        }
        finally
        {
            open.AssetFetch.Release();
        }

        using (var packed = await packing) HttpAssert.Status(HttpStatusCode.OK, packed);
        using (var exported = await exporting) HttpAssert.Status(HttpStatusCode.OK, exported);
    }

    [Fact]
    public async Task A_package_taken_in_separately_is_a_new_app_beside_the_one_here()
    {
        var cancel = TestContext.Current.CancellationToken;
        var id = (await _host.Catalog.AdoptAsync("<p>books</p>"u8.ToArray(), Path.Combine(_out, "Books.html"), cancellationToken: cancel)).Id;
        var page = await _host.LoadAsync(id);
        using (var wrote = await _host.PostStorageAsync(id, page, """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"books","value":"[1,2]"}]}""")) HttpAssert.Status(HttpStatusCode.OK, wrote);
        Assert.Equal("1", await VersionAsync(id, "Books-v1.bohm"));
        using (var revised = await _host.ControlClient().PostAsync($"/__control/apps/{id}/revisions", new StringContent("<p>books 2</p>", Encoding.UTF8)))
            HttpAssert.Status(HttpStatusCode.Created, revised);
        var package = Path.Combine(_out, "Books.bohm");
        using (var packed = await PackAsync(id, package, "all")) HttpAssert.Status(HttpStatusCode.OK, packed);
        using (var mine = await _host.PostStorageAsync(id, await _host.LoadAsync(id), """{"tab":"TAB","ops":[{"seq":2,"op":"set","key":"books","value":"[9]"}]}"""))
            HttpAssert.Status(HttpStatusCode.OK, mine);

        using var taken = await ImportSeparatelyAsync(_host, package);

        HttpAssert.Status(HttpStatusCode.Created, taken);
        var app = JsonElement.Parse(await taken.Content.ReadAsStringAsync());
        var copy = app.GetProperty("id").GetString()!;
        Assert.NotEqual(id, copy);
        Assert.Equal("Books (2)", app.GetProperty("title").GetString());
        var fork = app.GetProperty("forkedFrom");
        Assert.Equal(id, fork.GetProperty("id").GetString());
        Assert.Equal("Books", fork.GetProperty("name").GetString());
        Assert.Equal("2", fork.GetProperty("version").GetString());
        // The package's data comes with the new app; the app here keeps its own.
        Assert.Contains("[1,2]", (await _host.LoadAsync(copy)).Items, StringComparison.Ordinal);
        Assert.Contains("[9]", (await _host.LoadAsync(id)).Items, StringComparison.Ordinal);
        Assert.Equal("<p>books 2</p>", Encoding.UTF8.GetString(await _host.Catalog.ReadHtmlAsync(copy, cancel)));
        Assert.Equal(id, (await _host.Catalog.GetAsync(copy, cancel))!.ForkedFrom!.Id);

        // A second copy is numbered on; the new app publishes its own versions, from 1.
        using (var again = await ImportSeparatelyAsync(_host, package))
            Assert.Equal("Books (3)", JsonElement.Parse(await again.Content.ReadAsStringAsync()).GetProperty("title").GetString());
        Assert.Equal("1", await VersionAsync(copy, "copy.bohm"));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(_host.DataRoot, "adopted"), ".staging-*"));
    }

    [Fact]
    public async Task Only_a_whole_package_is_taken_in_separately()
    {
        var id = await _host.AdoptAsync("<p>one</p>");
        var folder = Path.Combine(_out, "folder");
        using (var exported = await _host.ControlClient().PostAsync($"/__control/apps/{id}/export", new StringContent(folder, Encoding.UTF8)))
            HttpAssert.Status(HttpStatusCode.OK, exported);
        var package = Path.Combine(_out, "one.bohm");
        using (var packed = await PackAsync(id, package, "none")) HttpAssert.Status(HttpStatusCode.OK, packed);
        var before = (await _host.Catalog.ListAsync(TestContext.Current.CancellationToken)).Count;

        using (var notAPackage = await ImportSeparatelyAsync(_host, folder)) HttpAssert.Status(HttpStatusCode.BadRequest, notAPackage);
        using (var unknown = await _host.ControlClient().PostAsync("/__control/apps/import?as=other", new StringContent(package, Encoding.UTF8)))
            HttpAssert.Status(HttpStatusCode.BadRequest, unknown);
        var changed = Rewrite(package, "one-changed.bohm", (name, bytes) => name == "app.html" ? "<p>evil</p>"u8.ToArray() : bytes);
        using (var damaged = await ImportSeparatelyAsync(_host, changed)) HttpAssert.Status(HttpStatusCode.BadRequest, damaged);

        Assert.Equal(before, (await _host.Catalog.ListAsync(TestContext.Current.CancellationToken)).Count);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(_host.DataRoot, "adopted"), ".staging-*"));
    }

    private static Task<HttpResponseMessage> ImportSeparatelyAsync(RunningHost host, string path) =>
        host.ControlClient().PostAsync("/__control/apps/import?as=separate", new StringContent(path, Encoding.UTF8));

    private Task<HttpResponseMessage> FromPackageAsync(string id, string path) =>
        _host.ControlClient().PostAsync($"/__control/apps/{id}/revisions/from-package", new StringContent(path, Encoding.UTF8));

    private static Task<HttpResponseMessage> InspectAsync(RunningHost host, string path) =>
        host.ControlClient().PostAsync("/__control/packages/inspect", new StringContent(path, Encoding.UTF8));

    /// <summary>A copy of a package with each entry passed through <paramref name="change"/> (null drops it) and <paramref name="extra"/> entries added.</summary>
    private string Rewrite(string package, string name, Func<string, byte[], byte[]?> change, params (string Name, byte[] Bytes)[] extra)
    {
        var target = Path.Combine(_out, name);
        using var source = ZipFile.OpenRead(package);
        using var copy = ZipFile.Open(target, ZipArchiveMode.Create);
        foreach (var entry in source.Entries)
        {
            using var input = entry.Open();
            using var buffer = new MemoryStream();
            input.CopyTo(buffer);
            if (change(entry.FullName, buffer.ToArray()) is not { } bytes) continue;
            using var output = copy.CreateEntry(entry.FullName).Open();
            output.Write(bytes);
        }

        foreach (var (entryName, bytes) in extra)
        {
            using var output = copy.CreateEntry(entryName).Open();
            output.Write(bytes);
        }

        return target;
    }

    private static Task<HttpResponseMessage> ImportAsync(RunningHost host, string path) =>
        host.ControlClient().PostAsync("/__control/apps/import", new StringContent(path, Encoding.UTF8));

    private async Task<string?> VersionAsync(string id, string name)
    {
        using var response = await PackAsync(id, Path.Combine(_out, name), "none");
        HttpAssert.Status(HttpStatusCode.OK, response);
        return JsonElement.Parse(await response.Content.ReadAsStringAsync()).GetProperty("version").GetString();
    }

    private Task<HttpResponseMessage> PackAsync(string id, string target, string? data) =>
        _host.ControlClient().PostAsync($"/__control/apps/{id}/package" + (data is null ? "" : "?data=" + data), new StringContent(target, Encoding.UTF8));

    private static JsonElement ReadManifest(ZipArchive zip)
    {
        using var stream = zip.GetEntry("manifest.json")!.Open();
        return JsonSerializer.Deserialize<JsonElement>(stream);
    }

    private static string[] Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString()!).ToArray();

    private static string[] Files(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();

    [Theory]
    [InlineData("none")]
    [InlineData("all")]
    public async Task A_package_does_not_say_where_the_person_last_picked_a_page(string data)
    {
        var cancel = TestContext.Current.CancellationToken;
        var id = await _host.AdoptAsync("<!doctype html><title>Saved</title>");
        var folder = Path.Combine(_host.DataRoot, "adopted", id);
        using (var sources = AppSources.Open(folder))
        {
            await sources.DeclareAsync("saved", new SourceRule("https://last-visited.example/", "", ["title"], "the title", Pick: true), granted: true, cancel);
            await sources.DeclareAsync("prices", new SourceRule("https://supplier.example/prices", "table", ["item"]), granted: true, cancel);
        }

        var package = Path.Combine(_out, "Saved.bohm");
        using (var packed = await PackAsync(id, package, data)) HttpAssert.Status(HttpStatusCode.OK, packed);

        using (var zip = ZipFile.OpenRead(package))
        {
            foreach (var entry in zip.Entries)
            {
                using var reader = new StreamReader(entry.Open());
                Assert.DoesNotContain("last-visited.example", await reader.ReadToEndAsync(cancel));
            }

            Assert.Equal(["https://supplier.example/prices"], Strings(ReadManifest(zip).GetProperty("permissions").GetProperty("tabs")));
        }

        // The rule arrives whole but for its site, and a page picked there brings its own.
        await using var other = await RunningHost.StartAsync();
        using (var imported = await ImportAsync(other, package)) HttpAssert.Status(HttpStatusCode.Created, imported);
        using (var there = AppSources.Open(Path.Combine(other.DataRoot, "adopted", id)))
        {
            var source = (await there.ListAsync(cancel))[0];
            Assert.Equal((SourceRule.NoSite, "the title", true), (source.Rule.Site, source.Rule.Read, source.Rule.Pick));
            Assert.Null(source.Grant);
            await there.DeclareAsync("saved", source.Rule with { Site = "https://mine.example/" }, granted: true, cancel);
            Assert.Equal(RecordOutcome.Recorded, (await there.RecordAsync("saved", "https://mine.example/1", ["title"], [["a"]], cancel)).Outcome);
        }

        // Here it stays as it was.
        using var here = AppSources.Open(folder);
        Assert.Equal("https://last-visited.example/", (await here.ListAsync(cancel))[0].Grant!.Site);
    }
}
