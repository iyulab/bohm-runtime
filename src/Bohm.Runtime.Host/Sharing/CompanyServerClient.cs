using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Bohm.Runtime.Host.Sharing;

/// <summary>
/// This runtime's connection to an organization's server (see <see cref="CompanyServer"/>), kept in <c>sharing/client.json</c>
/// under the data root. The person pastes the connection text the server's administration page gives — its code and its
/// address — and names themselves once; the server answers with a token that is this runtime's credential from then on.
/// <list type="table">
/// <item><term><c>GET /__control/sharing/server</c></term><description><c>{ state }</c>: <c>none</c> (not connected), or, with
/// <c>{ address, serverName, version, personName }</c>, <c>connected</c> (the server answered just now), <c>unreachable</c> (it did not
/// answer — the connection is kept and tried again next time) or <c>refused</c> (it no longer knows this runtime — connect again).</description></item>
/// <item><term><c>POST /__control/sharing/server</c></term><description><c>{ connection, name }</c> — connects: the view as above, or
/// 400 <c>{ reason }</c>: <c>no-code</c> or <c>no-address</c> (the text lacks one), <c>no-name</c>, <c>code</c> (not a code in force there),
/// <c>unreachable</c>, <c>not-a-server</c> (something else answered).</description></item>
/// <item><term><c>DELETE /__control/sharing/server</c></term><description>Forgets the connection here and tells the server this computer
/// leaves: <c>{ serverTold }</c>. A server out of reach is told the next time this runtime asks after a connection (the leaving is kept in
/// <c>sharing/leaving.json</c> until then), so its list of connected people comes true again.</description></item>
/// </list>
/// </summary>
internal sealed partial class CompanyServerClient(RuntimeHostOptions options, IHttpClientFactory clients) : IDisposable
{
    public const string ClientName = "company-server";

    private readonly string _path = Path.Combine(options.DataRoot, "sharing", "client.json");
    private readonly string _leavingPath = Path.Combine(options.DataRoot, "sharing", "leaving.json");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _finishingLeave;

    [GeneratedRegex(@"https?://[^\s<>""']+", RegexOptions.IgnoreCase)]
    private static partial Regex AddressPattern();

    [GeneratedRegex(@"BOHM[\s-]*[A-Z0-9]{4}[\s-]*[A-Z0-9]{4}[\s-]*[A-Z0-9]{4}", RegexOptions.IgnoreCase)]
    private static partial Regex CodePattern();

    public void Dispose() => _gate.Dispose();

