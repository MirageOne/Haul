using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Haul.Core.Downloads;

namespace Haul.Core.Tests;

public sealed class FastConnectTests
{
    [Fact]
    public async Task Skips_an_address_that_never_answers()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // 10.255.255.1 is not routable: connecting to it hangs (or fails), like a dead CDN node.
        var sw = Stopwatch.StartNew();
        using var socket = await FastConnect.ConnectAsync([IPAddress.Parse("10.255.255.1"), IPAddress.Loopback], port, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(socket.Connected);
        Assert.Equal(IPAddress.Loopback, ((IPEndPoint)socket.RemoteEndPoint!).Address);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task Reports_failure_when_nothing_answers()
    {
        // A closed port on loopback refuses immediately.
        var port = GetFreePort();
        await Assert.ThrowsAsync<SocketException>(() => FastConnect.ConnectAsync([IPAddress.Loopback], port, CancellationToken.None));
    }

    private static int GetFreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}
