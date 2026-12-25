using System.Net;
using System.Net.Sockets;
using SuperSFTP.Core.Config;

namespace SuperSFTP.Core.FileSystems;

/// <summary>
/// Opens TCP connections to hosts with several addresses. A second address is tried shortly after the first instead of
/// after its failure, because Windows takes two seconds to report a refused connection (RFC 8305).
/// </summary>
internal static class Dialer
{
    private static readonly TimeSpan Stagger = TimeSpan.FromMilliseconds(250);

    public static async Task<IPAddress[]> ResolveAsync(string host, IpFamily family, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal)) return [literal];
        var addresses = await Dns.GetHostAddressesAsync(host, family switch
        {
            IpFamily.IPv4 => AddressFamily.InterNetwork, IpFamily.IPv6 => AddressFamily.InterNetworkV6, _ => AddressFamily.Unspecified,
        }, ct).ConfigureAwait(false);
        return addresses.Length > 0 ? addresses : throw new SocketException((int)SocketError.HostNotFound);
    }

    /// <summary>Returns the first connection that succeeds, or throws the first failure when none does.</summary>
    public static async Task<Socket> ConnectAsync(string host, int port, IpFamily family, CancellationToken ct)
    {
        var addresses = await ResolveAsync(host, family, ct).ConfigureAwait(false);
        using var losers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new List<Task<Socket>>();
        Exception? failure = null;
        try
        {
            for (var next = 0; next < addresses.Length || running.Count > 0;)
            {
                if (next < addresses.Length) running.Add(OpenAsync(addresses[next++], port, losers.Token));
                var any = Task.WhenAny(running);
                if (next < addresses.Length) await Task.WhenAny(any, Task.Delay(Stagger, losers.Token)).ConfigureAwait(false);
                else await any.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                foreach (var done in running.Where(t => t.IsCompleted).ToList())
                {
                    running.Remove(done);
                    if (done.IsCompletedSuccessfully) return done.Result;
                    failure ??= done.Exception?.InnerException;
                }
            }
            throw failure ?? new SocketException((int)SocketError.HostUnreachable);
        }
        finally
        {
            await losers.CancelAsync().ConfigureAwait(false);
            foreach (var late in running) _ = late.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); else _ = t.Exception; }, TaskScheduler.Default);
        }
    }

    /// <summary>The address of a host that answers, for libraries that open their own connection. Null when there is no choice to make.</summary>
    public static async Task<IPAddress?> ChooseAsync(string host, int port, IpFamily family, TimeSpan timeout, CancellationToken ct)
    {
        var addresses = await ResolveAsync(host, family, ct).ConfigureAwait(false);
        if (addresses.Length == 1) return family == IpFamily.Auto ? null : addresses[0];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            using var socket = await ConnectAsync(host, port, family, limit.Token).ConfigureAwait(false);
            return ((IPEndPoint)socket.RemoteEndPoint!).Address;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new SocketException((int)SocketError.TimedOut); }
    }

    /// <summary>For <see cref="SocketsHttpHandler.ConnectCallback"/>; the end point is the proxy's when there is one.</summary>
    public static Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> ForHttp(ConnectionContext session) => async (context, ct) =>
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(session.ConnectTimeout);
        var family = session.Data.ProxyFor(session.Data.HostName) == ProxyKind.None ? session.Data.AddressFamily : IpFamily.Auto;
        try { return new NetworkStream(await ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, family, limit.Token).ConfigureAwait(false), ownsSocket: true); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new SocketException((int)SocketError.TimedOut); }
    };

    private static async Task<Socket> OpenAsync(IPAddress address, int port, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }
}
