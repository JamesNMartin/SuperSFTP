using System.Globalization;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.Scripting;

namespace SuperSFTP.Core.Transfer;

// The numbers of these three are in settings files and in scripts. They must stay.

/// <summary>Whether line ends are converted: never, always, or for the files that <see cref="CopyOptions.TextMask"/> names.</summary>
public enum TransferMode { Binary = 0, Ascii = 1, Automatic = 2 }

public enum NameCase { NoChange = 0, Upper = 1, Lower = 2, FirstUpper = 3 }

/// <summary>Whether files get a temporary name until they are complete: always, from a certain size on, or never.</summary>
public enum ResumeSupport { On = 0, Smart = 1, Off = 2 }

/// <summary>How files are transferred, and which.</summary>
public sealed record CopyOptions
{
    // Text files
    public TransferMode Mode { get; set; }
    public string TextMask { get; set; } =
        "*.txt; *.md; *.csv; *.log; *.htm; *.html; *.css; *.js; *.json; *.xml; *.svg; *.yml; *.yaml; *.ini; *.cfg; *.conf; *.sh; *.php; *.py; *.pl; *.rb; *.c; *.cpp; *.h; *.cs; *.java; *.sql; *.tex; .htaccess";
    /// <summary>For uploads: leaves out the mark at the beginning that says the text is UTF-8.</summary>
    public bool RemoveBom { get; set; }
    /// <summary>For uploads: leaves out the character with which old DOS programs end a text.</summary>
    public bool RemoveCtrlZ { get; set; }

    // Names
    /// <summary>The new names, as <see cref="Files.NameMask"/> reads them.</summary>
    public string NameMask { get; set; } = "*.*";
    public NameCase NameCase { get; set; }
    /// <summary>Writes characters that Windows does not allow in names as %XX, and turns them back when uploading.</summary>
    public bool ReplaceInvalidCharacters { get; set; } = true;

    // Attributes
    public bool PreserveTime { get; set; } = true;
    public bool PreserveDirectoryTime { get; set; }
    public bool PreserveReadOnly { get; set; }
    /// <summary>Whether the target gets permissions: those of the source, or <see cref="Permissions"/> when it has none.</summary>
    public bool PreservePermissions { get; set; }
    /// <summary>In octal digits.</summary>
    public string Permissions { get; set; } = "644";
    /// <summary>Lets everybody enter a directory who may read it.</summary>
    public bool AddExecuteToDirectories { get; set; } = true;
    public bool IgnorePermissionErrors { get; set; }
    /// <summary>For uploads: takes the "archive" attribute from the local file afterwards.</summary>
    public bool ClearArchive { get; set; }

    // Which files
    public string FileMask { get; set; } = "";
    public bool NewerOnly { get; set; }
    public bool ExcludeHidden { get; set; }
    public bool ExcludeEmptyDirectories { get; set; }

    // The transfer itself
    public ResumeSupport Resume { get; set; } = ResumeSupport.Smart;
    /// <summary>In bytes, for <see cref="ResumeSupport.Smart"/>.</summary>
    public long ResumeThreshold { get; set; } = 100 * 1024;
    /// <summary>In KB per second; 0 is no limit.</summary>
    public int SpeedLimit { get; set; }
    /// <summary>Adds up the sizes first, so that the progress can be shown.</summary>
    public bool CalculateSize { get; set; } = true;

    public bool UsesText(string name) => Mode switch
    {
        TransferMode.Ascii => true,
        TransferMode.Automatic => new FileMask(TextMask).Matches(name, directory: false),
        _ => false,
    };

