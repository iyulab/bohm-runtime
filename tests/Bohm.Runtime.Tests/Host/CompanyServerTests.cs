using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Bohm.Runtime.Host;
using Bohm.Runtime.Host.Sharing;
using Microsoft.Extensions.DependencyInjection;

namespace Bohm.Runtime.Tests.Host;

/// <summary>A runtime run as an organization's server, and a desktop runtime that connects to it.</summary>
public sealed class CompanyServerTests
{
    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static Task<RunningHost> StartServerAsync(string? dataRoot = null, int port = 0, TimeProvider? time = null) =>
        RunningHost.StartAsync(dataRoot, configure: o => o with
        {
            Server = new CompanyServerOptions { Port = port, Address = IPAddress.Loopback, Name = "Test server", Time = time ?? TimeProvider.System },
        });

    private static HttpClient NetworkClient(RunningHost server, string? host = null)
    {
        var client = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{server.NetworkPort}/"),
        };
        if (host is not null) client.DefaultRequestHeaders.Host = host;
        return client;
    }

    private static async Task<string> AdminCookieAsync(RunningHost server)
    {
        using var client = NetworkClient(server);
        var token = server.Services.GetRequiredService<CompanyServer>().AdminToken;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/__share/v1/admin/session") { Content = JsonContent.Create(new { token }) };
        request.Headers.Add("X-Bohm-Request", "1");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        return response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
    }

    private static async Task<string> CodeAsync(RunningHost server)
    {
        using var client = NetworkClient(server);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/__share/v1/admin");
        request.Headers.Add("Cookie", await AdminCookieAsync(server));
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        using var view = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return view.RootElement.GetProperty("code").GetString()!;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> ConnectAsync(RunningHost desktop, string connection, string name = "Kim")
    {
        using var client = desktop.ControlClient();
        using var response = await client.PostAsync("/__control/sharing/server",
            new StringContent(JsonSerializer.Serialize(new { connection, name }), Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.Clone());
    }

    private static async Task<JsonElement> StatusAsync(RunningHost desktop)
    {
        using var client = desktop.ControlClient();
        return JsonDocument.Parse(await client.GetStringAsync("/__control/sharing/server", TestContext.Current.CancellationToken)).RootElement.Clone();
    }

    [Fact]
    public async Task The_network_listener_never_reaches_the_control_api_or_an_applications_origin()
    {
        await using var server = await StartServerAsync();
        var appId = await server.AdoptAsync("<!doctype html><title>Private</title><p>not shared</p>");

        using (var control = NetworkClient(server, "127.0.0.1"))
        {
            control.DefaultRequestHeaders.Authorization = new("Bearer", RunningHost.Secret);
            using var health = await control.GetAsync("/__control/health", TestContext.Current.CancellationToken);
            Assert.NotEqual(HttpStatusCode.OK, health.StatusCode);
            using var apps = await control.GetAsync("/__control/apps", TestContext.Current.CancellationToken);
            Assert.NotEqual(HttpStatusCode.OK, apps.StatusCode);
        }

        using var asApp = NetworkClient(server, $"{appId}.localhost");
        var page = await asApp.GetStringAsync("/", TestContext.Current.CancellationToken);
        Assert.DoesNotContain("not shared", page, StringComparison.Ordinal);
        using var storage = await asApp.GetAsync("/__bohm/storage", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, storage.StatusCode);
    }

    [Fact]
    public async Task The_administration_view_needs_the_printed_token()
    {
        await using var server = await StartServerAsync();
        using var client = NetworkClient(server);
        using var locked = await client.GetAsync("/__share/v1/admin", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);

        using var wrong = new HttpRequestMessage(HttpMethod.Post, "/__share/v1/admin/session") { Content = JsonContent.Create(new { token = "not-the-token-not-the-token-not-the-token" }) };
        wrong.Headers.Add("X-Bohm-Request", "1");
        using var refused = await client.SendAsync(wrong, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        // Without the header a page on another origin could send, nothing changes.
        using var bare = await client.PostAsync("/__share/v1/admin/code", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, bare.StatusCode);

        Assert.Matches("^BOHM-[A-Z0-9]{4}-[A-Z0-9]{4}-[A-Z0-9]{4}$", await CodeAsync(server));
    }

    [Fact]
    public async Task A_desktop_connects_with_the_code_and_stays_connected_across_a_server_restart()
    {
        var serverRoot = Directory.CreateTempSubdirectory("bohm-server-").FullName;
        int port;
        string code;
        await using var desktop = await RunningHost.StartAsync();
        var server = await StartServerAsync(serverRoot);
        {
            port = server.NetworkPort!.Value;
            code = await CodeAsync(server);
            Assert.Equal("none", (await StatusAsync(desktop)).GetProperty("state").GetString());

            // As the administration page copies it: the code, then the address.
            var (status, view) = await ConnectAsync(desktop, $"{code.ToLowerInvariant()} http://127.0.0.1:{port}");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal("connected", view.GetProperty("state").GetString());
            Assert.Equal("Test server", view.GetProperty("serverName").GetString());
            Assert.Equal("Kim", view.GetProperty("personName").GetString());
            await server.StopKeepingDataAsync();
        }

        Assert.Equal("unreachable", (await StatusAsync(desktop)).GetProperty("state").GetString());

        await using (await StartServerAsync(serverRoot, port))
            Assert.Equal("connected", (await StatusAsync(desktop)).GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_code_that_is_wrong_or_expired_connects_nobody()
    {
        var time = new ManualTime(DateTimeOffset.UtcNow);
        await using var server = await StartServerAsync(time: time);
        await using var desktop = await RunningHost.StartAsync();
        var address = $"http://127.0.0.1:{server.NetworkPort}";

        var (status, refusal) = await ConnectAsync(desktop, $"BOHM-AAAA-BBBB-CCCC {address}");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("code", refusal.GetProperty("reason").GetString());

        var code = await CodeAsync(server);
        time.Now += CompanyServerState.CodeLifetime + TimeSpan.FromMinutes(1);
        Assert.Equal("code", (await ConnectAsync(desktop, $"{code} {address}")).Body.GetProperty("reason").GetString());

        Assert.Equal("no-address", (await ConnectAsync(desktop, code)).Body.GetProperty("reason").GetString());
        Assert.Equal("no-code", (await ConnectAsync(desktop, address)).Body.GetProperty("reason").GetString());
        Assert.Equal("none", (await StatusAsync(desktop)).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Forgetting_the_connection_leaves_nothing_connected()
    {
        await using var server = await StartServerAsync();
        await using var desktop = await RunningHost.StartAsync();
        await ConnectAsync(desktop, $"{await CodeAsync(server)} http://127.0.0.1:{server.NetworkPort}");

        using var client = desktop.ControlClient();
        using var forgotten = await client.DeleteAsync("/__control/sharing/server", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, forgotten.StatusCode);
        Assert.True(await ServerToldAsync(forgotten));
        Assert.Equal("none", (await StatusAsync(desktop)).GetProperty("state").GetString());

        // The server no longer lists the person who left.
        Assert.Empty(await server.Services.GetRequiredService<CompanyServer>().State.DevicesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Disconnecting_while_the_server_is_out_of_reach_disconnects_here_and_tells_the_server_later()
    {
        var serverRoot = Directory.CreateTempSubdirectory("bohm-server-").FullName;
        await using var desktop = await RunningHost.StartAsync();
        var server = await StartServerAsync(serverRoot);
        var port = server.NetworkPort!.Value;
        await ConnectAsync(desktop, $"{await CodeAsync(server)} http://127.0.0.1:{port}");
        await server.StopKeepingDataAsync();

        using var client = desktop.ControlClient();
        using var forgotten = await client.DeleteAsync("/__control/sharing/server", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, forgotten.StatusCode);
        Assert.False(await ServerToldAsync(forgotten));
        Assert.Equal("none", (await StatusAsync(desktop)).GetProperty("state").GetString());

        // Once the server answers again, the next look at the connection tells it, and its list comes true.
        await using var back = await StartServerAsync(serverRoot, port);
        Assert.Single(await back.Services.GetRequiredService<CompanyServer>().State.DevicesAsync(TestContext.Current.CancellationToken));
        Assert.Equal("none", (await StatusAsync(desktop)).GetProperty("state").GetString());
        var devices = back.Services.GetRequiredService<CompanyServer>().State;
        for (var i = 0; i < 50 && (await devices.DevicesAsync(TestContext.Current.CancellationToken)).Count > 0; i++)
            await Task.Delay(100, TestContext.Current.CancellationToken);   // told on the side, not before the answer
        Assert.Empty(await devices.DevicesAsync(TestContext.Current.CancellationToken));
    }

    private static async Task<bool> ServerToldAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.GetProperty("serverTold").GetBoolean();
}
