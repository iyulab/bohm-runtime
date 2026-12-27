using System.Net;
using System.Net.Sockets;
using Bohm.Runtime.Adoption;
using Bohm.Runtime.Credentials;
using Bohm.Runtime.Host.Credentials;
using Bohm.Runtime.Host.Adoption;
using Bohm.Runtime.Host.Control;
using LocalOrigin.AspNetCore.Previews;
using LocalOrigin.AspNetCore.Storage;
using LocalOrigin.Origins;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using TauriKit.Sidecar.Loopback;

namespace Bohm.Runtime.Host;

/// <summary>Settings for <see cref="RuntimeHost"/>.</summary>
public sealed record RuntimeHostOptions
{
    /// <summary>Directory holding everything the runtime stores. Chosen by whoever starts the runtime.</summary>
    public required string DataRoot { get; init; }

    /// <summary>
    /// Loopback port to listen on. <see langword="null"/> (the default) serves the data root on the
    /// port it was served on last time, choosing and remembering a free one when there is none or it
    /// is taken — see <see cref="RuntimeHost.StartAsync"/>. <c>0</c> lets the operating system choose
    /// every time; any other value is used as given.
    /// </summary>
    public int? Port { get; init; }

    /// <summary>
    /// Secret that control requests must bear (at least <see cref="LoopbackCredentials.MinimumLength"/>
    /// characters). Chosen by whoever starts the runtime, per launch. Without one, the control API does not exist.
    /// </summary>
    public string? ControlSecret { get; init; }

    /// <summary>
    /// Where AI provider keys are kept. Defaults to the Windows Credential Manager on Windows and to
    /// memory elsewhere (a headless deployment supplies its own).
    /// </summary>
    public ICredentialVault? Vault { get; init; }

    /// <summary>
    /// Sends a provider's traffic to another base address instead of the provider itself — a
    /// company gateway that speaks the same API, or a stand-in during tests. Keyed by provider host.
    /// </summary>
    public IReadOnlyDictionary<string, Uri>? LlmEndpoints { get; init; }

    /// <summary>
    /// A model that reads a newly written application once, before it is polished, and says what falls short — its
    /// review goes to the model that polishes it. Asked with the provider's connected key; when the key is missing or
    /// the review cannot be had, the application is polished without one. <see langword="null"/> (the default): no review.
    /// </summary>
    internal Llm.EditModelChoice? ReviewModel { get; init; }

    /// <summary>
    /// The base address of the Bohm cloud, whose account pays for a model with its credits (<see cref="Llm.CloudAccount"/>).
    /// <see langword="null"/> (the default): no account can be chosen, and nothing is ever sent there.
    /// </summary>
    public Uri? CloudEndpoint { get; init; }

    /// <summary>
    /// The client the Bohm account signs in as at the identity service the cloud names (<see cref="Llm.CloudAccount"/>) —
    /// <see langword="null"/> (the default): Bohm's own, <see cref="Llm.CloudAccount.DefaultClientId"/>.
    /// </summary>
    public string? CloudClientId { get; init; }

    /// <summary>
    /// A model on this computer that answers applications' AI chat requests when no key is connected
    /// for the provider they call, fixed for this run. <see langword="null"/> (the default): the
    /// person chooses one, or none, through the control API.
    /// </summary>
    public Llm.LocalModelOptions? LocalModel { get; init; }

    /// <summary>
    /// Where models the person gets onto this computer come from (see <c>/__control/llm/local-model/download</c>).
    /// <see langword="null"/> (the default): the model library's catalog and Hugging Face; tests supply a stand-in.
    /// </summary>
    public Llm.IModelSource? ModelSource { get; init; }

    /// <summary>
    /// The directory holding the native ONNX Runtime the speech model runs on (shipped with the runtime). Nothing is
    /// looked up or downloaded for it; <see langword="null"/> (the default): no speech model runs on this computer,
    /// unless <see cref="SpeechModelSource"/> supplies one.
    /// </summary>
    public string? SpeechRuntimeDirectory { get; init; }

    /// <summary>
    /// Where the speech model on this computer comes from (see <c>/__control/llm/speech-model</c>).
    /// <see langword="null"/> (the default): LMSupply's Whisper model from Hugging Face, when
    /// <see cref="SpeechRuntimeDirectory"/> is set; tests supply a stand-in.
    /// </summary>
    public Llm.ISpeechModelSource? SpeechModelSource { get; init; }

