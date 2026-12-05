using Bohm.Runtime.Host;

namespace Bohm.Runtime.Tests.Host;

public sealed partial class RunningHost
{
    /// <summary>The company server's network port, when the host runs as one.</summary>
    public int? NetworkPort => _app.NetworkPort();
}
