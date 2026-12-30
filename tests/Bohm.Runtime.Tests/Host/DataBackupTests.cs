using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Bohm.Runtime.Host.Adoption;
using Microsoft.Extensions.DependencyInjection;

namespace Bohm.Runtime.Tests.Host;

/// <summary>A copy of the whole data root, kept outside it, and coming back into an empty one.</summary>
public sealed class DataBackupTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] ShellFiles = ["shell/settings.json"];

    private const string Records = """[{"title":"Bridge check","due":"12-20"},{"title":"Road repair","due":"12-12"},{"title":"Park lights","due":"12-21"}]""";

    private static async Task<HttpResponseMessage> PostAsync(RunningHost host, string path, object body)
    {
        using var client = host.ControlClient();
        return await client.PostAsync(path, JsonContent.Create(body), Cancel);
    }

    private static async Task<HttpResponseMessage> GetAsync(RunningHost host, string path)
    {
        using var client = host.ControlClient();
        return await client.GetAsync(path, Cancel);
    }

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));

    /// <summary>A data root as a person leaves it: one application with records and two revisions, choices, and what must not travel.</summary>
    private static async Task<(RunningHost Host, string Id)> UsedAsync()
    {
        var host = await RunningHost.StartAsync();
        var id = await host.AdoptAsync("<!doctype html><title>Notices</title><p>first</p>");
        var page = await host.LoadAsync(id);
        var value = JsonSerializer.Serialize(Records);
        HttpAssert.Status(HttpStatusCode.OK, await host.PostStorageAsync(id, page, $$"""{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"notices","value":{{value}}}]}"""));
        var open = await host.Services.GetRequiredService<OpenApps>().GetAsync(id);
        await host.Catalog.ReviseAsync(id, Encoding.UTF8.GetBytes("<!doctype html><title>Notices</title><p>second</p>"), null, open.Storage, cancellationToken: Cancel);

        File.WriteAllText(Path.Combine(host.DataRoot, "providers.json"), """{"providers":[]}""");
        File.WriteAllText(Path.Combine(host.DataRoot, "mcp.json"), """{"servers":{"files":{"command":"files","env":{"TOKEN":"secret-value"}}}}""");
        File.WriteAllText(Path.Combine(host.DataRoot, "local-model.json"), """{"path":"/somewhere/model.gguf"}""");
        Directory.CreateDirectory(Path.Combine(host.DataRoot, "sharing"));
        File.WriteAllText(Path.Combine(host.DataRoot, "sharing", "client.json"), """{"token":"bearer-secret"}""");
        Directory.CreateDirectory(Path.Combine(host.DataRoot, "shell"));
        File.WriteAllText(Path.Combine(host.DataRoot, "shell", "settings.json"), """{"language":"ko"}""");
        File.WriteAllText(Path.Combine(host.DataRoot, "shell", "runtime.log"), "log");
        return (host, id);
    }

    // What a page keeps in IndexedDB travels as its mirror, counted with the records; a page that keeps things there and has not
    // mirrored them yet is named — the copy does not say it holds what it does not.
    [Fact]
    public async Task A_copy_counts_what_pages_keep_in_IndexedDB_and_names_each_application_whose_browser_storage_it_could_not_carry()
    {
        var place = Directory.CreateTempSubdirectory("bohm-backups-").FullName;
        await using var host = await RunningHost.StartAsync();
        const string Page = "<!doctype html><title>{0}</title><script>indexedDB.open('lockers', 1);</script>";
        var mirrored = await host.AdoptAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, Page, "Lockers"));
        var unseen = await host.AdoptAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, Page, "Seats"));
        using (var app = host.ClientForApp(mirrored))
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/__bohm/stores")
        {
            Content = new StringContent("""{"databases":[{"name":"lockers","version":1,"stores":[{"name":"rows","keyPath":"id","autoIncrement":false,"indexes":[],"records":[["a",{"id":"a"}],["b",{"id":"b"}],["c",{"id":"c"}]]}]}]}""", Encoding.UTF8, "application/json"),
        })
        {
            request.Headers.Add("X-Bohm-Request", "1");
            HttpAssert.Status(HttpStatusCode.NoContent, await app.SendAsync(request, Cancel));
        }

        using var made = await PostAsync(host, "/__control/backup", new { to = place });
        HttpAssert.Status(HttpStatusCode.OK, made);
        var summary = await JsonOf(made);
        Assert.Equal(3, summary.GetProperty("records").GetInt32());
        Assert.Equal(["Seats"], summary.GetProperty("notCarried").EnumerateArray().Select(n => n.GetString()));
        var copy = summary.GetProperty("folder").GetString()!;
        Assert.True(File.Exists(Path.Combine(copy, "adopted", mirrored, "browser-stores.json")));
        Assert.False(File.Exists(Path.Combine(copy, "adopted", mirrored, "browser-stores.here")));

        // Changed to keep them one by one: the database stays for going back, and the same three are not counted twice.
        using (var revised = await host.ControlClient().PostAsync($"/__control/apps/{mirrored}/revisions",
            new ByteArrayContent(Encoding.UTF8.GetBytes("<!doctype html><title>Lockers</title><script>bohmRecords.list('rows');</script>")), Cancel))
            HttpAssert.Status(HttpStatusCode.Created, revised);
        using var again = await PostAsync(host, "/__control/backup", new { to = place });
        HttpAssert.Status(HttpStatusCode.OK, again);
        Assert.Equal(3, (await JsonOf(again)).GetProperty("records").GetInt32());
    }

    [Fact]
    public async Task A_copy_comes_back_into_an_empty_data_root_with_records_revisions_and_choices_and_without_secrets()
    {
        var place = Directory.CreateTempSubdirectory("bohm-backups-").FullName;
        var (host, id) = await UsedAsync();
        await using (host)
        {
            using var made = await PostAsync(host, "/__control/backup", new { to = place, with = ShellFiles });
            HttpAssert.Status(HttpStatusCode.OK, made);
            var summary = await JsonOf(made);
            Assert.Equal((1, 3), (summary.GetProperty("apps").GetInt32(), summary.GetProperty("records").GetInt32()));
            var copy = summary.GetProperty("folder").GetString()!;
            Assert.Equal(place, Path.GetDirectoryName(copy));

            using (var client = host.ControlClient())
            {
                var latest = await client.GetFromJsonAsync<JsonElement>($"/__control/backup?at={Uri.EscapeDataString(place)}", Cancel);
                Assert.Equal(copy, latest.GetProperty("latest").GetProperty("folder").GetString());
            }

            // What only this computer can use, or must not carry, stays behind.
            Assert.False(Directory.Exists(Path.Combine(copy, "sharing")));
            Assert.False(File.Exists(Path.Combine(copy, "local-model.json")));
            Assert.False(File.Exists(Path.Combine(copy, "shell", "runtime.log")));
            Assert.DoesNotContain("secret-value", File.ReadAllText(Path.Combine(copy, "mcp.json")), StringComparison.Ordinal);
            Assert.Contains("TOKEN", File.ReadAllText(Path.Combine(copy, "mcp.json")), StringComparison.Ordinal);

            // A copy goes back only into an empty data root.
            using var here = await PostAsync(host, "/__control/backup/check", new { from = place });
            Assert.Equal(HttpStatusCode.BadRequest, here.StatusCode);
            Assert.Equal("not-empty", (await JsonOf(here)).GetProperty("reason").GetString());
        }

        // A new computer: checked by its runtime, copied in while nothing runs, then started.
        var fresh = Directory.CreateTempSubdirectory("bohm-fresh-").FullName;
        string checkedCopy;
        await using (var empty = await RunningHost.StartAsync())
        {
            using var check = await PostAsync(empty, "/__control/backup/check", new { from = place });
            HttpAssert.Status(HttpStatusCode.OK, check);
            checkedCopy = (await JsonOf(check)).GetProperty("folder").GetString()!;
        }

        foreach (var file in Directory.EnumerateFiles(checkedCopy, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(checkedCopy, file);
            if (relative == "backup.json") continue;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(fresh, relative))!);
            File.Copy(file, Path.Combine(fresh, relative));
        }

        await using var restored = await RunningHost.StartAsync(fresh);
        var app = Assert.Single(await restored.Catalog.ListAsync(Cancel));
        Assert.Equal(id, app.Id);
        Assert.Contains("Road repair", (await restored.LoadAsync(id)).Items, StringComparison.Ordinal);
        Assert.Equal(2, (await restored.Catalog.ListRevisionsAsync(id, Cancel)).Count);
        Assert.True(File.Exists(Path.Combine(fresh, "providers.json")));
        Assert.Equal("""{"language":"ko"}""", File.ReadAllText(Path.Combine(fresh, "shell", "settings.json")));
    }

    [Fact]
    public async Task A_copy_that_no_longer_reads_as_written_is_refused()
    {
        var place = Directory.CreateTempSubdirectory("bohm-backups-").FullName;
        var (host, _) = await UsedAsync();
        string copy;
        await using (host)
        {
            using var made = await PostAsync(host, "/__control/backup", new { to = place });
            copy = (await JsonOf(made)).GetProperty("folder").GetString()!;
        }

        File.AppendAllText(Directory.EnumerateFiles(Path.Combine(copy, "adopted"), "app.html", SearchOption.AllDirectories).First(), "changed");
        await using var empty = await RunningHost.StartAsync();
        using var check = await PostAsync(empty, "/__control/backup/check", new { from = copy });
        Assert.Equal(HttpStatusCode.BadRequest, check.StatusCode);
        Assert.Equal("damaged", (await JsonOf(check)).GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Copies_other_people_keep_in_the_same_folder_are_neither_shown_as_ones_own_nor_removed()
    {
        var place = Directory.CreateTempSubdirectory("bohm-backups-").FullName;
        var (other, _) = await UsedAsync();
        string theirs, theirsBefore;
        await using (other)
        {
            theirs = (await JsonOf(await PostAsync(other, "/__control/backup", new { to = place }))).GetProperty("folder").GetString()!;

            // One of theirs from before copies said who made them.
            theirsBefore = Path.Combine(place, "2020-01-01 090000");
            Directory.Move(theirs, theirsBefore);
            var list = Path.Combine(theirsBefore, "backup.json");
            var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(list))!.AsObject();
            Assert.True(manifest.Remove("owner"));
            File.WriteAllText(list, manifest.ToJsonString());
            Assert.Equal(theirsBefore, (await LatestAsync(other, place)).GetProperty("folder").GetString());   // still theirs: it holds their application
            theirs = (await JsonOf(await PostAsync(other, "/__control/backup", new { to = place }))).GetProperty("folder").GetString()!;
        }

        var (mine, _) = await UsedAsync();
        await using (mine)
        {
            Assert.Equal(JsonValueKind.Null, (await LatestAsync(mine, place)).ValueKind);
            var made = new List<string>();
            for (var i = 0; i < ControlPlaneBackupsKept + 2; i++)
                made.Add((await JsonOf(await PostAsync(mine, "/__control/backup", new { to = place }))).GetProperty("folder").GetString()!);
            Assert.True(Directory.Exists(theirs) && Directory.Exists(theirsBefore));
            Assert.Equal(ControlPlaneBackupsKept, made.Count(Directory.Exists));
            Assert.Contains((await LatestAsync(mine, place)).GetProperty("folder").GetString(), made);
            Assert.False(File.Exists(Path.Combine(made[^1], "backup-owner")));
        }
    }

    private static async Task<JsonElement> LatestAsync(RunningHost host, string place) =>
        (await JsonOf(await GetAsync(host, "/__control/backup?at=" + Uri.EscapeDataString(place)))).GetProperty("latest");

    [Fact]
    public async Task A_place_inside_the_data_root_is_refused_and_only_the_newest_copies_are_kept()
    {
        var (host, _) = await UsedAsync();
        await using (host)
        {
            using var inside = await PostAsync(host, "/__control/backup", new { to = host.DataRoot });
            Assert.Equal("inside", (await JsonOf(inside)).GetProperty("reason").GetString());

            var place = Directory.CreateTempSubdirectory("bohm-backups-").FullName;
            Directory.CreateDirectory(Path.Combine(place, "my photos"));   // the person's own folder there is never touched
            // Nine older ones of its own.
            for (var i = 0; i < 9; i++)
            {
                var made = (await JsonOf(await PostAsync(host, "/__control/backup", new { to = place }))).GetProperty("folder").GetString()!;
                Directory.Move(made, Path.Combine(place, $"2020-01-0{i + 1} 090000"));
            }

            HttpAssert.Status(HttpStatusCode.OK, await PostAsync(host, "/__control/backup", new { to = place }));
            var left = Directory.EnumerateDirectories(place).Select(Path.GetFileName).ToList();
            Assert.Contains("my photos", left);
            Assert.Equal(ControlPlaneBackupsKept + 1, left.Count);
            Assert.DoesNotContain("2020-01-03 090000", left);
            Assert.Contains("2020-01-04 090000", left);
        }
    }

    private const int ControlPlaneBackupsKept = 7;
}
