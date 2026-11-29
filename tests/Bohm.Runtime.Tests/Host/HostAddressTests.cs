using System.Net;
using System.Net.Sockets;
using Bohm.Runtime.Host;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Bohm.Runtime.Tests.Host;

/// <summary>An application's address includes the port, so a data root keeps its port across launches.</summary>
public sealed class HostAddressTests : IDisposable
{
    private readonly string _dataRoot = Directory.CreateTempSubdirectory("bohm-address-").FullName;

    public void Dispose() => Directory.Delete(_dataRoot, recursive: true);

    /// <summary>
    /// Binds a listener on a port a host has just given up. The stopped host's socket can take a moment to be let go of under load,
    /// so wait for it rather than failing the test on our own bind.
    /// </summary>
    private static async Task<TcpListener> HoldAsync(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                listener.Start();
                return listener;
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse && attempt < 40)
            {
                await Task.Delay(50);
            }
        }
    }

    [Fact]
    public async Task A_data_root_is_served_on_the_same_port_after_a_restart()
    {
        var first = await RunningHost.StartAsync(_dataRoot);
        var port = first.Port;
        await first.StopKeepingDataAsync();

        var second = await RunningHost.StartAsync(_dataRoot);
        try
        {
            Assert.Equal(port, second.Port);
            Assert.Null(second.PreviousPort);
            Assert.Equal(port, HostAddress.Read(_dataRoot));
        }
        finally
        {
            await second.StopKeepingDataAsync();
        }
    }

    [Fact]
    public async Task When_the_remembered_port_is_taken_a_new_one_is_used_remembered_and_reported()
    {
        var first = await RunningHost.StartAsync(_dataRoot);
        var port = first.Port;
        await first.StopKeepingDataAsync();

        using var squatter = await HoldAsync(port);
        var second = await RunningHost.StartAsync(_dataRoot);
        try
        {
            Assert.NotEqual(port, second.Port);
            Assert.Equal(port, second.PreviousPort);
            Assert.Equal(second.Port, HostAddress.Read(_dataRoot));
        }
        finally
        {
            await second.StopKeepingDataAsync();
        }
    }

    [Fact]
    public async Task When_the_system_refuses_the_remembered_port_a_new_one_is_used_remembered_and_reported()
    {
        var first = await RunningHost.StartAsync(_dataRoot);
        var port = first.Port;
        await first.StopKeepingDataAsync();

        // Windows refuses a port that has since fallen into a reserved range with access denied, not "in use".
        var second = await RunningHost.StartAsync(_dataRoot, build: b => b.Services.AddHostedService(s => new RefusePort(s, port)));
        try
        {
            Assert.NotEqual(port, second.Port);
            Assert.Equal(port, second.PreviousPort);
            Assert.Equal(second.Port, HostAddress.Read(_dataRoot));
        }
        finally
        {
            await second.StopKeepingDataAsync();
        }
    }

    /// <summary>Fails the start, as the bind itself does on Windows, when the server came up on <paramref name="port"/>.</summary>
    private sealed class RefusePort(IServiceProvider services, int port) : IHostedLifecycleService
    {
        // The server is listening by the time hosted services report started.
        public Task StartedAsync(CancellationToken cancellationToken)
        {
            var bound = services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Select(a => new Uri(a).Port);
            return bound.Contains(port) ? throw new SocketException((int)SocketError.AccessDenied) : Task.CompletedTask;
        }

        public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task A_port_released_moments_later_is_still_reused()
    {
        // The previous runtime of the same data root may still be stopping when the next one starts.
        var first = await RunningHost.StartAsync(_dataRoot);
        var port = first.Port;
        await first.StopKeepingDataAsync();

        // Stand in for the stopping runtime: hold the port.
        var stopping = await HoldAsync(port);
        var release = Task.Delay(700).ContinueWith(_ => stopping.Stop(), TaskScheduler.Default);
        var second = await RunningHost.StartAsync(_dataRoot);
        try
        {
            await release;
            Assert.Equal(port, second.Port);
            Assert.Null(second.PreviousPort);
        }
        finally
        {
            await second.StopKeepingDataAsync();
            stopping.Dispose();
        }
    }

    [Fact]
    public async Task An_unreadable_record_is_replaced_by_a_new_port()
    {
        await File.WriteAllTextAsync(Path.Combine(_dataRoot, "host.json"), "{ not json");

        var host = await RunningHost.StartAsync(_dataRoot);
        try
        {
            Assert.Null(host.PreviousPort);
            Assert.Equal(host.Port, HostAddress.Read(_dataRoot));
        }
        finally
        {
            await host.StopKeepingDataAsync();
        }
    }

    [Fact]
    public async Task A_port_chosen_by_the_operating_system_each_time_is_not_remembered()
    {
        var host = await RunningHost.StartAsync(_dataRoot, configure: o => o with { Port = 0 });
        try
        {
            Assert.False(File.Exists(Path.Combine(_dataRoot, "host.json")));
        }
        finally
        {
            await host.StopKeepingDataAsync();
        }
    }

    [Fact]
    public void The_record_is_small_readable_json_with_a_format()
    {
        HostAddress.Write(_dataRoot, 51234);

        Assert.Equal("{ \"format\": \"bohm.host/0\", \"port\": 51234 }\n", File.ReadAllText(Path.Combine(_dataRoot, "host.json")));
        Assert.Equal(51234, HostAddress.Read(_dataRoot));
    }
    [Fact]
    public void The_memory_keeps_only_the_runtime_port_and_lists_it_as_remembered()
    {
        var memory = new HostAddressMemory(_dataRoot);
        Assert.Empty(memory.Remembered);
        Assert.False(memory.Forget(HostAddressMemory.Key));

        memory.Remember(HostAddressMemory.Key, 51234);
        Assert.Equal(51234, memory.Recall(HostAddressMemory.Key));
        Assert.Null(memory.Recall("another"));
        Assert.Equal(new Dictionary<string, int> { [HostAddressMemory.Key] = 51234 }, memory.Remembered);
        Assert.Throws<ArgumentException>(() => memory.Remember("another", 51235));

        Assert.False(memory.Forget("another"));
        Assert.True(memory.Forget(HostAddressMemory.Key));
        Assert.Null(memory.Recall(HostAddressMemory.Key));
        Assert.Empty(memory.Remembered);
    }
}
