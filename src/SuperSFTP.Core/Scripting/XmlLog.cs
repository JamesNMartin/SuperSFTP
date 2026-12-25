using System.Xml;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.Sync;

namespace SuperSFTP.Core.Scripting;

/// <summary>Told what a script does: for the XML log, and for programs that drive the engine.</summary>
public interface IActionLog : IDisposable
{
    void BeginSession(string name);
    void BeginGroup(string command);
    void EndGroup();
    void Action(string name, IEnumerable<(string Name, string Value)> parameters, string? error = null, IEnumerable<FileItem>? files = null, FileItem? file = null);
    void Failure(string message);
    void Difference(SyncItem item);
    /// <summary>All that belongs to the transfer of a file was reported.</summary>
    void FileDone(string source) { }
}

/// <summary>Writes the operations of a script in WinSCP's XML log format, so existing consumers keep working.</summary>
public sealed class XmlLog : IActionLog
{
    public const string Namespace = "http://winscp.net/schema/session/1.0";
    private readonly XmlWriter _writer;
    private bool _inSession, _inGroup;
    public bool Groups { get; init; }

    public XmlLog(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _writer = XmlWriter.Create(path, new XmlWriterSettings { Indent = true, CloseOutput = true, CheckCharacters = false });
        _writer.WriteStartDocument();
    }

    internal static string Time(DateTime utc) => utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
    private void Element(string name, string value) { _writer.WriteStartElement(name, Namespace); _writer.WriteAttributeString("value", value); _writer.WriteEndElement(); }

    public void BeginSession(string name)
    {
        // A document has one root, so a second session of the same script continues in the first one's element.
        if (_inSession) return;
        _writer.WriteStartElement("session", Namespace);
        _writer.WriteAttributeString("name", name);
        _writer.WriteAttributeString("start", Time(DateTime.UtcNow));
        _inSession = true;
    }

    public void BeginGroup(string command)
    {
        if (!Groups || !_inSession || _inGroup) return;
        _writer.WriteStartElement("group", Namespace);
        _writer.WriteAttributeString("name", command);
        _writer.WriteAttributeString("start", Time(DateTime.UtcNow));
        _inGroup = true;
    }

    public void EndGroup() { if (_inGroup) { _writer.WriteEndElement(); _inGroup = false; } _writer.Flush(); }

    public void Action(string name, IEnumerable<(string Name, string Value)> parameters, string? error = null, IEnumerable<FileItem>? files = null, FileItem? file = null)
    {
        if (!_inSession) return;
        _writer.WriteStartElement(name, Namespace);
        foreach (var (n, v) in parameters) Element(n, v);
        if (files != null)
        {
            _writer.WriteStartElement("files", Namespace);
            foreach (var f in files) WriteFile(f, true);
            _writer.WriteEndElement();
        }
        if (file != null) WriteFile(file, false);
        _writer.WriteStartElement("result", Namespace);
        _writer.WriteAttributeString("success", error == null ? "true" : "false");
        if (error != null) _writer.WriteElementString("message", Namespace, error);
        _writer.WriteEndElement();
        _writer.WriteEndElement();
        _writer.Flush();
    }

    public void Failure(string message)
    {
        if (!_inSession) BeginSession("");
        _writer.WriteStartElement("failure", Namespace);
        _writer.WriteElementString("message", Namespace, message);
        _writer.WriteEndElement();
        _writer.Flush();
    }

    public void Difference(SyncItem item)
    {
        var parameters = new List<(string, string)> { ("action", item.Action.ToString().ToLowerInvariant()) };
        foreach (var f in new[] { item.Action is SyncAction.DownloadNew or SyncAction.DeleteRemote ? null : item.Local, item.Action is SyncAction.UploadNew or SyncAction.DeleteLocal ? null : item.Remote })
        {
            if (f == null) continue;
            parameters.Add(("type", f.IsDirectory ? "D" : "-"));
            parameters.Add(("filename", f.FullPath));
            if (!f.IsDirectory) parameters.Add(("size", f.Size.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            if (f.Modified is { } time) parameters.Add(("modification", Time(time)));
        }
        Action("difference", parameters);
    }

    private void WriteFile(FileItem f, bool withName)
    {
        _writer.WriteStartElement("file", Namespace);
        if (withName) Element("filename", f.Name);
        Element("type", f.Kind switch { FileKind.Directory => "D", FileKind.Link => "L", _ => "-" });
        if (!f.IsDirectory) Element("size", f.Size.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (f.Modified is { } time) Element("modification", Time(time));
        if (f.Permissions is { } p) Element("permissions", p.ToString());
        if (f.Owner.Length > 0) Element("owner", f.Owner);
        if (f.Group.Length > 0) Element("group", f.Group);
        _writer.WriteEndElement();
    }

    public void Dispose()
    {
        EndGroup();
        if (!_inSession) BeginSession("");
        _writer.WriteEndDocument();
        _writer.Dispose();
    }
}