    public async Task HandleAsync(HttpContext context)
    {
        var response = context.Response;
        var cancel = context.RequestAborted;
        switch (context.Request.Method)
        {
            case "GET":
                await response.WriteAsJsonAsync(await ViewAsync(cancel).ConfigureAwait(false), SharingJson.Default.View, cancellationToken: cancel).ConfigureAwait(false);
                break;
            case "POST":
                ConnectRequest? asked;
                try
                {
                    asked = await JsonSerializer.DeserializeAsync(context.Request.Body, SharingJson.Default.ConnectRequest, cancel).ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    asked = null;
                }

                var (view, reason) = await ConnectAsync(asked?.Connection, asked?.Name, cancel).ConfigureAwait(false);
                if (reason is not null)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    await response.WriteAsJsonAsync(new Refusal(reason), SharingJson.Default.Refusal, cancellationToken: cancel).ConfigureAwait(false);
                    break;
                }

                await response.WriteAsJsonAsync(view!, SharingJson.Default.View, cancellationToken: cancel).ConfigureAwait(false);
                break;
            case "DELETE":
                var told = true;
                if (await ReadAsync(_path, cancel).ConfigureAwait(false) is { } leaving)
                {
                    told = await LeaveAsync(leaving, cancel).ConfigureAwait(false);
                    if (!told) await WriteAsync(_leavingPath, leaving, cancel).ConfigureAwait(false);
                }

                await DeleteAsync(_path, cancel).ConfigureAwait(false);
                await response.WriteAsJsonAsync(new Left(told), SharingJson.Default.Left, cancellationToken: cancel).ConfigureAwait(false);
                break;
            default:
                response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                break;
        }
    }

    /// <summary>The connection kept on this computer — address, token and the person's name — without asking the server.</summary>
    internal Task<Stored?> ConnectionAsync(CancellationToken cancel) => ReadAsync(_path, cancel);

    /// <summary>Where the connection stands now: the server is asked, briefly.</summary>
    public async Task<View> ViewAsync(CancellationToken cancel)
    {
        FinishLeavingOnTheSide();
        if (await ReadAsync(_path, cancel).ConfigureAwait(false) is not { } stored) return new View("none", null, null, null, null);
        using var client = clients.CreateClient(ClientName);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(stored.Address), "/__share/v1/hello"));
            request.Headers.Authorization = new("Bearer", stored.Token);
            using var answer = await client.SendAsync(request, cancel).ConfigureAwait(false);
            if (answer.StatusCode == HttpStatusCode.Unauthorized) return ViewOf("refused", stored);
            if (!answer.IsSuccessStatusCode) return ViewOf("unreachable", stored);
            var hello = await answer.Content.ReadFromJsonAsync(SharingJson.Default.HelloAnswer, cancel).ConfigureAwait(false);
            if (hello is null) return ViewOf("unreachable", stored);
            if (hello.ServerName != stored.ServerName || hello.Version != stored.Version)
                await WriteAsync(_path, stored with { ServerName = hello.ServerName, Version = hello.Version }, cancel).ConfigureAwait(false);
            return new View("connected", stored.Address, hello.ServerName, hello.Version, hello.PersonName);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException && !cancel.IsCancellationRequested)
        {
            return ViewOf("unreachable", stored);
        }
    }

    /// <summary>
    /// Tells the server this computer leaves, so the server's list of connected people stays true. False while the server is out
    /// of reach; a server that no longer knows the token has nothing to forget, which counts as told.
    /// </summary>
    private async Task<bool> LeaveAsync(Stored stored, CancellationToken cancel)
    {
        using var client = clients.CreateClient(ClientName);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, new Uri(new Uri(stored.Address), "/__share/v1/pair"));
            request.Headers.Authorization = new("Bearer", stored.Token);
            request.Headers.Add("X-Bohm-Request", "1");
            using var answer = await client.SendAsync(request, cancel).ConfigureAwait(false);
            return answer.IsSuccessStatusCode || answer.StatusCode == HttpStatusCode.Unauthorized;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancel.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// Tries a leaving still to tell on the side, one try at a time: a server that stays out of reach must not slow every look at
    /// the connection, nor a connection to another server.
    /// </summary>
    private void FinishLeavingOnTheSide()
    {
        if (Interlocked.Exchange(ref _finishingLeave, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await FinishLeavingAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref _finishingLeave, 0);
            }
        }, CancellationToken.None);
    }

    /// <summary>Tells a server that was out of reach when the person disconnected, once it answers.</summary>
    private async Task FinishLeavingAsync(CancellationToken cancel)
    {
        try
        {
            if (await ReadAsync(_leavingPath, cancel).ConfigureAwait(false) is { } leaving && await LeaveAsync(leaving, cancel).ConfigureAwait(false))
                await DeleteAsync(_leavingPath, cancel).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // Tried again at the next look.
        }
    }

    private static View ViewOf(string state, Stored stored) => new(state, stored.Address, stored.ServerName, stored.Version, stored.PersonName);

    private async Task<(View? View, string? Reason)> ConnectAsync(string? connection, string? name, CancellationToken cancel)
    {
        FinishLeavingOnTheSide();
        connection ??= "";
        if (CompanyServerState.NormalizeCode(CodePattern().Match(connection).Value) is not { } code) return (null, "no-code");
        if (AddressOf(AddressPattern().Match(connection).Value) is not { } address) return (null, "no-address");
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 80) return (null, "no-name");

        using var client = clients.CreateClient(ClientName);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(address), "/__share/v1/pair"))
            {
                Content = JsonContent.Create(new CompanyServer.PairRequest(code, name), SharingJson.Default.PairRequest),
            };
            request.Headers.Add("X-Bohm-Request", "1");
            using var answer = await client.SendAsync(request, cancel).ConfigureAwait(false);
            if (answer.StatusCode == HttpStatusCode.Forbidden) return (null, "code");
            if (answer.StatusCode == HttpStatusCode.TooManyRequests) return (null, "code");
            if (!answer.IsSuccessStatusCode) return (null, "not-a-server");
            var paired = await answer.Content.ReadFromJsonAsync(SharingJson.Default.PairAnswer, cancel).ConfigureAwait(false);
            if (paired?.Token is not { Length: > 0 }) return (null, "not-a-server");
            var stored = new Stored(address, paired.Token, paired.ServerName, paired.Version, name, DateTimeOffset.UtcNow);
            await WriteAsync(_path, stored, cancel).ConfigureAwait(false);
            return (new View("connected", address, paired.ServerName, paired.Version, name), null);
        }
        catch (JsonException)
        {
            return (null, "not-a-server");
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancel.IsCancellationRequested)
        {
            return (null, "unreachable");
        }
    }

    /// <summary>The server's address as <c>scheme://host:port</c>, or <see langword="null"/> for text that is not one.</summary>
    internal static string? AddressOf(string? text)
    {
        if (!Uri.TryCreate(text?.TrimEnd('/', '.', ',', ')'), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return null;
        return uri.GetLeftPart(UriPartial.Authority);
    }

    private async Task<Stored?> ReadAsync(string path, CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path)) return null;
            await using var file = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync(file, SharingJson.Default.ClientStored, cancel).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task DeleteAsync(string path, CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            File.Delete(path);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WriteAsync(string path, Stored stored, CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            await using (var file = File.Create(temporary))
                await JsonSerializer.SerializeAsync(file, stored, SharingJson.Default.ClientStored, cancel).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal sealed record Stored(string Address, string Token, string? ServerName, string? Version, string PersonName, DateTimeOffset ConnectedAt);

    internal sealed record View(string State, string? Address, string? ServerName, string? Version, string? PersonName);

    internal sealed record ConnectRequest(string? Connection, string? Name);

    internal sealed record Refusal(string Reason);

    /// <summary>What disconnecting answers: whether the server heard this computer leave (else it is told when it next answers).</summary>
    internal sealed record Left(bool ServerTold);
}