    /// <summary>
    /// The organization's model servers and their models, listed for this run — typically an
    /// administrator's policy passed on by whoever starts the runtime: the person chooses among them and
    /// cannot set another. <see langword="null"/> (the default): the person sets one, or none, through
    /// the control API.
    /// </summary>
    public Llm.CompanyModelList? CompanyModels { get; init; }

    /// <summary>
    /// Whether the person may give the AI MCP servers — programs on this computer the runtime starts, or addresses it reaches.
    /// <see langword="false"/> is an administrator's policy passed on by whoever starts the runtime: no server is listed,
    /// connected or offered to the AI, and the document cannot be changed. <see langword="true"/> by default.
    /// </summary>
    public bool McpAllowed { get; init; } = true;

    /// <summary>
    /// Whether the person may use AI providers other than the servers an administrator listed (<see cref="CompanyModels"/>) and the
    /// model on this computer — the built-in services and any provider or server the person adds. <see langword="false"/> is an
    /// administrator's policy passed on by whoever starts the runtime: those providers are not listed, chosen, added or asked (their
    /// models included), and an application's call to one is answered by a listed server or the model on this computer, or refused.
    /// <see langword="true"/> by default.
    /// </summary>
    public bool RemoteProvidersAllowed { get; init; } = true;

    /// <summary>
    /// The llama-server executable that runs a model the person chooses (see <c>/__control/llm/local-model</c>).
    /// Nothing is looked up or downloaded; <see langword="null"/>: a chosen model cannot be loaded (its
    /// state says why). Not used when <see cref="LocalModel"/> fixes the model.
    /// </summary>
    public string? LlamaServerPath { get; init; }

    /// <summary>
    /// Whether adopting an application also fetches, in the background, the code it loads from
    /// other hosts. On by default; the fetch needs the network once, at adoption.
    /// </summary>
    public bool FetchAssetsOnAdoption { get; init; } = true;

    /// <summary>
    /// Where the folder of an application removed for good goes. Default: the recycle bin on
    /// Windows; elsewhere <c>discarded/</c> under the data root, since deleting outright is not
    /// this runtime's call to make.
    /// </summary>
    public Func<string, CancellationToken, Task>? Discard { get; init; }

    /// <summary>Replaces the network for asset fetching — for tests.</summary>
    public Func<HttpMessageHandler>? AssetHttpHandler { get; init; }

    /// <summary>
    /// Runs this runtime as an organization's server, also listening on the network (see <see cref="Sharing.CompanyServerOptions"/>).
    /// <see langword="null"/> (the default): loopback only.
    /// </summary>
    public Sharing.CompanyServerOptions? Server { get; init; }

    /// <summary>Replaces the network for reading sites' robots.txt — for tests.</summary>
    public Func<HttpMessageHandler>? RobotsHttpHandler { get; init; }
}

/// <summary>
/// The runtime as an HTTP server bound to the loopback interface only. The desktop shell starts it
/// as a companion process; the same host runs without any shell.
/// </summary>
public static class RuntimeHost
{
    /// <summary>The remembered port is tried five times, 500 ms apart — together about two seconds, longer than a normal stop.</summary>
    private static readonly RememberedPortOptions RememberedPortOptions = new() { Attempts = 5, RetryDelay = TimeSpan.FromMilliseconds(500) };

