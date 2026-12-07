using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;

namespace Bohm.Runtime.Host.Sharing;

/// <summary>
/// What the runtime answers on the local network when it runs as an organization's server. Only connections that arrived
/// on that listener reach here (<see cref="IsNetworkConnection"/>), and nothing else answers them: the control API and
/// applications' loopback origins cannot be named from the network, whatever Host header a request carries.
/// <list type="table">
/// <item><term><c>GET /</c></term><description>The administration page (its words are chosen by the browser's language).</description></item>
/// <item><term><c>POST /__share/v1/admin/session</c></term><description><c>{ token }</c> — the administration token the server printed
/// at start; answers 204 with a session cookie, 403 otherwise.</description></item>
/// <item><term><c>GET /__share/v1/admin</c> · <c>POST /__share/v1/admin/code</c></term><description>For an administration session:
/// what the page shows — the connection code in force (the second makes a new one) and the connected people.</description></item>
/// <item><term><c>POST /__share/v1/pair</c></term><description><c>{ code, name }</c> — a desktop runtime connects with a code in
/// force and the name its person goes by: <c>{ token, serverName, version }</c>, the token its bearer credential from then on.
/// 403 <c>{ reason: "code" }</c> for a code not in force; 429 after too many wrong codes from one address.</description></item>
/// <item><term><c>DELETE /__share/v1/pair</c></term><description>A connected desktop (bearer token) leaves: the server forgets it (204).</description></item>
/// <item><term><c>GET /__share/v1/hello</c></term><description>For a connected desktop (bearer token): <c>{ serverName, version, personName }</c>;
/// 401 for a token this server does not know (it was forgotten, or the data folder was replaced).</description></item>
/// </list>
/// Requests that change something must carry <c>X-Bohm-Request: 1</c>, which a page on another origin cannot send without asking.
/// </summary>
internal sealed partial class CompanyServer : IDisposable, IAsyncDisposable
{
    private const string AdminCookie = "bohm-admin";
    private const string Policy = "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; connect-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(10);
    private const int FailuresAllowed = 10;

    private readonly CompanyServerOptions _options;
    private readonly CompanyServerState _state;
    private readonly string _dataRoot;
    private readonly string _adminToken;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _adminSessions = new();
    private readonly ConcurrentDictionary<string, List<DateTimeOffset>> _failures = new();

    public CompanyServer(RuntimeHostOptions options)
    {
        _options = options.Server ?? throw new InvalidOperationException("Not a company server.");
        _dataRoot = options.DataRoot;
        _state = new CompanyServerState(options.DataRoot, _options.Time);
        _adminToken = _state.AdminToken();
    }

    /// <summary>The token the administration address carries — said on standard error at every start.</summary>
    public string AdminToken => _adminToken;

    internal CompanyServerState State => _state;

    public static string Version { get; } = typeof(CompanyServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    /// <summary>The key a network connection is marked with, as it is accepted.</summary>
    internal const string ConnectionMark = "bohm.company-server";

    /// <summary>Marks every connection the network listener accepts, so its requests can be told from loopback ones by how they arrived.</summary>
    internal static void Mark(ConnectionContext connection) => connection.Items[ConnectionMark] = true;

    /// <summary>Whether the request arrived on the network listener.</summary>
    public static bool IsNetworkConnection(HttpContext context) =>
        context.Features.Get<IConnectionItemsFeature>()?.Items.ContainsKey(ConnectionMark) == true;

    public async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var cancel = context.RequestAborted;
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        if (_options.Https) response.Headers.StrictTransportSecurity = "max-age=31536000";

        var path = request.Path.Value ?? "/";
        var changes = !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method);
        if (changes && request.Headers["X-Bohm-Request"] != "1" && !IsPreflight(request, path))
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (await HandleAppsAsync(context, path, cancel).ConfigureAwait(false)) return;

