using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Security.Principal;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Authentication;
using Renci.SshNet.Messages.Connection;

namespace SuperSFTP.Core.FileSystems;

/// <summary>Logs in with the Kerberos ticket of the Windows account ("gssapi-with-mic", RFC 4462).</summary>
internal sealed class GssApiMethod(string user, string host, bool delegateCredentials, Action<string> log) : AuthenticationMethod(user)
{
    private const byte Request = 50, Response = 60, Token = 61, Error = 64, ErrorToken = 65, Mic = 66;
    private const string Service = "ssh-connection", Method = "gssapi-with-mic";
    // 1.2.840.113554.1.2.2, Kerberos 5
    private static readonly byte[] Kerberos = [0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x12, 0x01, 0x02, 0x02];

    private sealed class Outgoing(byte number, byte[] content) : FreeMessage(number, content);
    private sealed class ResponseMessage() : FreeMessage(Response, []);
    private sealed class TokenMessage() : FreeMessage(Token, []);
    private sealed class ErrorMessage() : FreeMessage(Error, []);
    private sealed class ErrorTokenMessage() : FreeMessage(ErrorToken, []);

    public override string Name => Method;

    public override AuthenticationResult Authenticate(Renci.SshNet.Session session)
    {
        var target = "host/" + FullName(host);
        using var gss = new NegotiateAuthentication(new NegotiateAuthenticationClientOptions
        {
            Package = "Kerberos", TargetName = target, Credential = CredentialCache.DefaultNetworkCredentials, RequiredProtectionLevel = ProtectionLevel.Sign, RequireMutualAuthentication = true,
            AllowedImpersonationLevel = delegateCredentials ? TokenImpersonationLevel.Delegation : TokenImpersonationLevel.Impersonation,
        });
        // Without a ticket the server need not be asked at all.
        var token = gss.GetOutgoingBlob([], out var status);
        if (status is not (NegotiateAuthenticationStatusCode.ContinueNeeded or NegotiateAuthenticationStatusCode.Completed)) { log($"No Kerberos ticket for {target} ({status})."); return AuthenticationResult.Failure; }
        log($"Attempting Kerberos authentication as {target}.");

        var result = AuthenticationResult.Failure;
        var finished = false;
        var replies = new Queue<FreeMessage>();
        using var signal = new AutoResetEvent(false);
        FreeMessage? Next()
        {
            while (true)
            {
                lock (replies) { if (replies.TryDequeue(out var reply)) return reply; if (finished) return null; }
                session.Wait(signal);
            }
        }
        void OnReply(object? sender, MessageEventArgs<ChannelDataMessage> e) { if (e.Message is FreeMessage m) { lock (replies) replies.Enqueue(m); signal.Set(); } }
        void Finish(AuthenticationResult with) { lock (replies) { result = with; finished = true; } signal.Set(); }

        List<Action> undo = [session.Accept<ResponseMessage>(Response), session.Accept<TokenMessage>(Token), session.Accept<ErrorMessage>(Error), session.Accept<ErrorTokenMessage>(ErrorToken)];
        session.ChannelDataReceived += OnReply;
        undo.Add(() => session.ChannelDataReceived -= OnReply);
        undo.Add(session.Subscribe("UserAuthenticationSuccessReceived", (_, _) => Finish(AuthenticationResult.Success)));
        undo.Add(session.Subscribe("UserAuthenticationFailureReceived", (_, e) =>
        {
            var failure = ((MessageEventArgs<FailureMessage>)e).Message;
            AllowedAuthentications = failure.AllowedAuthentications;
            Finish(failure.PartialSuccess ? AuthenticationResult.PartialSuccess : AuthenticationResult.Failure);
        }));
        try
        {
            session.Send(new Outgoing(Request, [.. Text(Username), .. Text(Service), .. Text(Method), 0, 0, 0, 1, .. String(Kerberos)]));
            if (Next() is not { MessageNumber: Response } chosen || !ReadString(chosen.Content).SequenceEqual(Kerberos)) return Ended();
            while (true)
            {
                if (token is { Length: > 0 }) session.Send(new Outgoing(Token, String(token)));
                if (status == NegotiateAuthenticationStatusCode.Completed) break;
                var reply = Next();
                if (reply is ErrorMessage) { log("The server reports a Kerberos error. " + Describe(reply.Content)); continue; }
                if (reply is null) return Ended();
                token = gss.GetOutgoingBlob(ReadString(reply.Content), out status);
                if (status is NegotiateAuthenticationStatusCode.ContinueNeeded or NegotiateAuthenticationStatusCode.Completed) continue;
                // The server waits for a token that will not come; a new request ends this one.
                log($"Kerberos authentication failed ({status}).");
                return AuthenticationResult.Failure;
            }
            var signature = new System.Buffers.ArrayBufferWriter<byte>();
            gss.ComputeIntegrityCheck([.. String(session.SessionId), Request, .. Text(Username), .. Text(Service), .. Text(Method)], signature);
            session.Send(new Outgoing(Mic, String(signature.WrittenSpan)));
            while (Next() != null) { }
            return Ended();
        }
        finally { foreach (var u in undo) u(); }

        AuthenticationResult Ended()
        {
            while (Next() != null) { }
            if (result == AuthenticationResult.Failure) log("The server refused the Kerberos login.");
            return result;
        }
    }

    /// <summary>Tickets are issued for full names.</summary>
    private static string FullName(string host)
    {
        if (host.Contains('.') && !IPAddress.TryParse(host, out _)) return host.TrimEnd('.').ToLowerInvariant();
        try { return Dns.GetHostEntry(host).HostName.ToLowerInvariant(); }
        catch (System.Net.Sockets.SocketException) { return host.ToLowerInvariant(); }
    }

    private static string Describe(byte[] error)
    {
        try { return error.Length > 12 ? Encoding.UTF8.GetString(ReadString(error.AsSpan(8))) : ""; }
        catch (ArgumentOutOfRangeException) { return ""; }
    }

    private static byte[] Text(string text) => String(Encoding.UTF8.GetBytes(text));
    private static byte[] String(ReadOnlySpan<byte> data)
    {
        var result = new byte[data.Length + 4];
        BinaryPrimitives.WriteInt32BigEndian(result, data.Length);
        data.CopyTo(result.AsSpan(4));
        return result;
    }
    private static byte[] ReadString(ReadOnlySpan<byte> data) => data.Slice(4, BinaryPrimitives.ReadInt32BigEndian(data)).ToArray();
}
