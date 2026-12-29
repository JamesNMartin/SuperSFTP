using System.Globalization;
using System.Text;
using System.Xml;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Automation;

/// <summary>Writes what a session does as XML, for other programs to read.</summary>
/// <remarks>Written after the public description at https://winscp.net/eng/docs/logging_xml.</remarks>
internal sealed class OperationLog : IDisposable
{
    private const string Namespace = "http://winscp.net/schema/session/1.0";
    private readonly XmlWriter _writer;
    private readonly Lock _gate = new();

    public OperationLog(string path, string sessionName)
    {
        path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Names on servers can have characters that XML does not know.
        _writer = XmlWriter.Create(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read), new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false), CheckCharacters = false, CloseOutput = true });
        _writer.WriteStartDocument();
        _writer.WriteStartElement("session", Namespace);
        _writer.WriteAttributeString("name", sessionName);
        _writer.WriteAttributeString("start", Time(DateTime.UtcNow));
        _writer.Flush();
    }

    /// <param name="values">Elements with their values. Those without a value are left out.</param>
    public void Write(string operation, string? error, params ReadOnlySpan<(string Name, object? Value)> values) => Write(operation, error, null, values);

    public void WriteFiles(string directory, IEnumerable<FileItem> files) => Write("ls", null, () =>
    {
        _writer.WriteStartElement("files", Namespace);
        foreach (var file in files) WriteFile(file, true);
        _writer.WriteEndElement();
    }, ("destination", directory));

    public void WriteFile(FileItem file) => Write("stat", null, () => WriteFile(file, false), ("filename", file.FullPath));

    private void Write(string operation, string? error, Action? more, params ReadOnlySpan<(string Name, object? Value)> values)
    {
        lock (_gate)
        {
            if (_writer.WriteState == WriteState.Closed) return;
            _writer.WriteStartElement(operation, Namespace);
            foreach (var (name, value) in values) WriteValue(name, value);
            more?.Invoke();
            _writer.WriteStartElement("result", Namespace);
            _writer.WriteAttributeString("success", error == null ? "true" : "false");
            foreach (var line in error?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? []) _writer.WriteElementString("message", Namespace, line);
            _writer.WriteEndElement();
            _writer.WriteEndElement();
            _writer.Flush();
        }
    }

    private void WriteFile(FileItem file, bool withName)
    {
        _writer.WriteStartElement("file", Namespace);
        if (withName) WriteValue("filename", file.Name);
        WriteValue("type", file.IsDirectory ? "d" : "-");
        if (!file.IsDirectory) WriteValue("size", file.Size);
        WriteValue("modification", file.Modified);
        WriteValue("permissions", file.Permissions);
        WriteValue("owner", file.Owner);
        WriteValue("group", file.Group);
        _writer.WriteEndElement();
    }

    private void WriteValue(string name, object? value)
    {
        var text = value switch { null => "", DateTime time => Time(time.ToUniversalTime()), IFormattable f => f.ToString(null, CultureInfo.InvariantCulture), _ => value.ToString()! };
        if (text.Length == 0) return;
        _writer.WriteStartElement(name, Namespace);
        _writer.WriteAttributeString("value", text);
        _writer.WriteEndElement();
    }

    private static string Time(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public void Dispose() { lock (_gate) if (_writer.WriteState != WriteState.Closed) { _writer.WriteEndDocument(); _writer.Dispose(); } }
}
