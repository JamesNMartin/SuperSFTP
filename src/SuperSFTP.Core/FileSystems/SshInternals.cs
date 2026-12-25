using System.Reflection;
using Renci.SshNet;
using Renci.SshNet.Messages;
using Renci.SshNet.Messages.Connection;

namespace SuperSFTP.Core.FileSystems;

/// <summary>
/// The parts of SSH.NET that agent forwarding and Kerberos need and that it does not publish. The package version is pinned,
/// and the tests against real servers show whether a newer one still has them.
/// </summary>
internal static class SshInternals
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
    private static readonly Type SessionType = typeof(Renci.SshNet.Session);
    private static readonly Action<Renci.SshNet.Session, Message> SendMessage = Method("SendMessage", typeof(Message)).CreateDelegate<Action<Renci.SshNet.Session, Message>>();
    private static readonly Action<Renci.SshNet.Session, WaitHandle> WaitOnHandle = Method("WaitOnHandle", typeof(WaitHandle)).CreateDelegate<Action<Renci.SshNet.Session, WaitHandle>>();
    private static readonly MethodInfo NextNumber = (SessionType.GetProperty("NextChannelNumber", Hidden) ?? throw Missing("NextChannelNumber")).GetGetMethod(true)!;
    private static readonly PropertyInfo ClientSession = typeof(BaseClient).GetProperty("Session", Hidden) ?? throw Missing("Session");
    private static readonly Type Factory = SessionType.Assembly.GetType("Renci.SshNet.SshMessageFactory") ?? throw Missing("SshMessageFactory");

    private static NotSupportedException Missing(string name) => new($"This version of SSH.NET has no {name}.");
    private static MethodInfo Method(string name, Type argument) => SessionType.GetMethod(name, Hidden, [argument]) ?? throw Missing(name);

    public static void Send(this Renci.SshNet.Session session, Message message) => SendMessage(session, message);
    /// <summary>Waits, and fails when the connection breaks meanwhile.</summary>
    public static void Wait(this Renci.SshNet.Session session, WaitHandle handle) => WaitOnHandle(session, handle);
    public static uint NextChannel(this Renci.SshNet.Session session) => (uint)NextNumber.Invoke(session, null)!;
    public static Renci.SshNet.Session Of(BaseClient client) => (Renci.SshNet.Session?)ClientSession.GetValue(client) ?? throw new InvalidOperationException("The client is not connected.");

    public static Action Subscribe(this Renci.SshNet.Session session, string name, EventHandler<EventArgs> handler)
    {
        var e = SessionType.GetEvent(name, Hidden) ?? throw Missing(name);
        var bound = Delegate.CreateDelegate(e.EventHandlerType!, handler.Target, handler.Method);
        e.GetAddMethod(true)!.Invoke(session, [bound]);
        return () => e.GetRemoveMethod(true)!.Invoke(session, [bound]);
    }

    private static object Metadata<T>(byte id, string name, byte number) where T : Message, new() =>
        Activator.CreateInstance((Factory.GetNestedType("MessageMetadata`1", Hidden) ?? throw Missing("MessageMetadata")).MakeGenericType(typeof(T)), id, name, number)!;

    /// <summary>Lets one session read a message that the library does not know, until the returned action runs.</summary>
    public static Action Accept<T>(this Renci.SshNet.Session session, byte number) where T : Message, new()
    {
        var factory = (SessionType.GetField("_sshMessageFactory", Hidden) ?? throw Missing("_sshMessageFactory")).GetValue(session);
        var table = (Array)(Factory.GetField("_enabledMessagesByNumber", Hidden) ?? throw Missing("_enabledMessagesByNumber")).GetValue(factory)!;
        table.SetValue(Metadata<T>(0, "", number), number);
        return () => table.SetValue(null, number);
    }

    /// <summary>Replaces how one kind of message is read, for all sessions opened from now on.</summary>
    public static void Replace<T>(string name) where T : Message, new()
    {
        var all = (Array)(Factory.GetField("AllMessages", Hidden) ?? throw Missing("AllMessages")).GetValue(null)!;
        var byName = (System.Collections.IDictionary)(Factory.GetField("MessagesByName", Hidden) ?? throw Missing("MessagesByName")).GetValue(null)!;
        for (var i = 0; i < all.Length; i++)
        {
            var old = all.GetValue(i)!;
            object Value(string property) => old.GetType().GetProperty(property, Hidden)!.GetValue(old)!;
            if ((string)Value("Name") != name) continue;
            var replacement = Metadata<T>((byte)Value("Id"), name, (byte)Value("Number"));
            all.SetValue(replacement, i);
            byName[name] = replacement;
            return;
        }
        throw Missing(name);
    }
}

/// <summary>A message with free content. It borrows the type of channel data, whose event is public.</summary>
internal abstract class FreeMessage : ChannelDataMessage
{
    private readonly byte _number;
    private byte[] _content = [];
    public override byte MessageNumber => _number;
    public override string MessageName => "SSH_MSG_" + _number;
    public byte[] Content => _content;
    protected FreeMessage(byte number, byte[] content) => (_number, _content) = (number, content);
    protected override int BufferCapacity => 1 + _content.Length;
    protected override void SaveData() => Write(_content);
    protected override void LoadData() => _content = ReadBytes();
}
