using System.Net;
using System.Net.Sockets;
using OpenStreamMS.Core.Helpers;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class LocalCallerConnectionTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public async Task ResolvesTheClientFromTheAcceptedLoopbackConnection(string loopback)
    {
        var address = IPAddress.Parse(loopback);
        using var listener = new TcpListener(address, 0);
        listener.Start();
        var target = (IPEndPoint)listener.LocalEndpoint;
        using var client = new TcpClient(address.AddressFamily);
        await client.ConnectAsync(address, target.Port);
        using var accepted = await listener.AcceptTcpClientAsync();
        var remote = (IPEndPoint)accepted.Client.RemoteEndPoint!;
        var local = (IPEndPoint)accepted.Client.LocalEndPoint!;
        Assert.Equal(Environment.ProcessId, LocalCaller.TcpClientPid(remote.Address, remote.Port, local.Address, local.Port));
        Assert.Equal(0, LocalCaller.TcpClientPid(remote.Address, remote.Port, null, local.Port));
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var otherLoopback = IPAddress.Parse("127.0.0.2");
            Assert.Equal(0, LocalCaller.TcpClientPid(otherLoopback, remote.Port, local.Address, local.Port));
            Assert.Equal(0, LocalCaller.TcpClientPid(remote.Address, remote.Port, otherLoopback, local.Port));
            Assert.Equal(Environment.ProcessId, LocalCaller.TcpClientPid(
                remote.Address.MapToIPv6(), remote.Port, local.Address.MapToIPv6(), local.Port));
        }
    }
}