    /// <summary>
    /// Removes the unsaved results left longer than their retention (<see cref="AdoptionCatalog.SweepUnsavedAsync"/>),
    /// before the host listens — so no application can be open while it runs. Their folders go where a
    /// removal sends them (the recycle bin): nobody is asked, so the way back is the operating system's.
    /// A data root that cannot be read now is left for the next start.
    /// </summary>
    private static async Task SweepUnsavedAsync(RuntimeHostOptions options)
    {
        try
        {
            await new AdoptionCatalog(options.DataRoot).SweepUnsavedAsync(ControlPlane.DiscardOf(options)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Nothing removed that could not be; the next start tries again.
        }
    }

    // Keys live in the platform's own store: the Credential Manager on Windows, the login keychain on macOS.
    private static ICredentialVault DefaultVault() =>
        OperatingSystem.IsWindows() ? new WindowsCredentialVault()
        : OperatingSystem.IsMacOS() && KeepsKeysInKeychain(
            TauriKit.Credentials.BuildKinds.Of(typeof(RuntimeHost).Assembly) == TauriKit.Credentials.BuildKind.Release,
            TauriKit.Credentials.CodeSignature.TeamIdentifier,
            Environment.ProcessPath) ? new KeychainCredentialVault()
        : new MemoryCredentialVault();

    /// <summary>
    /// Whether keys go to the macOS keychain. The keychain answers the program that made an item without asking, and
    /// asks the person when a differently signed program reads it — a request that meets the question waits on it. So
    /// only a build that is signed by a team (every build of one signed app is the same identity) uses it: a development
    /// build, a build signed ad hoc and a runtime started as <c>dotnet Bohm.Runtime.Host.dll</c> (whose identity is the
    /// dotnet host's, shared with every program run that way) keep keys in memory.
    /// </summary>
    internal static bool KeepsKeysInKeychain(bool releaseBuild, string? teamIdentifier, string? processPath) =>
        releaseBuild && teamIdentifier is not null
        && !string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.Ordinal);

