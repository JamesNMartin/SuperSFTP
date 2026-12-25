using System.Buffers.Binary;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Connection;

namespace SuperSFTP.Core.FileSystems;

/// <summary>Lets programs on the server use the keys of the local SSH agent. The keys themselves never leave this computer.</summary>
internal static class AgentForwarding
{
    private const string ChannelType = "auth-agent@openssh.com";
    private const uint Window = 1 << 20, Packet = 32 * 1024;
    private const int LargestRequest = 256 * 1024;

    /// <summary>SSH.NET refuses channel types that it does not know, and the connection with them.</summary>
    private sealed class TolerantChannelOpen : ChannelOpenMessage
    {
        protected override void LoadData()
        {
            try { base.LoadData(); }
            catch (NotSupportedException) { } // everything but the type's own data has been read by then
        }
    }

    private sealed class RequestAgent : RequestInfo { public override string RequestName => "auth-agent-req@openssh.com"; }

    private static readonly Lazy<bool> Ready = new(() => { SshInternals.Replace<TolerantChannelOpen>("SSH_MSG_CHANNEL_OPEN"); return true; });

    /// <summary>Call before connecting.</summary>
    public static void Prepare() => _ = Ready.Value;

    /// <summary>Call after connecting, before the first command.</summary>
    public static void Attach(BaseClient client, Func<byte[], byte[]> agent, SessionLog log)
    {
        var session = SshInternals.Of(client);
        session.RegisterMessage("SSH_MSG_CHANNEL_OPEN");
        // Runs before the library's own handler lets the command start, because it was added earlier.
        session.ChannelOpenConfirmationReceived += (_, e) => session.Send(new ChannelRequestMessage(e.Message.RemoteChannelNumber, new RequestAgent()));
        session.ChannelOpenReceived += (_, e) =>
        {
            if (Encoding.ASCII.GetString(e.Message.ChannelType) != ChannelType) return;
            log.Info("The server uses the forwarded SSH agent.");
            _ = new Link(session, session.NextChannel(), e.Message, agent);
        };
        log.Info("SSH agent forwarding is on.");
    }

    /// <summary>One program on the server that talks to the agent.</summary>
    private sealed class Link
    {
        private readonly Renci.SshNet.Session _session;
        private readonly uint _local, _remote, _packet;
        private readonly Func<byte[], byte[]> _agent;
        private readonly Lock _gate = new();
        private readonly MemoryStream _input = new();
        private readonly SemaphoreSlim _room = new(0);
        private long _window;
        private Task _work = Task.CompletedTask;
        private bool _closed;

        public Link(Renci.SshNet.Session session, uint local, ChannelOpenMessage open, Func<byte[], byte[]> agent)
        {
            (_session, _local, _remote, _packet, _window, _agent) = (session, local, open.LocalChannelNumber, Math.Min(open.MaximumPacketSize, Packet), open.InitialWindowSize, agent);
            session.ChannelDataReceived += OnData;
            session.ChannelWindowAdjustReceived += OnAdjust;
            session.ChannelEofReceived += OnEof;
            session.ChannelCloseReceived += OnClose;
            session.Send(new ChannelOpenConfirmationMessage(_remote, Window, Packet, local));
        }

        private void OnData(object? sender, MessageEventArgs<ChannelDataMessage> e)
        {
            if (e.Message.LocalChannelNumber != _local) return;
            _input.Write(e.Message.Data, e.Message.Offset, e.Message.Size);
            Do(() => { _session.Send(new ChannelWindowAdjustMessage(_remote, (uint)e.Message.Size)); return Task.CompletedTask; });
            while (true)
            {
                var data = _input.ToArray();
                if (data.Length < 4) return;
                var length = BinaryPrimitives.ReadUInt32BigEndian(data);
                if (length > LargestRequest) { Do(CloseAsync); return; }
                if (data.Length < 4 + length) return;
                _input.SetLength(0);
                _input.Write(data.AsSpan((int)(4 + length)));
                Do(() => AnswerAsync(data[4..(int)(4 + length)]));
            }
        }

        private async Task AnswerAsync(byte[] request)
        {
            byte[] reply;
            try { reply = _agent(request); }
            catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException) { reply = [5]; } // SSH_AGENT_FAILURE
            var data = new byte[reply.Length + 4];
            BinaryPrimitives.WriteInt32BigEndian(data, reply.Length);
            reply.CopyTo(data, 4);
            for (var offset = 0; offset < data.Length;)
            {
                while (Interlocked.Read(ref _window) <= 0) { if (_closed) return; await _room.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
                var size = (int)Math.Min(Math.Min(data.Length - offset, _packet), Interlocked.Read(ref _window));
                Interlocked.Add(ref _window, -size);
                _session.Send(new ChannelDataMessage(_remote, data, offset, size));
                offset += size;
            }
        }

        private void OnAdjust(object? sender, MessageEventArgs<ChannelWindowAdjustMessage> e) { if (e.Message.LocalChannelNumber != _local) return; Interlocked.Add(ref _window, e.Message.BytesToAdd); _room.Release(); }
        private void OnEof(object? sender, MessageEventArgs<ChannelEofMessage> e) { if (e.Message.LocalChannelNumber == _local) Do(CloseAsync); }
        private void OnClose(object? sender, MessageEventArgs<ChannelCloseMessage> e)
        {
            if (e.Message.LocalChannelNumber != _local) return;
            _session.ChannelDataReceived -= OnData;
            _session.ChannelWindowAdjustReceived -= OnAdjust;
            _session.ChannelEofReceived -= OnEof;
            _session.ChannelCloseReceived -= OnClose;
            Do(CloseAsync);
        }

        private Task CloseAsync()
        {
            if (!_closed) _session.Send(new ChannelCloseMessage(_remote));
            _closed = true;
            return Task.CompletedTask;
        }

        /// <summary>Works in order, and off the thread that receives: sending there can wait for something that only it can receive.</summary>
        private void Do(Func<Task> action)
        {
            lock (_gate) _work = _work.ContinueWith(async _ =>
            {
                try { await action().ConfigureAwait(false); }
                catch (Exception e) when (e is SshException or IOException or ObjectDisposedException or System.Net.Sockets.SocketException) { _closed = true; }
            }, TaskScheduler.Default).Unwrap();
        }
    }
}
