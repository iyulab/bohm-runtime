using System.Net;
using System.Text;
using System.Text.Json;

namespace Bohm.Runtime.Tests.Host;

/// <summary>
/// Exporting one application: its folder, as it is, copied to a folder the caller names — the data
/// checkpointed first so the copy reads without replaying operations, the original unchanged.
/// </summary>
public sealed class AppExportTests : IAsyncLifetime
{
    private RunningHost _host = null!;
    private string _out = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await RunningHost.StartAsync();
        _out = Directory.CreateTempSubdirectory("bohm-export-").FullName;
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        Directory.Delete(_out, recursive: true);
    }

    [Fact]
    public async Task The_folder_is_copied_as_it_is_with_the_data_in_its_snapshot()
    {
        var id = await _host.AdoptAsync("<!doctype html><title>Books</title>");
        var page = await _host.LoadAsync(id);
        using (var wrote = await _host.PostStorageAsync(id, page, """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"books","value":"[1,2]"}]}""")) HttpAssert.Status(HttpStatusCode.OK, wrote);
        var target = Path.Combine(_out, "Books (Bohm)");

        using var response = await ExportAsync(id, target);

        HttpAssert.Status(HttpStatusCode.OK, response);
        Assert.Equal(target, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("path").GetString());
        var original = Path.Combine(_host.DataRoot, "adopted", id);
        Assert.Equal(File.ReadAllBytes(Path.Combine(original, "app.html")), File.ReadAllBytes(Path.Combine(target, "app.html")));
        Assert.Equal(id, JsonDocument.Parse(File.ReadAllBytes(Path.Combine(target, "app.json"))).RootElement.GetProperty("id").GetString());
        var snapshot = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(target, "storage", "local.json"))).RootElement;
        Assert.Contains("[1,2]", snapshot.GetRawText(), StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateDirectories(_out, "*.partial-*"));

        // The application keeps working where it was.
        using (var again = await _host.PostStorageAsync(id, page, """{"tab":"TAB","ops":[{"seq":2,"op":"set","key":"more","value":"x"}]}""")) HttpAssert.Status(HttpStatusCode.OK, again);
    }

    [Fact]
    public async Task Nothing_is_overwritten()
    {
        var id = await _host.AdoptAsync("<p>x</p>");
        var target = Path.Combine(_out, "taken");
        Directory.CreateDirectory(target);
        await File.WriteAllTextAsync(Path.Combine(target, "mine.txt"), "keep me", TestContext.Current.CancellationToken);

        using var response = await ExportAsync(id, target);

        HttpAssert.Status(HttpStatusCode.Conflict, response);
        Assert.Equal(["mine.txt"], Directory.EnumerateFileSystemEntries(target).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("relative/folder")]
    [InlineData("")]
    public async Task Only_a_full_path_is_accepted(string target)
    {
        var id = await _host.AdoptAsync("<p>x</p>");

        using var response = await ExportAsync(id, target);

        HttpAssert.Status(HttpStatusCode.BadRequest, response);
    }

    [Fact]
    public async Task A_missing_parent_folder_or_an_unknown_app_is_refused()
    {
        var id = await _host.AdoptAsync("<p>x</p>");

        using (var noParent = await ExportAsync(id, Path.Combine(_out, "no", "such", "place"))) HttpAssert.Status(HttpStatusCode.Conflict, noParent);
        using (var unknown = await ExportAsync(new string('b', 32), Path.Combine(_out, "x"))) HttpAssert.Status(HttpStatusCode.NotFound, unknown);
    }

    [Fact]
    public async Task A_folder_this_computer_will_not_let_it_write_to_is_said_so_for_each_way_out()
    {
        var id = await _host.AdoptAsync("<!doctype html><title>Kept</title>");
        var page = await _host.LoadAsync(id);
        // A record, so that the tables have something to write.
        using (var wrote = await _host.PostStorageAsync(id, page, """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"books","value":"[{\"title\":\"A\"}]"}]}""")) HttpAssert.Status(HttpStatusCode.OK, wrote);
        var closed = Directory.CreateDirectory(Path.Combine(_out, "closed")).FullName;
        DenyWriting(closed);
        if (WritingIsStillAllowed(closed))
        {
            AllowWriting(closed);
            Assert.Skip("This process is not held back by the folder's permissions (root, or a Windows backup/restore privilege such as Git Bash's), so a refused folder cannot be made here.");
        }

        try
        {
            foreach (var (route, target) in new[]
                     {
                         ($"apps/{id}/export", Path.Combine(closed, "Kept (Bohm)")),
                         ($"apps/{id}/tables", Path.Combine(closed, "Kept tables")),
                         ($"apps/{id}/package?data=none", Path.Combine(closed, "Kept.bohm")),
                     })
            {
                using var response = await _host.ControlClient().PostAsync($"/__control/{route}", new StringContent(target, Encoding.UTF8));
                HttpAssert.Status(HttpStatusCode.Conflict, response);
                Assert.Equal("not-writable", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("reason").GetString());
            }
        }
        finally
        {
            AllowWriting(closed);
        }
    }

    // Whether this process can still make something in a folder that DenyWriting closed — it can when it is root or holds a backup/restore privilege.
    private static bool WritingIsStillAllowed(string folder)
    {
        try
        {
            var probe = Path.Combine(folder, "probe-" + Guid.NewGuid().ToString("n")[..8]);
            Directory.CreateDirectory(probe);
            Directory.Delete(probe);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    // A folder the person may read but not write to: no write permission for anyone (Unix), or a denied write for this user (Windows).
    private static void DenyWriting(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            var acl = new DirectoryInfo(folder).GetAccessControl();
            acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
                System.Security.AccessControl.FileSystemRights.CreateDirectories | System.Security.AccessControl.FileSystemRights.CreateFiles,
                System.Security.AccessControl.AccessControlType.Deny));
            new DirectoryInfo(folder).SetAccessControl(acl);
        }
        else
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
    }

    private static void AllowWriting(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            var acl = new DirectoryInfo(folder).GetAccessControl();
            acl.PurgeAccessRules(System.Security.Principal.WindowsIdentity.GetCurrent().User!);
            new DirectoryInfo(folder).SetAccessControl(acl);
        }
        else
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task An_archived_app_can_be_exported_too()
    {
        var id = await _host.AdoptAsync("<p>put away</p>");
        using (var archived = await _host.ControlClient().PostAsync($"/__control/apps/{id}/archive", null)) HttpAssert.Status(HttpStatusCode.OK, archived);

        using var response = await ExportAsync(id, Path.Combine(_out, "archived"));

        HttpAssert.Status(HttpStatusCode.OK, response);
        Assert.True(File.Exists(Path.Combine(_out, "archived", "app.html")));
    }

    [Fact]
    public async Task An_exported_folder_is_taken_in_on_another_computer_as_the_same_app_with_its_data()
    {
        var id = await _host.AdoptAsync("<!doctype html><title>Books</title>");
        var page = await _host.LoadAsync(id);
        using (var wrote = await _host.PostStorageAsync(id, page, """{"tab":"TAB","ops":[{"seq":1,"op":"set","key":"books","value":"[1,2]"}]}""")) HttpAssert.Status(HttpStatusCode.OK, wrote);
        var folder = Path.Combine(_out, "Books (Bohm)");
        using (var exported = await ExportAsync(id, folder)) HttpAssert.Status(HttpStatusCode.OK, exported);
        var usageBefore = await _host.ControlClient().GetStringAsync($"/__control/apps/{id}/usage");

        await using var other = await RunningHost.StartAsync();
        using var imported = await ImportAsync(other, folder);

        HttpAssert.Status(HttpStatusCode.Created, imported);
        Assert.Equal(id, JsonDocument.Parse(await imported.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString());
        Assert.Contains("[1,2]", (await other.LoadAsync(id)).Items, StringComparison.Ordinal);
        Assert.Equal(usageBefore, await other.ControlClient().GetStringAsync($"/__control/apps/{id}/usage"));
        Assert.True(File.Exists(Path.Combine(folder, "app.html")), "the exported folder is only read");
    }

    [Fact]
    public async Task An_app_that_is_already_here_is_not_replaced()
    {
        var id = await _host.AdoptAsync("<p>x</p>");
        var folder = Path.Combine(_out, "x");
        using (var exported = await ExportAsync(id, folder)) HttpAssert.Status(HttpStatusCode.OK, exported);
        await File.WriteAllTextAsync(Path.Combine(folder, "app.html"), "<p>changed elsewhere</p>", TestContext.Current.CancellationToken);

        using var imported = await ImportAsync(_host, folder);

        HttpAssert.Status(HttpStatusCode.Conflict, imported);
        Assert.Equal("<p>x</p>", await File.ReadAllTextAsync(Path.Combine(_host.DataRoot, "adopted", id, "app.html"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_folder_that_is_not_an_app_is_refused()
    {
        var plain = Path.Combine(_out, "photos");
        Directory.CreateDirectory(plain);
        await File.WriteAllTextAsync(Path.Combine(plain, "app.json"), "{\"format\":\"something/0\"}", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(plain, "app.html"), "<p>", TestContext.Current.CancellationToken);

        using (var notApp = await ImportAsync(_host, plain)) HttpAssert.Status(HttpStatusCode.BadRequest, notApp);
        using (var missing = await ImportAsync(_host, Path.Combine(_out, "nothing"))) HttpAssert.Status(HttpStatusCode.BadRequest, missing);
        using (var relative = await ImportAsync(_host, "photos")) HttpAssert.Status(HttpStatusCode.BadRequest, relative);
    }

    [Fact]
    public async Task An_app_removed_and_taken_in_again_is_reported_once()
    {
        var id = await _host.AdoptAsync("<p>again</p>");
        var folder = Path.Combine(_out, "again");
        using (var exported = await ExportAsync(id, folder)) HttpAssert.Status(HttpStatusCode.OK, exported);
        await using var host = await RunningHost.StartAsync(configure: o => o with { Discard = (f, _) => { Directory.Delete(f, true); return Task.CompletedTask; } });
        using (var imported = await ImportAsync(host, folder)) HttpAssert.Status(HttpStatusCode.Created, imported);
        using (var archived = await host.ControlClient().PostAsync($"/__control/apps/{id}/archive", null)) HttpAssert.Status(HttpStatusCode.OK, archived);
        using (var removed = await host.ControlClient().DeleteAsync($"/__control/apps/{id}")) HttpAssert.Status(HttpStatusCode.OK, removed);
        using (var back = await ImportAsync(host, folder)) HttpAssert.Status(HttpStatusCode.Created, back);

        var report = JsonDocument.Parse(await host.ControlClient().GetStringAsync("/__control/usage-report")).RootElement;
        Assert.Single(report.GetProperty("apps").EnumerateArray(), a => a.GetProperty("id").GetString() == id);
    }

    private static Task<HttpResponseMessage> ImportAsync(RunningHost host, string folder) =>
        host.ControlClient().PostAsync("/__control/apps/import", new StringContent(folder, Encoding.UTF8));

    // IndexedDB is the browser's, not the runtime's: the page mirrors it into the folder, so a copy carries it. Only this computer
    // knows its browser storage already holds it — a copy leaves that note out, and where the copy is taken in the application's
    // databases are filled from the folder, once, before it runs.
    [Fact]
    public async Task What_a_page_keeps_in_IndexedDB_goes_with_a_copy_and_is_put_back_first_where_the_copy_is_taken_in()
    {
        var id = await _host.AdoptAsync("<!doctype html><title>Lockers</title><script>indexedDB.open('lockers', 1);</script>");
        const string mirror = """{"databases":[{"name":"lockers","version":1,"stores":[{"name":"rows","keyPath":"id","autoIncrement":false,"indexes":[],"records":[["a1",{"id":"a1","who":"Kim"}]]}]}]}""";
        using var app = _host.ClientForApp(id);
        using (var page = await app.GetAsync("/", TestContext.Current.CancellationToken))
        {
            var html = await page.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.Contains("\"mirrorStores\":true", html, StringComparison.Ordinal);
        }

        using (var refused = await app.PostAsync("/__bohm/stores", new StringContent(mirror, Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken))
            HttpAssert.Status(HttpStatusCode.Forbidden, refused); // not from the page's own script
        using (var kept = await SendFromPageAsync(app, "/__bohm/stores", mirror))
            HttpAssert.Status(HttpStatusCode.NoContent, kept);
        var folder = Path.Combine(_host.DataRoot, "adopted", id);
        Assert.Equal(mirror, await File.ReadAllTextAsync(Path.Combine(folder, "browser-stores.json"), TestContext.Current.CancellationToken));

        var target = Path.Combine(_out, "Lockers (Bohm)");
        using (var exported = await ExportAsync(id, target)) HttpAssert.Status(HttpStatusCode.OK, exported);
        Assert.True(File.Exists(Path.Combine(target, "browser-stores.json")));
        Assert.False(File.Exists(Path.Combine(target, "browser-stores.here")));

        // As the copy taken in on another computer: the folder has the mirror, not the note.
        File.Delete(Path.Combine(folder, "browser-stores.here"));
        using (var first = await app.GetAsync("/", TestContext.Current.CancellationToken))
        {
            var html = await first.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.Contains("/__bohm/stores/restored", html, StringComparison.Ordinal);
            Assert.Contains("\"who\":\"Kim\"", html, StringComparison.Ordinal);
            Assert.DoesNotContain("indexedDB.open('lockers', 1)", html, StringComparison.Ordinal);
        }
        using (var early = await SendFromPageAsync(app, "/__bohm/stores", """{"databases":[]}"""))
            HttpAssert.Status(HttpStatusCode.Conflict, early); // a page that started empty does not replace the copy
        using (var restored = await SendFromPageAsync(app, "/__bohm/stores/restored", ""))
            HttpAssert.Status(HttpStatusCode.NoContent, restored);
        using (var then = await app.GetAsync("/", TestContext.Current.CancellationToken))
            Assert.Contains("indexedDB.open('lockers', 1)", await then.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    private static Task<HttpResponseMessage> SendFromPageAsync(HttpClient app, string path, string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Bohm-Request", "1");
        return app.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private Task<HttpResponseMessage> ExportAsync(string id, string target) =>
        _host.ControlClient().PostAsync($"/__control/apps/{id}/export", new StringContent(target, Encoding.UTF8));
}