        switch (request.Method, path)
        {
            case ("GET" or "HEAD", "/"):
                await WriteResourceAsync(response, "server-admin.html", "text/html; charset=utf-8", cancel).ConfigureAwait(false);
                break;
            case ("GET" or "HEAD", "/__share/admin.js"):
                await WriteResourceAsync(response, "server-admin.js", "text/javascript; charset=utf-8", cancel).ConfigureAwait(false);
                break;
            case ("POST", "/__share/v1/admin/session"):
                await OpenAdminSessionAsync(context, cancel).ConfigureAwait(false);
                break;
            case ("GET", "/__share/v1/admin"):
            case ("POST", "/__share/v1/admin/code"):
                if (!IsAdmin(request))
                {
                    response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                var code = await _state.CurrentCodeAsync(renew: changes, cancel).ConfigureAwait(false);
                var devices = await _state.DevicesAsync(cancel).ConfigureAwait(false);
                await response.WriteAsJsonAsync(new AdminView(_options.Name, Version, _options.Https, code.Code, code.ExpiresAt,
                    devices.Select(d => new AdminDevice(d.PersonName, d.ConnectedAt)).ToList(),
                    [.. (await Apps.ListAsync(cancel).ConfigureAwait(false)).Select(a => new AdminApp(a.Title, a.OwnerName, a.SharedAt, a.Invites.Count(i => i.RevokedAt is null)))]), SharingJson.Default.AdminView, cancellationToken: cancel).ConfigureAwait(false);
                break;
            case ("POST", "/__share/v1/pair"):
                await PairAsync(context, cancel).ConfigureAwait(false);
                break;
            case ("DELETE", "/__share/v1/pair"):
                if (await DeviceAsync(request, cancel).ConfigureAwait(false) is not { } leaving)
                {
                    response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                await _state.ForgetAsync(leaving.Id, cancel).ConfigureAwait(false);
                response.StatusCode = StatusCodes.Status204NoContent;
                break;
            case ("GET", "/__share/v1/hello"):
                if (await DeviceAsync(request, cancel).ConfigureAwait(false) is not { } device)
                {
                    response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                await response.WriteAsJsonAsync(new HelloAnswer(_options.Name, Version, device.PersonName), SharingJson.Default.HelloAnswer, cancellationToken: cancel).ConfigureAwait(false);
                break;
            default:
                response.StatusCode = StatusCodes.Status404NotFound;
                break;
        }
    }

    /// <summary>The device a request's bearer token belongs to, or <see langword="null"/>.</summary>
    internal Task<Device?> DeviceAsync(HttpRequest request, CancellationToken cancel) =>
        request.Headers.Authorization.ToString() is { } header && header.StartsWith("Bearer ", StringComparison.Ordinal) && header.Length > 7
            ? _state.DeviceOfAsync(header[7..].Trim(), cancel)
            : Task.FromResult<Device?>(null);

    private async Task OpenAdminSessionAsync(HttpContext context, CancellationToken cancel)
    {
        var response = context.Response;
        if (TooManyFailures(context))
        {
            response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }

        SessionRequest? asked;
        try
        {
            asked = await JsonSerializer.DeserializeAsync(context.Request.Body, SharingJson.Default.SessionRequest, cancel).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            asked = null;
        }

        if (asked?.Token is not { } token || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(_adminToken)))
        {
            NoteFailure(context);
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var session = CompanyServerState.NewToken();
        _adminSessions[session] = _options.Time.GetUtcNow() + TimeSpan.FromHours(12);
        response.Cookies.Append(AdminCookie, session, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = _options.Https,
            Path = "/",
        });
        response.StatusCode = StatusCodes.Status204NoContent;
    }

    private bool IsAdmin(HttpRequest request) =>
        request.Cookies.TryGetValue(AdminCookie, out var session) && session is not null
        && _adminSessions.TryGetValue(session, out var until) && until > _options.Time.GetUtcNow();

    private async Task PairAsync(HttpContext context, CancellationToken cancel)
    {
        var response = context.Response;
        if (TooManyFailures(context))
        {
            response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }

        PairRequest? asked;
        try
        {
            asked = await JsonSerializer.DeserializeAsync(context.Request.Body, SharingJson.Default.PairRequest, cancel).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            asked = null;
        }

        var name = asked?.Name?.Trim();
        if (asked?.Code is null || string.IsNullOrEmpty(name) || name.Length > 80)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (await _state.PairAsync(asked.Code, name, cancel).ConfigureAwait(false) is not var (_, token))
        {
            NoteFailure(context);
            response.StatusCode = StatusCodes.Status403Forbidden;
            await response.WriteAsync("{\"reason\":\"code\"}", cancel).ConfigureAwait(false);
            return;
        }

        await response.WriteAsJsonAsync(new PairAnswer(token, _options.Name, Version), SharingJson.Default.PairAnswer, cancellationToken: cancel).ConfigureAwait(false);
    }

    private static string Caller(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "";

    private bool TooManyFailures(HttpContext context)
    {
        if (!_failures.TryGetValue(Caller(context), out var times)) return false;
        lock (times)
        {
            times.RemoveAll(t => t < _options.Time.GetUtcNow() - FailureWindow);
            return times.Count >= FailuresAllowed;
        }
    }

    private void NoteFailure(HttpContext context)
    {
        var times = _failures.GetOrAdd(Caller(context), _ => []);
        lock (times) times.Add(_options.Time.GetUtcNow());
    }

    private static async Task WriteResourceAsync(HttpResponse response, string name, string type, CancellationToken cancel, string policy = Policy)
    {
        await using var stream = typeof(CompanyServer).Assembly.GetManifestResourceStream("Bohm.Runtime.Host.Sharing." + name)
            ?? throw new InvalidOperationException($"{name} is not built in.");
        response.ContentType = type;
        response.ContentLength = stream.Length;
        response.Headers.ContentSecurityPolicy = policy;
        if (HttpMethods.IsGet(response.HttpContext.Request.Method)) await stream.CopyToAsync(response.Body, cancel).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _state.Dispose();
        _apps?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _apps = null;
    }

    public async ValueTask DisposeAsync()
    {
        _state.Dispose();
        if (_apps is { } apps) await apps.DisposeAsync().ConfigureAwait(false);
        _apps = null;
    }

    internal sealed record SessionRequest(string? Token);

    internal sealed record AdminDevice(string PersonName, DateTimeOffset ConnectedAt);

    internal sealed record AdminView(string? ServerName, string Version, bool Https, string Code, DateTimeOffset CodeExpiresAt, List<AdminDevice> People, List<AdminApp> Apps);

    /// <summary>An application shared here, as the administrator sees it: its name, who shared it and how many are invited — not what is in it.</summary>
    internal sealed record AdminApp(string Title, string OwnerName, DateTimeOffset SharedAt, int Invited);

    internal sealed record PairRequest(string? Code, string? Name);

    internal sealed record PairAnswer(string Token, string? ServerName, string Version);

    internal sealed record HelloAnswer(string? ServerName, string Version, string PersonName);
}
