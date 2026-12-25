using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentFTP;
using FluentFTP.Proxy.AsyncProxy;
using SuperSFTP.Core.Config;

namespace SuperSFTP.Core.FileSystems;

/// <summary>FTP through a SOCKS4 proxy. FluentFTP's own class sends data connections to the control port and cannot name the user.</summary>
internal sealed class Socks4FtpClient(FtpProxyProfile profile) : AsyncFtpClientProxy(profile)
{
    protected override async Task ConnectAsync(FtpSocketStream stream, CancellationToken token)
    {
        await base.ConnectAsync(stream, token).ConfigureAwait(false);
        await RequestAsync(stream, Proxy.FtpHost, Proxy.FtpPort, token).ConfigureAwait(false);
    }

    protected override async Task ConnectAsync(FtpSocketStream stream, string host, int port, FtpIpVersion ipVersions, CancellationToken token)
    {
        await base.ConnectAsync(stream, token).ConfigureAwait(false);
        await RequestAsync(stream, host, port, token).ConfigureAwait(false);
    }

    private async Task RequestAsync(FtpSocketStream stream, string host, int port, CancellationToken token)
    {
        var known = IPAddress.TryParse(host, out var address) && address.AddressFamily == AddressFamily.InterNetwork;
        // 0.0.0.1 asks the proxy to look the name up (SOCKS4a).
        byte[] request = [4, 1, (byte)(port >> 8), (byte)port, .. known ? address!.GetAddressBytes() : [0, 0, 0, 1],
            .. Encoding.UTF8.GetBytes(Proxy.ProxyCredentials?.UserName ?? ""), 0, .. known ? [] : (byte[])[.. Encoding.ASCII.GetBytes(host), 0]];
        await stream.WriteAsync(request, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
        var reply = new byte[8];
        for (var got = 0; got < reply.Length;)
        {
            var count = await stream.ReadAsync(reply.AsMemory(got), token).ConfigureAwait(false);
            if (count == 0) throw new IOException(L.T("The proxy closed the connection."));
            got += count;
        }
        if (reply[1] != 90) throw new IOException(L.F($"The proxy refused the connection (code {reply[1]})."));
    }
}
