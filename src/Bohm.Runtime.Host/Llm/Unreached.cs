using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;

namespace Bohm.Runtime.Host.Llm;

/// <summary>
/// Why a server was not reached, as far as the failure says — the one reading every way of asking a server a question shares
/// (the answer model's check, the list of a server's models, a provider's check), so a wrong address is told the same wherever
/// it was typed. The values name what to look at: the address's spelling, the port and whether the server runs, the scheme
/// and the server's certificate, the network, or this computer's own road out. Read from the failure's kind, never its message, which the system words in
/// its own language.
/// </summary>
internal static class Unreached
{
    /// <summary>The server's name does not resolve, though this computer is on a network.</summary>
    public const string HostNotFound = "host-not-found";

    /// <summary>Nothing accepts connections at the address.</summary>
    public const string ConnectionRefused = "connection-refused";

    /// <summary>No answer came in time.</summary>
    public const string NoAnswer = "no-answer";

    /// <summary>
    /// Something answered at the address, but no secure connection was made with it: the address says <c>https</c> and the server
    /// speaks plain <c>http</c>, or its certificate is not one this computer trusts. The failure does not tell the two apart.
    /// </summary>
    public const string SecureConnection = "secure-connection";

    /// <summary>
    /// This computer has no road to the network the server is on: no network at all, no route to it, or a firewall on this
    /// computer that does not let the connection out — not the server's doing, so the address is not what to look at.
    /// </summary>
    public const string NoNetwork = "no-network";

    // Not a road but a key this computer did not hand over (Credentials.VaultUnavailableException) is told in the same place, by its own reason.

    /// <summary>
    /// Whether the failure is the road to the server failing — nothing it said: the connection, the name, the secure handshake or
    /// the time — whatever layer raised it and however many times that layer wrapped it (a retry that gave up raises an
    /// <see cref="AggregateException"/>, a provider's client its own exception around the <see cref="HttpRequestException"/>).
    /// </summary>
    public static bool Is(Exception failure) =>
        Chain(failure).Any(e => e is OperationCanceledException or TimeoutException or HttpRequestException or SocketException or AuthenticationException);

    /// <summary>
    /// Why the server was not reached, or <see langword="null"/> when the failure says none of the values here.
    /// What is more particular is read first: the secure handshake and the name, then the socket's own code, then the time.
    /// A computer that is on no network fails at the name first, whatever the address, so a name that does not resolve there is
    /// <see cref="NoNetwork"/>.
    /// </summary>
    public static string? Of(Exception failure) => Of(failure, OnANetwork);

    /// <summary><see cref="Of(Exception)"/> with whether this computer is on a network asked of <paramref name="onANetwork"/> — only when the name is what failed.</summary>
    internal static string? Of(Exception failure, Func<bool> onANetwork) =>
        Read(failure) is var why && why == HostNotFound && !onANetwork() ? NoNetwork : why;

    /// <summary>Whether any of this computer's interfaces is <see cref="Joined"/> to a network. Not being able to tell is yes: the failure's own word stands.</summary>
    private static bool OnANetwork()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Any(i =>
            {
                if (i.OperationalStatus != OperationalStatus.Up || i.NetworkInterfaceType == NetworkInterfaceType.Loopback) return false;
                var ip = i.GetIPProperties();
                return Joined(ip.UnicastAddresses.Select(a => a.Address), ip.GatewayAddresses.Select(g => g.Address), ip.DnsAddresses);
            });
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException)
        {
            return true;
        }
    }

    /// <summary>
    /// Whether an interface that is up leads to a network a name could be looked up on: it has an address another computer gave or
    /// could reach, and a gateway or a name server. An interface a virtual machine made on this computer has the address only.
    /// </summary>
    internal static bool Joined(IEnumerable<IPAddress> addresses, IEnumerable<IPAddress> gateways, IEnumerable<IPAddress> nameServers) =>
        addresses.Any(Given) && (gateways.Any(g => !g.Equals(IPAddress.Any) && !g.Equals(IPAddress.IPv6Any)) || nameServers.Any(n => !n.IsIPv6SiteLocal));

    /// <summary>Not an address an interface gives itself when nothing answers it (169.254.x.x, fe80::).</summary>
    private static bool Given(IPAddress address) =>
        !IPAddress.IsLoopback(address) && !address.IsIPv6LinkLocal && address.GetAddressBytes() is not [169, 254, _, _];

    private static string? Read(Exception failure)
    {
        var chain = Chain(failure).ToList();
        if (chain.OfType<Credentials.VaultUnavailableException>().FirstOrDefault() is { } vault) return vault.Reason;
        if (chain.Any(e => e is AuthenticationException or HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }))
            return SecureConnection;
        if (chain.Any(e => e is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError }))
            return HostNotFound;
        foreach (var socket in chain.OfType<SocketException>())
        {
            var why = socket.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => ConnectionRefused,
                SocketError.HostNotFound or SocketError.NoData => HostNotFound,
                SocketError.TimedOut => NoAnswer,
                SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown or SocketError.AccessDenied => NoNetwork,
                _ => null,
            };
            if (why is not null) return why;
        }

        return chain.Any(e => e is OperationCanceledException or TimeoutException) ? NoAnswer : null;
    }

    /// <summary>The failure and what it wraps, outermost first — every branch of an <see cref="AggregateException"/> as well as the inner exception chain.</summary>
    private static IEnumerable<Exception> Chain(Exception failure)
    {
        var pending = new Stack<Exception>();
        pending.Push(failure);
        for (var seen = 0; pending.Count > 0 && seen < 32; seen++)
        {
            var e = pending.Pop();
            yield return e;
            if (e is AggregateException aggregate)
                foreach (var inner in aggregate.InnerExceptions.Reverse())
                    pending.Push(inner);
            else if (e.InnerException is { } next)
                pending.Push(next);
        }
    }
}
