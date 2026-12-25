using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Core.Transfer;

public enum TransferMode { Binary, Ascii, Automatic }
public enum NameCase { NoChange, Upper, Lower, FirstUpper }
public enum ResumeSupport { On, Smart, Off }

/// <summary>How files are transferred. Mirrors WinSCP's transfer settings.</summary>
public sealed record CopyOptions
{
    public const string DefaultTextMask = "*.*html; *.htm; *.txt; *.php; *.php3; *.cgi; *.c; *.cpp; *.h; *.pas; *.bas; *.tex; *.pl; *.js; .htaccess; *.xtml; *.css; *.cfg; *.ini; *.sh; *.xml";

    public TransferMode Mode { get; set; } = TransferMode.Binary;
    public string TextMask { get; set; } = DefaultTextMask;
    public NameCase NameCase { get; set; }
    public bool ReplaceInvalidCharacters { get; set; } = true;
    public bool PreserveTime { get; set; } = true;
    public bool PreserveDirectoryTime { get; set; }
    public bool PreserveReadOnly { get; set; }
    public bool PreservePermissions { get; set; }
    /// <summary>Octal; used for uploads when <see cref="PreservePermissions"/> is on.</summary>
    public string Permissions { get; set; } = "644";
    public bool AddExecuteToDirectories { get; set; } = true;
    public bool IgnorePermissionErrors { get; set; }
    public ResumeSupport Resume { get; set; } = ResumeSupport.Smart;
    public long ResumeThreshold { get; set; } = 100 * 1024;
    public string FileMask { get; set; } = "";
    public bool ExcludeHidden { get; set; }
    public bool ExcludeEmptyDirectories { get; set; }
    public bool NewerOnly { get; set; }
    public bool CalculateSize { get; set; } = true;
    public bool RemoveBom { get; set; }
    public bool RemoveCtrlZ { get; set; }
    public bool ClearArchive { get; set; }
    /// <summary>KB/s; 0 is unlimited.</summary>
    public int SpeedLimit { get; set; }
    /// <summary>New names, for example "*.bak".</summary>
    public string NameMask { get; set; } = "*.*";

    /// <summary>Applies one value under the name that WinSCP's INI file has for it.</summary>
    public bool TrySetRaw(string name, string value)
    {
        var on = value.Trim() is not ("0" or "" or "false" or "off");
        var isNumber = long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number);
        switch (name.ToLowerInvariant())
        {
            case "transfermode" when isNumber && number is >= 0 and <= 2: Mode = (TransferMode)number; break;
            case "masks" when Files.FileMask.TryParse(value, out _, out _): TextMask = value; break;
            case "filenamecase" when isNumber && number is >= 0 and <= 3: NameCase = (NameCase)number; break;
            case "replaceinvalidchars" when isNumber: ReplaceInvalidCharacters = number != 0; break;
            case "preservetime": PreserveTime = on; break;
            case "preservetimedirs": PreserveDirectoryTime = on; break;
            case "preservereadonly": PreserveReadOnly = on; break;
            case "preserverights": PreservePermissions = on; break;
            case "text" when Files.Permissions.TryParse(value, out var rights): Permissions = rights.Octal; break;
            case "addxtodirectories": AddExecuteToDirectories = on; break;
            case "ignorepermerrors": IgnorePermissionErrors = on; break;
            case "resumesupport" when isNumber && number is >= 0 and <= 2: Resume = (ResumeSupport)number; break;
            case "resumethreshold" when isNumber && number >= 0: ResumeThreshold = number; break;
            case "includefilemask" when Files.FileMask.TryParse(value, out _, out _): FileMask = value; break;
            case "excludehiddenfiles": ExcludeHidden = on; break;
            case "excludeemptydirectories": ExcludeEmptyDirectories = on; break;
            case "neweronly": NewerOnly = on; break;
            case "calculatesize": CalculateSize = on; break;
            case "removebom": RemoveBom = on; break;
            case "removectrlz": RemoveCtrlZ = on; break;
            case "cleararchive": ClearArchive = on; break;
            case "cpslimit" when isNumber && number >= 0: SpeedLimit = (int)Math.Min(int.MaxValue, number / 1024); break;
            default: return false;
        }
        return true;
    }

    /// <summary>Applies "name=value" words, as after /rawtransfersettings.</summary>
    internal void SetRaw(IEnumerable<string> words)
    {
        foreach (var word in words)
            if (word.IndexOf('=') is not (> 0 and var eq) || !TrySetRaw(word[..eq], word[(eq + 1)..])) throw new Scripting.ScriptException($"Unknown or invalid raw setting '{word}'.");
    }

    public bool UsesText(string name) => Mode == TransferMode.Ascii || (Mode == TransferMode.Automatic && new FileMask(TextMask).Matches(name, false));

    public string Describe()
    {
        var defaults = new CopyOptions();
        var parts = new List<string> { L.F($"Transfer type: {L.T(Mode == TransferMode.Ascii ? "Text" : Mode.ToString())}") };
        if (NameCase != defaults.NameCase) parts.Add(L.F($"Filename modification: {L.T(NameCase switch { NameCase.Upper => "Upper case", NameCase.Lower => "Lower case", NameCase.FirstUpper => "First upper case", _ => "No change" })}"));
        if (PreservePermissions) parts.Add(L.F($"Set permissions: {Permissions}"));
        if (PreserveTime != defaults.PreserveTime) parts.Add(L.T("Do not preserve timestamp"));
        if (PreserveReadOnly) parts.Add(L.T("Preserve read-only"));
        if (FileMask.Length > 0) parts.Add(L.F($"File mask: {FileMask}"));
        if (ExcludeHidden) parts.Add(L.T("Exclude hidden files"));
        if (ExcludeEmptyDirectories) parts.Add(L.T("Exclude empty directories"));
        if (NewerOnly) parts.Add(L.T("New and updated files only"));
        if (SpeedLimit > 0) parts.Add(L.F($"Speed limit: {SpeedLimit} KB/s"));
        if (!CalculateSize) parts.Add(L.T("Do not calculate total size"));
        return string.Join("; ", parts);
    }
}