    /// <summary>
    /// Changes one setting as scripts name it, which is as in WinSCP: see https://winscp.net/eng/docs/rawtransfersettings.
    /// False, and nothing changed, when the name is not known or the value not valid.
    /// </summary>
    public bool TrySetRaw(string name, string value)
    {
        value = value.Trim();
        return name.ToUpperInvariant() switch
        {
            "TRANSFERMODE" => Choice<TransferMode>(v => Mode = v),
            "MASKS" => Mask(v => TextMask = v),
            "REMOVEBOM" => Switch(v => RemoveBom = v),
            "REMOVECTRLZ" => Switch(v => RemoveCtrlZ = v),

            "FILENAMECASE" => Choice<NameCase>(v => NameCase = v),
            // Other numbers are characters to put in the place, for which there is no setting here.
            "REPLACEINVALIDCHARS" => Number(v => ReplaceInvalidCharacters = v != 0) || Switch(v => ReplaceInvalidCharacters = v),

            "PRESERVETIME" => Switch(v => PreserveTime = v),
            "PRESERVETIMEDIRS" => Switch(v => PreserveDirectoryTime = v),
            "PRESERVEREADONLY" => Switch(v => PreserveReadOnly = v),
            "PRESERVERIGHTS" => Switch(v => PreservePermissions = v),
            "TEXT" => Rights(v => Permissions = v),
            "ADDXTODIRECTORIES" => Switch(v => AddExecuteToDirectories = v),
            "IGNOREPERMERRORS" => Switch(v => IgnorePermissionErrors = v),
            "CLEARARCHIVE" => Switch(v => ClearArchive = v),

            "INCLUDEFILEMASK" => Mask(v => FileMask = v),
            "NEWERONLY" => Switch(v => NewerOnly = v),
            "EXCLUDEHIDDENFILES" => Switch(v => ExcludeHidden = v),
            "EXCLUDEEMPTYDIRECTORIES" => Switch(v => ExcludeEmptyDirectories = v),

            "RESUMESUPPORT" => Choice<ResumeSupport>(v => Resume = v),
            "RESUMETHRESHOLD" => Number(v => ResumeThreshold = v),
            // In bytes. Less than 1 KB must not become "no limit".
            "CPSLIMIT" => Number(v => SpeedLimit = v == 0 ? 0 : (int)Math.Clamp(v / 1024, 1, int.MaxValue)),
            "CALCULATESIZE" => Switch(v => CalculateSize = v),
            _ => false,
        };

        bool Switch(Action<bool> set)
        {
            bool? on = value.ToUpperInvariant() switch { "ON" or "1" or "YES" or "TRUE" => true, "OFF" or "0" or "NO" or "FALSE" => false, _ => null };
            if (on is { } v) set(v);
            return on != null;
        }

        bool Number(Action<long> set)
        {
            var valid = long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number);
            if (valid) set(number);
            return valid;
        }

        bool Choice<T>(Action<T> set) where T : struct, Enum
        {
            var valid = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && Enum.IsDefined((T)(object)number);
            if (valid) set((T)(object)number);
            return valid;
        }

        bool Mask(Action<string> set)
        {
            var valid = Files.FileMask.TryParse(value, out _, out _);
            if (valid) set(value);
            return valid;
        }

        bool Rights(Action<string> set)
        {
            var valid = Files.Permissions.TryParse(value, out var permissions);
            if (valid) set(permissions.Octal);
            return valid;
        }
    }

    /// <summary>Changes settings that a script gives as <c>name=value</c>.</summary>
    /// <exception cref="ScriptException">One of them is not valid. Those before it are changed.</exception>
    public void SetRaw(IEnumerable<string> settings)
    {
        foreach (var setting in settings)
        {
            var equals = setting.IndexOf('=');
            if (equals < 0 || !TrySetRaw(setting[..equals], setting[(equals + 1)..])) throw new ScriptException($"Unknown or invalid raw setting '{setting}'.");
        }
    }

    /// <summary>What differs from the usual, in one line for the user.</summary>
    public string Describe()
    {
        var mode = Mode switch { TransferMode.Ascii => L.T("Text"), TransferMode.Automatic => L.T("Automatic"), _ => L.T("Binary") };
        var names = NameCase switch { NameCase.Upper => L.T("Upper case"), NameCase.Lower => L.T("Lower case"), NameCase.FirstUpper => L.T("First upper case"), _ => null };
        string?[] parts =
        [
            L.F($"Transfer type: {mode}"),
            names == null ? null : L.F($"Filename modification: {names}"),
            PreservePermissions ? L.F($"Set permissions: {Permissions}") : null,
            PreserveTime ? null : L.T("Do not preserve timestamp"),
            PreserveReadOnly ? L.T("Preserve read-only") : null,
            FileMask.Length > 0 ? L.F($"File mask: {FileMask}") : null,
            ExcludeHidden ? L.T("Exclude hidden files") : null,
            ExcludeEmptyDirectories ? L.T("Exclude empty directories") : null,
            NewerOnly ? L.T("New and updated files only") : null,
            SpeedLimit > 0 ? L.F($"Speed limit: {SpeedLimit} KB/s") : null,
            CalculateSize ? null : L.T("Do not calculate total size"),
        ];
        return string.Join("; ", parts.OfType<string>());
    }
}
