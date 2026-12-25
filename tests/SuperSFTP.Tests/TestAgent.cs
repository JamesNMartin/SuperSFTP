using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace SuperSFTP.Tests;

/// <summary>An SSH agent with one key.</summary>
internal sealed class TestAgent(string comment) : IDisposable
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private int _signed;

    public int Signed => _signed;
    public string PublicKey => "ecdsa-sha2-nistp256 " + Convert.ToBase64String(Blob);
    public void Dispose() => _key.Dispose();

    private byte[] Blob { get { var point = _key.ExportParameters(false).Q; return [.. Text("ecdsa-sha2-nistp256"), .. Text("nistp256"), .. String([4, .. point.X!, .. point.Y!])]; } }
    private static byte[] String(byte[] data) => [(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length, .. data];
    private static byte[] Text(string text) => String(Encoding.ASCII.GetBytes(text));
    // Leading zeros may not be sent, except for one before a high bit.
    private static byte[] Number(ReadOnlySpan<byte> data) { var n = data.TrimStart((byte)0).ToArray(); return String(n[0] >= 0x80 ? [0, .. n] : n); }

    public byte[] Answer(byte[] request)
    {
        if (request[0] == 11) return [12, 0, 0, 0, 1, .. String(Blob), .. Text(comment)];
        if (request[0] != 13) return [5];
        Interlocked.Increment(ref _signed);
        var start = 1 + 4 + Blob.Length;
        var length = BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(start));
        var signature = _key.SignData(request.AsSpan(start + 4, length), HashAlgorithmName.SHA256);
        return [14, .. String([.. Text("ecdsa-sha2-nistp256"), .. String([.. Number(signature.AsSpan(0, 32)), .. Number(signature.AsSpan(32))])])];
    }

    /// <summary>Answers on a named pipe, as the agent of Windows does, one client after the other.</summary>
    public async Task ServeAsync(string name, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(ct);
                try
                {
                    var head = new byte[4];
                    while (await pipe.ReadAtLeastAsync(head, 4, false, ct) == 4)
                    {
                        var request = new byte[BinaryPrimitives.ReadInt32BigEndian(head)];
                        await pipe.ReadExactlyAsync(request, ct);
                        await pipe.WriteAsync(String(Answer(request)), ct);
                    }
                }
                catch (IOException) { }
            }
        }
        catch (OperationCanceledException) { }
    }
}
