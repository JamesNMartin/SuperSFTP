using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Security;

namespace SuperSFTP.Core.FileSystems;

/// <summary>Client for the ssh-agent protocol: the Windows OpenSSH agent, and Pageant.</summary>
internal static class SshAgent
{
    private const byte RequestIdentities = 11, IdentitiesAnswer = 12, SignRequest = 13, SignResponse = 14;

    public sealed class Key(Func<byte[], byte[]> agent, byte[] blob, string comment) : IPrivateKeySource
    {
        public string Comment { get; } = comment;
        public string Fingerprint { get; } = "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=');
        public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms { get; } = Create(agent, blob);

        private static HostAlgorithm[] Create(Func<byte[], byte[]> agent, byte[] blob)
        {
            var type = Encoding.ASCII.GetString(ReadString(blob, 0, out _));
            return type switch
            {
                "ssh-rsa" => [new Algorithm("rsa-sha2-512", agent, blob, 4), new Algorithm("rsa-sha2-256", agent, blob, 2), new Algorithm("ssh-rsa", agent, blob, 0)],
                "ssh-rsa-cert-v01@openssh.com" => [new Algorithm("rsa-sha2-512-cert-v01@openssh.com", agent, blob, 4), new Algorithm("rsa-sha2-256-cert-v01@openssh.com", agent, blob, 2)],
                _ => [new Algorithm(type, agent, blob, 0)],
            };
        }
    }

    private sealed class Algorithm(string name, Func<byte[], byte[]> agent, byte[] blob, uint flags) : HostAlgorithm(name)
    {
        public override byte[] Data => blob;

        public override byte[] Sign(byte[] data)
        {
            var flagBytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(flagBytes, flags);
            var reply = agent([SignRequest, .. WithLength(blob), .. WithLength(data), .. flagBytes]);
            if (reply.Length < 5 || reply[0] != SignResponse) throw new CryptographicException("The SSH agent refused to sign with the key.");
            return ReadString(reply, 1, out _);
        }

        public override bool VerifySignature(byte[] data, byte[] signature) => throw new NotSupportedException();
    }

    /// <summary>Tests put their own agent here, so that they never touch the user's.</summary>
    internal static Func<byte[], byte[]>? Substitute { get; set; }

    private static (string Name, Func<byte[], byte[]> Send)[] Agents => Substitute is { } s ? [("Test agent", s)] : [("OpenSSH agent", SendOpenSsh), ("Pageant", SendPageant)];

    /// <summary>The running agent, and the one with keys if there are two.</summary>
    public static Func<byte[], byte[]>? Find()
    {
        Func<byte[], byte[]>? found = null;
        foreach (var (_, send) in Agents)
        {
            try
            {
                var reply = send([RequestIdentities]);
                if (reply.Length < 5 || reply[0] != IdentitiesAnswer) continue;
                if (BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(1)) > 0) return send;
                found ??= send;
            }
            catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException) { }
        }
        return found;
    }

    /// <summary>Keys held by every agent that is running; empty when none is.</summary>
    public static List<Key> GetKeys(SessionLog log)
    {
        var keys = new List<Key>();
        foreach (var (name, send) in Agents)
        {
            try
            {
                var reply = send([RequestIdentities]);
                if (reply.Length < 5 || reply[0] != IdentitiesAnswer) continue;
                var count = BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(1));
                var offset = 5;
                for (var i = 0; i < count; i++)
                {
                    var blob = ReadString(reply, offset, out offset);
                    var comment = Encoding.UTF8.GetString(ReadString(reply, offset, out offset));
                    keys.Add(new Key(send, blob, comment));
                }
                log.Info($"{name} has {count} SSH key(s).");
            }
            catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException) { }
        }
        return [.. keys.DistinctBy(k => k.Fingerprint)];
    }

    private static byte[] SendOpenSsh(byte[] message)
    {
        using var pipe = new NamedPipeClientStream(".", "openssh-ssh-agent", PipeDirection.InOut);
        pipe.Connect(100);
        pipe.Write(WithLength(message));
        pipe.Flush();
        var header = new byte[4];
        pipe.ReadExactly(header);
        var length = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (length > 1 << 20) throw new IOException("Unexpected reply from the SSH agent.");
        var reply = new byte[length];
        pipe.ReadExactly(reply);
        return reply;
    }

    private static byte[] SendPageant(byte[] message)
    {
        const int size = 256 * 1024;
        var window = FindWindow("Pageant", "Pageant");
        if (window == 0) throw new InvalidOperationException("Pageant is not running.");
        var name = $"PageantRequest{Environment.CurrentManagedThreadId:x8}";
        using var map = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(name, size);
        using var view = map.CreateViewAccessor();
        var request = WithLength(message);
        view.WriteArray(0, request, 0, request.Length);
        var nameBytes = Encoding.ASCII.GetBytes(name + "\0");
        var pinned = GCHandle.Alloc(nameBytes, GCHandleType.Pinned);
        try
        {
            var data = new CopyData { Kind = unchecked((nint)0x804E50BA), Size = nameBytes.Length, Pointer = pinned.AddrOfPinnedObject() };
            if (SendMessage(window, 0x004A, 0, ref data) == 0) throw new InvalidOperationException("Pageant did not answer.");
        }
        finally { pinned.Free(); }
        var header = new byte[4];
        view.ReadArray(0, header, 0, 4);
        var length = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (length > size - 4) throw new IOException("Unexpected reply from Pageant.");
        var reply = new byte[length];
        view.ReadArray(4, reply, 0, reply.Length);
        return reply;
    }

    private static byte[] WithLength(byte[] data)
    {
        var result = new byte[data.Length + 4];
        BinaryPrimitives.WriteUInt32BigEndian(result, (uint)data.Length);
        data.CopyTo(result, 4);
        return result;
    }

    private static byte[] ReadString(byte[] data, int offset, out int next)
    {
        var length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset)));
        next = offset + 4 + length;
        return data.AsSpan(offset + 4, length).ToArray();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CopyData { public nint Kind; public int Size; public nint Pointer; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string className, string windowName);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint SendMessage(nint window, uint message, nint wParam, ref CopyData data);
}