    /// <summary>Builds (but does not start) the host.</summary>
    public static WebApplication Build(RuntimeHostOptions options, Action<WebApplicationBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, options.Port ?? HostAddress.Read(options.DataRoot) ?? 0);
            // The network listener marks what it accepts, so its requests are told from loopback ones by how they arrived — never by
            // the Host header they carry, which anyone on the network can set to an application's loopback name.
            if (options.Server is { } server)
                kestrel.Listen(server.Address, server.Port, listen =>
                {
                    listen.Use(next => connection =>
                    {
                        Sharing.CompanyServer.Mark(connection);
                        return next(connection);
                    });
                    if (server.Https)
                        listen.UseHttps(System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPemFile(server.CertificatePath!, server.KeyPath));
                });
        });
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(new AdoptionCatalog(options.DataRoot));
        builder.Services.AddSingleton(options.Vault ?? DefaultVault());
        var assets = builder.Services.AddHttpClient("assets", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Bohm-Runtime");
        });
        assets.ConfigurePrimaryHttpMessageHandler(options.AssetHttpHandler ?? PublicOnlyHandler);
        // No overall timeout: a streamed answer can legitimately run for minutes.
        builder.Services.AddHttpClient(nameof(Llm.LlmProxy), client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
        // robots.txt for the agent: any address the person's browser could open, the local network included — never cookies.
        builder.Services.AddHttpClient(Agent.RobotsPolicy.ClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(Agent.RobotsPolicy.ProductToken);
        }).ConfigurePrimaryHttpMessageHandler(options.RobotsHttpHandler ?? Agent.RobotsPolicy.CreateHandler);
        builder.Services.AddSingleton<Agent.RobotsPolicy>();
        builder.Services.AddSingleton(new StorageChannel(new ChannelSessions(), AdoptedAppServing.ChannelOptions));
        builder.Services.AddSingleton(new ProblemReports(AdoptedAppServing.ProblemOptions));
        builder.Services.AddSingleton<OpenApps>();
        builder.Services.AddSingleton<AppPreviews>();
        // What each preview's origin is serving now — how the shell tells a preview has settled, instead of a fixed wait.
        builder.Services.AddSingleton(sp => new ScopeActivity(sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<Activity>();
        builder.Services.AddSingleton<AssetFetcher>();
        builder.Services.AddSingleton<Egress>();
        builder.Services.AddSingleton<Llm.LocalModel>();
        builder.Services.AddSingleton<Llm.ModelDownloads>();
        builder.Services.AddSingleton<Llm.LocalSpeech>();
        builder.Services.AddSingleton<Llm.LearnedThinking>();
        builder.Services.AddSingleton<Llm.AnswerModel>();
        builder.Services.AddSingleton<Llm.CloudAccount>();
        builder.Services.AddSingleton<Llm.ProviderCatalog>();
        builder.Services.AddSingleton<Llm.EditModel>();
        // The authoring layer is the desktop application's: it ships beside the runtime and is found by name. A runtime
        // run on its own has none, and answers the authoring routes 501.
        if (Extensions.AuthoringModuleLoader.Load(warn: message => Console.Error.WriteLine(message)) is { } authoring)
            builder.Services.AddSingleton(authoring);
        builder.Services.AddSingleton<Extensions.AppSkills>();
        builder.Services.AddSingleton<Extensions.AppMcp>();
        builder.Services.AddSingleton<Extensions.ApprovalBook>();
        builder.Services.AddSingleton<Llm.AgentModel>();
        builder.Services.AddSingleton<Llm.PersonsModel>();
        builder.Services.AddSingleton<Agent.RunningTurns>();
        builder.Services.AddSingleton<Llm.ImageInput>();
        builder.Services.AddSingleton<Sharing.CompanyServerClient>();
        builder.Services.AddHttpClient(Sharing.CompanyServerClient.ClientName, client => client.Timeout = TimeSpan.FromSeconds(5))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
        // Records pass through to a company server while a reader there waits up to 25 seconds for news.
        builder.Services.AddHttpClient(Sharing.RemoteRecordStore.ClientName, client => client.Timeout = TimeSpan.FromSeconds(40))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
        builder.Services.AddSingleton<Sharing.RecordStores>();
        if (options.Server is not null) builder.Services.AddSingleton<Sharing.CompanyServer>();
        // Every endpoint needs a registered caller unless it is named open; the shell is the only one.
        var callers = new LoopbackCredentials();
        if (options.ControlSecret is { } secret) callers.Register(secret, ShellCaller);
        builder.Services.AddLoopbackAuthentication(callers);
        builder.Services.AddProblemDetails(o => o.CustomizeProblemDetails = ControlProblems.Customize);
        // «Is it still answering» for the shell that watches it: a runtime that is alive but stuck is told from one
        // that is busy by whether this cheap route answers.
        builder.Services.AddHealthChecks();
        configure?.Invoke(builder);

        var app = builder.Build();
        // Code an application could not cache with no internet is fetched again when the network comes back.
        if (options.FetchAssetsOnAdoption) app.Services.GetRequiredService<AssetFetcher>().WatchNetwork();
        // What arrives on the network listener is answered by the company server alone, before anything below can see it.
        if (options.Server is not null)
        {
            var companyServer = app.Services.GetRequiredService<Sharing.CompanyServer>();
            app.MapWhen(Sharing.CompanyServer.IsNetworkConnection, network => network.Run(companyServer.HandleAsync));
        }

        // A request naming any host but this computer's own — including a public name rebound to the loopback
        // address — is refused. Names under .localhost are this computer's (browsers resolve them themselves):
        // the applications and the previews live there.
        app.UseLoopbackHostCheck(localhostSubdomains: true);
        // The control surface never answers an error with nothing: a route's bare status becomes an RFC 9457 problem
        // with a reason and a next step (ControlProblems). Applications' own pages are left as they are.
        app.UseWhen(c => c.Request.Path.StartsWithSegments(ControlPlane.PathPrefix), control => control.UseStatusCodePages());
        // Whatever was asked for, a key this computer did not hand over is the person's to settle: said as such, not as a failure inside.
        app.Use(async (context, next) =>
        {
            try
            {
                await next(context).ConfigureAwait(false);
            }
            catch (VaultUnavailableException e) when (!context.Response.HasStarted)
            {
                await ControlProblems.RefuseAsync(context, StatusCodes.Status503ServiceUnavailable, e.Reason, e.Message).ConfigureAwait(false);
            }
        });
        if (options.ControlSecret is not null)
        {
            app.MapHealthChecks(ControlPlane.PathPrefix + "/health").RequireHost("127.0.0.1", "localhost").RequireCaller(ShellCaller);
            app.Map(ControlPlane.PathPrefix + "/{**rest}", ControlPlane.HandleAsync).RequireHost("127.0.0.1", "localhost").RequireCaller(ShellCaller);
        }

        // What pages ask for: open, because an application's own key (or none) is all a page holds.
        app.MapFallback("{**path}", context =>
        {
            if (AdoptedAppServing.AppIdOf(context.Request) is { } appId)
                return AdoptedAppServing.ServeAsync(context, appId);

            // A proposed document shown before it is taken in: its own origin, never the application's.
            if (AppPreviews.TokenOf(context.Request) is { } previewToken)
                return PreviewServing.ServeAsync(context, previewToken);

            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }).AllowAnonymous();
        return app;
    }

    /// <summary>The kind of caller the control secret is registered for — the shell that started this runtime.</summary>
    private const string ShellCaller = "shell";

    /// <summary>What the line announcing the port starts with; <c>previousPort=M</c> follows when the remembered port was taken.</summary>
    public const string ReadyPrefix = "bohm-runtime ready port=";

    /// <summary>
    /// The network for fetching applications' code: it connects only to public addresses. The
    /// cache already refuses URLs that name a local address; this also stops a public name that
    /// resolves to one — including a redirect to such a name — at the moment of connecting.
    /// </summary>
    private static SocketsHttpHandler PublicOnlyHandler() => new()
    {
        UseCookies = false,
        MaxAutomaticRedirections = 5,
        ConnectCallback = async (context, cancellationToken) =>
        {
            var addresses = await System.Net.Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken).ConfigureAwait(false);
            var target = addresses.FirstOrDefault(a => Bohm.Runtime.Assets.AssetCache.IsPublicHttps(new Uri($"https://{(a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{a}]" : a.ToString())}/")))
                ?? throw new HttpRequestException($"{context.DnsEndPoint.Host} does not resolve to a public address.");
            var socket = new System.Net.Sockets.Socket(target.AddressFamily, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(target, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
                return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    /// <summary>
    /// Builds and starts the host. With <see cref="RuntimeHostOptions.Port"/> left unset, the data
    /// root keeps its address: the remembered port is used again, and only when it is taken — or the system refuses it — does the
    /// host start on a new one — reported in <see cref="StartedRuntime.PreviousPort"/> so the caller
    /// can tell the person that the applications' addresses changed.
    /// </summary>
    public static async Task<StartedRuntime> StartAsync(RuntimeHostOptions options, Action<WebApplicationBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        await SweepUnsavedAsync(options).ConfigureAwait(false);
        if (options.Port is not null)
        {
            var fixedApp = Build(options, configure);
            await fixedApp.StartAsync().ConfigureAwait(false);
            return new StartedRuntime(fixedApp, fixedApp.ListeningPort(), null);
        }

        var started = await RememberedPort.StartAsync(new HostAddressMemory(options.DataRoot), HostAddressMemory.Key, async port =>
        {
            var app = Build(options with { Port = port }, configure);
            try
            {
                await app.StartAsync().ConfigureAwait(false);
                return app;
            }
            catch (Exception exception)
            {
                await app.DisposeAsync().ConfigureAwait(false);
                // Kestrel reports a port in use as IOException but lets other bind refusals through as they are —
                // on Windows a port the system has since reserved (an excluded port range) is refused with access
                // denied. The remembered port cannot be used either way, so it is reported the way a taken one is
                // and a new port is chosen. A port the system chose itself is not retried, so its refusal stands.
                if (port != 0 && exception is SocketException) throw new IOException($"Port {port} could not be used.", exception);
                throw;
            }
        }, app => app.ListeningPort(), RememberedPortOptions).ConfigureAwait(false);
        return new StartedRuntime(started.Listener, started.Port, started.PreviousPort);
    }

    /// <summary>The port a started host is listening on.</summary>
    public static int ListeningPort(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        // The loopback listener is bound first (see Build), so its address is listed first.
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new Uri(address).Port;
    }

    /// <summary>The port the company server's network listener is on, when the runtime runs as one.</summary>
    public static int? NetworkPort(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        // Bound second, after the loopback listener (see Build).
        if (app.Services.GetService<Sharing.CompanyServer>() is null) return null;
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.ElementAtOrDefault(1);
        return address is null ? null : int.Parse(address[(address.LastIndexOf(':') + 1)..].TrimEnd('/'), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The address an adopted application is served at.</summary>
    public static Uri AppOrigin(string appId, int port) => new($"http://{appId}.localhost:{port}/");
}

/// <summary>A started runtime host.</summary>
/// <param name="App">The running host; dispose it to stop.</param>
/// <param name="Port">The loopback port it listens on.</param>
/// <param name="PreviousPort">
/// The port the data root was served on before, when it could not be used again — the
/// applications' addresses changed. <see langword="null"/> when they did not.
/// </param>
public sealed record StartedRuntime(WebApplication App, int Port, int? PreviousPort);
