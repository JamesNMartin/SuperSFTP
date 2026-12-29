using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace SuperSFTP.Core.Scripting;

/// <summary>Writes what was done to a file that programs can read.</summary>
/// <remarks>Written after the public description at https://winscp.net/eng/docs/logging_xml and the schema that it links to.</remarks>
public sealed class XmlLog(string path) : IDisposable
{
    public const string Namespace = "http://winscp.net/schema/session/1.0";
    private static readonly XNamespace Ns = Namespace;

    private readonly Lock _gate = new();
    private XmlWriter? _writer;
    private (string Name, DateTime Start)? _group;
    private bool _groupOpen, _closed;

    /// <summary>Puts what one command does into an element of its own.</summary>
    public bool Groups { get; init; }
    /// <summary>For the first element, which is written with the first entry.</summary>
    public string SessionName { get; set; } = "";

    /// <summary>Begins a group, which is only written when something is put into it.</summary>
    public void BeginGroup(string name) { lock (_gate) { CloseGroup(); if (Groups) _group = (name, DateTime.UtcNow); } }
    public void EndGroup() { lock (_gate) CloseGroup(); }

    private void CloseGroup()
    {
        if (_groupOpen) { _writer!.WriteEndElement(); _writer.Flush(); }
        (_group, _groupOpen) = (null, false);
    }

    /// <summary>An element that holds one value.</summary>
    public static XElement Value(string name, object? value) => new(Ns + name, new XAttribute("value", Text(value)));
    /// <summary>An element with others in it.</summary>
    public static XElement Element(string name, params IEnumerable<object?> content) => new(Ns + name, content);

    private static string Text(object? value) => value switch
    {
        null => "",
        DateTime time => time.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => Clean(value.ToString()!),
    };

    /// <summary>Replaces characters that XML cannot hold, which the output of commands may have.</summary>
    private static string Clean(string text)
    {
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (i + 1 < text.Length && XmlConvert.IsXmlSurrogatePair(text[i + 1], text[i])) result.Append(text, i++, 2);
            else result.Append(XmlConvert.IsXmlChar(text[i]) ? text[i] : '\uFFFD');
        }
        return result.ToString();
    }

    /// <summary>Writes one operation, with its result at the end.</summary>
    /// <param name="error">Null when it worked.</param>
    public void Write(string operation, string? error, params IEnumerable<XElement?> details) =>
        Write(new XElement(Ns + operation, details, new XElement(Ns + "result", new XAttribute("success", error == null), error == null ? null : Message(error))));

    /// <summary>Writes that a command failed.</summary>
    public void Failure(string message) => Write(new XElement(Ns + "failure", Message(message)));

    private static XElement Message(string text) => new(Ns + "message", Clean(text));

    /// <summary>Writes an element made with <see cref="Element"/>.</summary>
    public void Write(XElement element)
    {
        lock (_gate)
        {
            if (_closed) return;
            Open();
            if (_group is { } group && !_groupOpen)
            {
                _writer!.WriteStartElement("group", Namespace);
                _writer.WriteAttributeString("name", Clean(group.Name));
                _writer.WriteAttributeString("start", Text(group.Start));
                _groupOpen = true;
            }
            element.WriteTo(_writer!);
            // A reader may look while the script runs, and what is done must be known when it is stopped.
            _writer!.Flush();
        }
    }

    private void Open()
    {
        if (_writer != null) return;
        var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var stream = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.Read);
        _writer = XmlWriter.Create(stream, new() { Indent = true, Encoding = new UTF8Encoding(false), CloseOutput = true });
        _writer.WriteStartDocument();
        _writer.WriteStartElement("session", Namespace);
        _writer.WriteAttributeString("name", Clean(SessionName));
        _writer.WriteAttributeString("start", Text(DateTime.UtcNow));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            Open();
            CloseGroup();
            _closed = true;
            _writer!.WriteEndDocument();
            _writer.Dispose();
        }
    }
}
