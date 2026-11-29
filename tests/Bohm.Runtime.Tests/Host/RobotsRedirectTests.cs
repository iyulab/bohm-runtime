using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Bohm.Runtime.Host.Agent;

namespace Bohm.Runtime.Tests.Host;

/// <summary>
/// How robots.txt redirects are followed, with the handler the runtime really uses and real local servers:
/// a redirect to another host is followed, and a redirect still standing after five counts as no file.
/// </summary>
public sealed class RobotsRedirectTests : IAsyncLifetime
{
    private RunningHost _host = null!;
    private readonly List<HttpListener> _servers = [];

    public async ValueTask InitializeAsync() =>
        _host = await RunningHost.StartAsync(configure: o => o with { RobotsHttpHandler = RobotsPolicy.CreateHandler });

    public async ValueTask DisposeAsync()
    {
        foreach (var server in _servers) server.Close();
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task A_redirect_to_another_host_is_followed_and_its_rules_apply()
    {
        var rules = Serve("localhost", _ => (HttpStatusCode.OK, null, "User-agent: *\nDisallow: /board\n"));
        var site = Serve("127.0.0.1", _ => (HttpStatusCode.MovedPermanently, $"{rules}/robots.txt", ""));

        var refused = await CheckAsync($"{site}/board");

        Assert.False(refused.GetProperty("allowed").GetBoolean());
        Assert.Equal("disallowed", refused.GetProperty("reason").GetString());
        Assert.Equal("Disallow: /board", refused.GetProperty("rule").GetString());
    }

    [Fact]
    public async Task A_redirect_still_standing_after_five_counts_as_no_file()
    {
        var hops = 0;
        var site = "";
        site = Serve("127.0.0.1", _ => (HttpStatusCode.Found, $"{site}/robots.txt?hop={Interlocked.Increment(ref hops)}", ""));

        var verdict = await CheckAsync($"{site}/board");

        Assert.True(verdict.GetProperty("allowed").GetBoolean());
        Assert.Equal(6, hops);   // the first request and five followed redirects
    }

    private async Task<JsonElement> CheckAsync(string url) =>
        JsonDocument.Parse(await _host.ControlClient().GetStringAsync($"/__control/web/robots?url={Uri.EscapeDataString(url)}")).RootElement;

    /// <summary>A local server on <paramref name="host"/> answering every request; returns its origin.</summary>
    private string Serve(string host, Func<HttpListenerRequest, (HttpStatusCode Status, string? Location, string Body)> answer)
    {
        var port = FreePort();
        var origin = $"http://{host}:{port}";
        var server = new HttpListener();
        server.Prefixes.Add($"{origin}/");
        server.Start();
        _servers.Add(server);
        _ = Task.Run(async () =>
        {
            while (server.IsListening)
            {
                HttpListenerContext context;
                try { context = await server.GetContextAsync(); }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
                var (status, location, body) = answer(context.Request);
                context.Response.StatusCode = (int)status;
                if (location is not null) context.Response.RedirectLocation = location;
                var bytes = Encoding.UTF8.GetBytes(body);
                context.Response.ContentType = "text/plain";
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
        });
        return origin;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
