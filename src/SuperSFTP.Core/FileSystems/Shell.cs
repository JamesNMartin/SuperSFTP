using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Connection;

namespace SuperSFTP.Core.FileSystems;

/// <summary>A running shell with a terminal. Text goes in and out as UTF-8, with the control sequences of an xterm.</summary>
public interface IShell : IDisposable
{
    /// <summary>Waits for output. Returns 0 when the shell has ended.</summary>
    int Read(byte[] buffer);
    void Write(byte[] data);
    void Resize(int columns, int rows);
    /// <summary>Whether what the shell runs on is still there, so that the shell itself has ended and not the connection.</summary>
    bool IsConnected { get; }
}

/// <summary>Tells the shell that the terminal has all colors. Servers ignore variables that they do not allow.</summary>
internal static class ShellEnvironment
{
    /// <summary>Wants no answer, which would be taken for the one to the request for the terminal.</summary>
    private sealed class Variable(string name, string value) : RequestInfo
    {
        private readonly byte[] _name = Encoding.ASCII.GetBytes(name), _value = Encoding.ASCII.GetBytes(value);
        public override string RequestName => "env";
        protected override int BufferCapacity => base.BufferCapacity + 8 + _name.Length + _value.Length;
        protected override void SaveData()
        {
            base.SaveData();
            WriteBinaryString(_name);
            WriteBinaryString(_value);
        }
    }

    public static ShellStream Open(SshClient client, int columns, int rows)
    {
        var session = SshInternals.Of(client);
        // Runs before the library's own handler asks for the terminal and the shell, because it was added earlier.
        void Send(object? sender, MessageEventArgs<ChannelOpenConfirmationMessage> e)
        {
            foreach (var (name, value) in new[] { ("COLORTERM", "truecolor"), ("TERM_PROGRAM", "SuperSFTP") })
                session.Send(new ChannelRequestMessage(e.Message.RemoteChannelNumber, new Variable(name, value)));
        }
        session.ChannelOpenConfirmationReceived += Send;
        try { return client.CreateShellStream("xterm-256color", (uint)columns, (uint)rows, 0, 0, 64 * 1024); }
        finally { session.ChannelOpenConfirmationReceived -= Send; }
    }
}

/// <summary>A shell on the server, in a channel of its own on the connection that also runs commands.</summary>
internal sealed class SshShell(SshClient client, ShellStream stream, bool latin1) : IShell
{
    public bool IsConnected { get { try { return client.IsConnected; } catch (ObjectDisposedException) { return false; } } }

    public int Read(byte[] buffer)
    {
        try
        {
            if (!latin1) return stream.Read(buffer, 0, buffer.Length);
            // Each character of the old encoding takes up to two bytes in the new one.
            var old = new byte[buffer.Length / 2];
            var count = stream.Read(old, 0, old.Length);
            return Encoding.UTF8.GetBytes(Encoding.Latin1.GetString(old, 0, count), buffer);
        }
        catch (Exception e) when (e is SshException or IOException or ObjectDisposedException) { return 0; }
    }

    public void Write(byte[] data)
    {
        if (latin1) data = Encoding.Convert(Encoding.UTF8, Encoding.Latin1, data);
        try
        {
            stream.Write(data, 0, data.Length);
            stream.Flush();
        }
        // The reader notices as well, and tells.
        catch (Exception e) when (e is SshException or IOException or ObjectDisposedException or System.Net.Sockets.SocketException) { }
    }

    public void Resize(int columns, int rows)
    {
        try { stream.ChangeWindowSize((uint)columns, (uint)rows, 0, 0); }
        catch (Exception e) when (e is SshException or IOException or ObjectDisposedException or System.Net.Sockets.SocketException) { }
    }

    public void Dispose()
    {
        try { stream.Dispose(); }
        catch (Exception e) when (e is SshException or IOException or ObjectDisposedException or System.Net.Sockets.SocketException) { }
    }
}
