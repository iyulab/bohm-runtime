using System.Net;

namespace Bohm.Runtime.Host.Sharing;

/// <summary>
/// Runs the runtime as an organization's server: it also listens on the local network, where colleagues reach the
/// applications people choose to share, and where a desktop runtime connects with a connection code. Everything else the
/// runtime serves — the control API and applications' own origins — stays on the loopback interface.
/// </summary>
public sealed record CompanyServerOptions
{
    /// <summary>The port to listen on, on every address of this computer (or <see cref="Address"/>). <c>0</c> lets the system choose.</summary>
    public required int Port { get; init; }

    /// <summary>The address to listen on. Default: every address of this computer.</summary>
    public IPAddress Address { get; init; } = IPAddress.Any;

    /// <summary>
    /// The organization's certificate (PEM) and its key (PEM): with both, the network listener speaks HTTPS — what browsers need
    /// to treat the applications as secure. Without them it speaks HTTP, and the administration page says what that costs.
    /// </summary>
    public string? CertificatePath { get; init; }

    /// <summary>The key of <see cref="CertificatePath"/> (PEM).</summary>
    public string? KeyPath { get; init; }

    /// <summary>What people see this server called. <see langword="null"/>: a name in the reader's language.</summary>
    public string? Name { get; init; }

    /// <summary>The clock for connection codes and sessions — for tests.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    internal bool Https => CertificatePath is not null && KeyPath is not null;
}
