using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SuperSFTP.Core.Config;

namespace SuperSFTP.Core.FileSystems;

/// <summary>
/// Loopback listener that forwards one connection at a time through a telnet-style proxy or a local proxy
/// command, for the proxy types the protocol libraries cannot use themselves. It can also hold back what the
/// client says until the server has spoken, for servers that drop what comes before their greeting.
/// </summary>
internal sealed partial class ConnectionRelay : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly SessionData _data;
    private readonly string _host;
    private readonly int _port;
    private readonly bool _direct;

    public int LocalPort => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <param name="direct">Connects without a proxy.</param>
    public ConnectionRelay(SessionData data, string host, int port, bool direct = false)
    {
        (_data, _host, _port, _direct) = (data, host, port, direct);
        if (!direct && !IsHostName(host)) throw new FileSystemException("The host name has characters that a proxy command cannot take.");
        _listener.Start();
        _ = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                _ = ForwardAsync(client);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    [System.Text.RegularExpressions.GeneratedRegex("%(proxyhost|proxyport|host|port|user|pass)")] private static partial System.Text.RegularExpressions.Regex Pattern();

    /// <summary>All at once, so that a value with a pattern in it stays as it is.</summary>
    private string Expand(string command) => Pattern().Replace(command, m => m.Groups[1].Value switch
    {
        "host" => _host,
        "port" => _port.ToString(), "user" => _data.ProxyUsername, "pass" => _data.ProxyPassword, "proxyhost" => _data.ProxyHost, _ => _data.ProxyPort.ToString(),
    });

    /// <summary>The host may come from somebody else's address, and cmd.exe or the program would take other characters for more than a name.</summary>
    private static bool IsHostName(string host) => !host.StartsWith('-') && host.Count(c => c == '%') <= 1 && host.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or ':' or '%');

    private async Task ForwardAsync(TcpClient client)
    {
        using var _ = client;
        client.NoDelay = true; // or single keys in a terminal wait for the answer to the one before
        try
        {
            if (_direct)
            {
                using var server = new TcpClient { NoDelay = true };
                await server.ConnectAsync(_host, _port, _stop.Token).ConfigureAwait(false);
                await PumpAsync(client.GetStream(), server.GetStream(), server.GetStream()).ConfigureAwait(false);
                return;
            }
            if (_data.ProxyMethod == ProxyKind.Command)
            {
                using var process = Process.Start(new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", $"/s /c \"{Expand(_data.ProxyLocalCommand)}\"")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true })!;
                await PumpAsync(client.GetStream(), process.StandardOutput.BaseStream, process.StandardInput.BaseStream).ConfigureAwait(false);
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                return;
            }
            using var proxy = new TcpClient { NoDelay = true };
            await proxy.ConnectAsync(_data.ProxyHost, _data.ProxyPort, _stop.Token).ConfigureAwait(false);
            var command = Expand(_data.ProxyTelnetCommand).Replace("\\n", "\n").Replace("\\r", "\r");
            await proxy.GetStream().WriteAsync(Encoding.UTF8.GetBytes(command), _stop.Token).ConfigureAwait(false);
            await PumpAsync(client.GetStream(), proxy.GetStream(), proxy.GetStream()).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or System.ComponentModel.Win32Exception) { }
    }

    private async Task PumpAsync(Stream client, Stream input, Stream output)
    {
        var greeted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_data.BugDropStart != Workaround.On) greeted.SetResult();
        async Task Copy(Stream from, Stream to)
        {
            if (from == client) await greeted.Task.WaitAsync(_stop.Token).ConfigureAwait(false);
            var buffer = new byte[32768];
            int read;
            while ((read = await from.ReadAsync(buffer, _stop.Token).ConfigureAwait(false)) > 0)
            {
                await to.WriteAsync(buffer.AsMemory(0, read), _stop.Token).ConfigureAwait(false);
                await to.FlushAsync(_stop.Token).ConfigureAwait(false);
                if (to == client) greeted.TrySetResult();
            }
        }
        await Task.WhenAny(Copy(client, output), Copy(input, client)).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Dispose();
    }
}
