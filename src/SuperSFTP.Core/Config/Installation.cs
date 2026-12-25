using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace SuperSFTP.Core.Config;

public sealed record InstallOptions(string Folder, bool StartMenu = true, bool Desktop = false, bool SendTo = true, bool Protocols = true, bool SearchPath = false);

/// <summary>
/// Installs the program for the current user, which needs no administrator, and removes it again. Everything that it
/// adds to Windows is recorded, so that removing takes out no more than that.
/// </summary>
public sealed class Installation
{
    public const string Program = "SuperSFTP.exe", AutomationServer = "SuperSFTP.Automation.exe";
    private const string Name = "SuperSFTP", ProgId = "SuperSFTP.Url", Manifest = "installed-files.txt";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SuperSFTP", CapabilitiesKey = @"Software\SuperSFTP\Capabilities";
    /// <summary>The folder of settings that makes a copy of the program portable. It is never installed or removed.</summary>
    public const string PortableFolder = "Settings";

    /// <summary>Stands in for HKEY_CURRENT_USER in the tests.</summary>
    public RegistryKey User { get; init; } = Registry.CurrentUser;
    public string StartMenuFolder { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
    public string DesktopFolder { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    public string SendToFolder { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.SendTo);

    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", Name);

    /// <summary>The options of the installed version, or null when there is none.</summary>
    public InstallOptions? Current
    {
        get
        {
            using var key = User.OpenSubKey(UninstallKey);
            if (key?.GetValue("InstallLocation") is not string { Length: > 0 } folder) return null;
            bool Has(string name) => key.GetValue(name) is 1;
            return new(folder, Has("StartMenu"), Has("Desktop"), Has("SendTo"), Has("Protocols"), Has("SearchPath"));
        }
    }

    /// <summary>Copies the program and registers it. Installing over an earlier version updates it.</summary>
    public void Install(string source, InstallOptions options, string version, IProgress<double>? progress = null)
    {
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var target = CheckFolder(source, options.Folder);
        var files = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(source, f))
            .Where(f => f != Manifest && !f.StartsWith(PortableFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)).ToList();
        if (!files.Contains(Program, StringComparer.OrdinalIgnoreCase)) throw new FileNotFoundException(L.F($"File or folder '{Path.Combine(source, Program)}' does not exist."));
        ThrowIfRunning(target);

        var earlier = Current;
        if (earlier != null) Unregister(earlier);
        // An earlier version in another folder goes, or nothing would ever remove it.
        if (earlier != null && !Same(earlier.Folder, target)) { ThrowIfRunning(earlier.Folder); DeleteFiles(earlier.Folder, ReadManifest(earlier.Folder)); }

        Directory.CreateDirectory(target);
        var old = ReadManifest(target);
        // Written first: an installation that breaks off can still be removed.
        File.WriteAllLines(Path.Combine(target, Manifest), files.Union(old, StringComparer.OrdinalIgnoreCase));
        long size = 0;
        for (var i = 0; i < files.Count; i++)
        {
            var to = Path.Combine(target, files[i]);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(Path.Combine(source, files[i]), to, true);
            size += new FileInfo(to).Length;
            progress?.Report((i + 1.0) / files.Count);
        }
        DeleteFiles(target, [.. old.Except(files, StringComparer.OrdinalIgnoreCase)], manifest: false);
        File.WriteAllLines(Path.Combine(target, Manifest), files);
        Register(options with { Folder = target }, version, size);
    }

    /// <summary>Removes the registration, and the files as soon as this program has ended when it is one of them.</summary>
    /// <returns>False when a helper removes the files after this process ends.</returns>
    public bool Uninstall()
    {
        var options = Current ?? throw new IOException(L.T("SuperSFTP is not installed for this user."));
        ThrowIfRunning(options.Folder);
        var files = ReadManifest(options.Folder);
        Unregister(options);
        if (Path.GetDirectoryName(Environment.ProcessPath) is { } here && Same(here, options.Folder)) { DeleteAfterExit(options.Folder, files); return false; }
        DeleteFiles(options.Folder, files);
        return true;
    }

    private static string CheckFolder(string source, string folder)
    {
        if (folder.Trim().Length == 0 || !Path.IsPathFullyQualified(folder)) throw new IOException(L.T("Enter the full path of a folder."));
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (Path.GetPathRoot(target) is { } root && Same(root, target)) throw new IOException(L.T("Choose a folder, not a whole drive."));
        if (Same(source, target) || Inside(source, target) || Inside(target, source)) throw new IOException(L.T("The program cannot be installed into the folder that it runs from."));
        // Files of the same name that belong to something else would be overwritten, and later removed.
        if (Directory.Exists(target) && !File.Exists(Path.Combine(target, Manifest)) && Directory.EnumerateFileSystemEntries(target).Any())
            throw new IOException(L.F($"The folder '{target}' has other files in it. Choose an empty or a new one."));
        return target;
    }

    private static bool Same(string a, string b) => Path.TrimEndingDirectorySeparator(a).Equals(Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);
    private static bool Inside(string folder, string path) => path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static void ThrowIfRunning(string folder)
    {
        foreach (var process in Process.GetProcessesByName("SuperSFTP").Concat(Process.GetProcessesByName("SuperSFTP.Console")).Concat(Process.GetProcessesByName("SuperSFTP.Automation")))
        {
            using (process)
            {
                try { if (process.Id == Environment.ProcessId || process.MainModule?.FileName is not { } file || !Inside(folder, file)) continue; }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException) { continue; } // of another user, or just ended
                throw new IOException(L.T("SuperSFTP is running. Close it and try again."));
            }
        }
    }

    // ---- Files ----

    /// <summary>The installed files. A damaged list must not lead to files elsewhere.</summary>
    private static List<string> ReadManifest(string folder)
    {
        var list = Path.Combine(folder, Manifest);
        return !File.Exists(list) ? [] : [.. File.ReadAllLines(list).Where(f => f.Length > 0 && !Path.IsPathRooted(f) && Inside(folder, Path.GetFullPath(Path.Combine(folder, f))))];
    }

    /// <summary>The folders of the files, the deepest first.</summary>
    private static List<string> FoldersOf(IEnumerable<string> files)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
            for (var folder = Path.GetDirectoryName(file); !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder)) folders.Add(folder);
        return [.. folders.OrderByDescending(f => f.Length), ""];
    }

    /// <summary>Deletes the listed files, and folders only when nothing else is in them.</summary>
    private static void DeleteFiles(string folder, List<string> files, bool manifest = true)
    {
        foreach (var file in manifest ? files.Append(Manifest) : files) File.Delete(Path.Combine(folder, file));
        foreach (var sub in FoldersOf(files))
        {
            var path = Path.Combine(folder, sub);
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
        }
    }

    /// <summary>A running program cannot delete its own file, so PowerShell, which every Windows has, waits for its end.</summary>
    private static void DeleteAfterExit(string folder, List<string> files)
    {
        const string script = """
            $ErrorActionPreference = 'SilentlyContinue'
            Wait-Process -Id $env:SSFTP_PROCESS -Timeout 120
            $files = @(Get-Content -LiteralPath $env:SSFTP_FILES -Encoding UTF8 | ForEach-Object { Join-Path $env:SSFTP_FOLDER $_ })
            for ($i = 0; $i -lt 30 -and $files.Count; $i++) {
              foreach ($f in $files) { Remove-Item -LiteralPath $f -Force }
              $files = @($files | Where-Object { Test-Path -LiteralPath $_ })
              if ($files.Count) { Start-Sleep -Milliseconds 500 }
            }
            foreach ($d in Get-Content -LiteralPath $env:SSFTP_FOLDERS -Encoding UTF8) { try { [IO.Directory]::Delete((Join-Path $env:SSFTP_FOLDER $d)) } catch { } }
            Remove-Item -LiteralPath $env:SSFTP_FILES, $env:SSFTP_FOLDERS -Force
            """;
        var (fileList, folderList) = (Path.GetTempFileName(), Path.GetTempFileName());
        File.WriteAllLines(fileList, files.Append(Manifest), Encoding.UTF8);
        File.WriteAllLines(folderList, FoldersOf(files).Select(f => f.Length == 0 ? "." : f), Encoding.UTF8);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath(),
            Environment = { ["SSFTP_PROCESS"] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture), ["SSFTP_FOLDER"] = folder, ["SSFTP_FILES"] = fileList, ["SSFTP_FOLDERS"] = folderList },
        };
        foreach (var a in (string[])["-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))]) start.ArgumentList.Add(a);
        Process.Start(start)?.Dispose();
    }

    // ---- What Windows knows of the program ----

    private void Register(InstallOptions o, string version, long size)
    {
        var program = Path.Combine(o.Folder, Program);
        using (var key = User.CreateSubKey(UninstallKey))
        {
            foreach (var (name, value) in new (string, string)[]
            {
                ("DisplayName", Name), ("DisplayVersion", version), ("DisplayIcon", program), ("InstallLocation", o.Folder), ("Publisher", Name),
                ("UninstallString", $"\"{program}\" /uninstall"), ("QuietUninstallString", $"\"{program}\" /uninstall /silent"),
            }) key.SetValue(name, value);
            foreach (var (name, on) in new[] { ("StartMenu", o.StartMenu), ("Desktop", o.Desktop), ("SendTo", o.SendTo), ("Protocols", o.Protocols), ("SearchPath", o.SearchPath), ("NoModify", true), ("NoRepair", true) })
                key.SetValue(name, on ? 1 : 0);
            key.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, size / 1024));
        }
        if (o.StartMenu) Shortcut(StartMenuFolder, Name, program);
        if (o.Desktop) Shortcut(DesktopFolder, Name, program);
        if (o.SendTo) Shortcut(SendToFolder, SendToName, program, "/upload");
        if (o.Protocols) RegisterProtocols(program);
        if (o.SearchPath) AddToSearchPath(o.Folder);
        if (Path.Combine(o.Folder, AutomationServer) is var server && File.Exists(server)) RegisterAutomation(server);
    }

    private void Unregister(InstallOptions o)
    {
        var program = Path.Combine(o.Folder, Program);
        foreach (var file in new[] { (o.StartMenu, StartMenuFolder, Name), (o.Desktop, DesktopFolder, Name), (o.SendTo, SendToFolder, SendToName) }.Where(s => s.Item1)) File.Delete(Path.Combine(file.Item2, file.Item3 + ".lnk"));
        if (o.Protocols) UnregisterProtocols(program);
        if (o.SearchPath) RemoveFromSearchPath(o.Folder);
        UnregisterAutomation(Path.Combine(o.Folder, AutomationServer));
        User.DeleteSubKeyTree(UninstallKey, false);
    }

    private const string SendToName = "SuperSFTP (upload)";

    private static void Shortcut(string folder, string name, string program, string arguments = "")
    {
        Directory.CreateDirectory(folder);
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
        var link = shell.CreateShortcut(Path.Combine(folder, name + ".lnk"));
        link.TargetPath = program;
        link.Arguments = arguments;
        link.WorkingDirectory = Path.GetDirectoryName(program);
        link.Save();
    }

    private static string OpenCommand(string program) => $"\"{program}\" /unsafe \"%1\"";

    /// <summary>
    /// Offers the program for the addresses of its protocols in Settings, Default apps. It also opens those that no other
    /// program handles; one that already has a program keeps it.
    /// </summary>
    public void RegisterProtocols(string program)
    {
        Record(program, "Protocols", true);
        Handler(ProgId);
        using (var capabilities = User.CreateSubKey(CapabilitiesKey))
        {
            capabilities.SetValue("ApplicationName", Name);
            capabilities.SetValue("ApplicationDescription", "SFTP, SCP, FTP, WebDAV, S3");
            capabilities.SetValue("ApplicationIcon", $"{program},0");
            using var urls = capabilities.CreateSubKey("URLAssociations");
            foreach (var scheme in SessionUrl.LinkSchemes) urls.SetValue(scheme, ProgId);
        }
        using (var applications = User.CreateSubKey(@"Software\RegisteredApplications")) applications.SetValue(Name, CapabilitiesKey);
        foreach (var scheme in SessionUrl.LinkSchemes)
        {
            using var own = User.OpenSubKey($@"Software\Classes\{scheme}");
            using var machine = Registry.ClassesRoot.OpenSubKey($@"{scheme}\shell\open\command");
            if (own == null && machine == null) Handler(scheme);
        }
        AssociationsChanged();

        void Handler(string name)
        {
            using var key = User.CreateSubKey($@"Software\Classes\{name}");
            key.SetValue("", $"URL:{Name}");
            key.SetValue("URL Protocol", "");
            using (var icon = key.CreateSubKey("DefaultIcon")) icon.SetValue("", $"{program},0");
            using var command = key.CreateSubKey(@"shell\open\command");
            command.SetValue("", OpenCommand(program));
        }
    }

    public bool HandlesLinks(string program)
    {
        using var command = User.OpenSubKey($@"Software\Classes\{ProgId}\shell\open\command");
        return command?.GetValue("") is string text && text.Equals(OpenCommand(program), StringComparison.OrdinalIgnoreCase);
    }

    public bool IsInSearchPath(string folder)
    {
        using var key = User.OpenSubKey("Environment");
        return (key?.GetValue("Path") as string ?? "").Split(';').Any(f => Same(f, folder));
    }

    public void UnregisterProtocols(string program)
    {
        Record(program, "Protocols", false);
        foreach (var name in SessionUrl.LinkSchemes.Append(ProgId))
        {
            using (var command = User.OpenSubKey($@"Software\Classes\{name}\shell\open\command"))
                if (command?.GetValue("") is not string text || !text.Equals(OpenCommand(program), StringComparison.OrdinalIgnoreCase)) continue;
            User.DeleteSubKeyTree($@"Software\Classes\{name}", false);
        }
        using (var applications = User.OpenSubKey(@"Software\RegisteredApplications", true)) applications?.DeleteValue(Name, false);
        User.DeleteSubKeyTree(CapabilitiesKey, false);
        using (var ours = User.OpenSubKey(@"Software\SuperSFTP")) if (ours is not { SubKeyCount: 0, ValueCount: 0 }) return;
        User.DeleteSubKey(@"Software\SuperSFTP", false);
        AssociationsChanged();
    }

    /// <summary>The classes of SuperSFTP.Automation. The numbers are those of their Guid attributes.</summary>
    internal static readonly (string Name, string Id)[] AutomationClasses =
    [
        ("Session", "{0B1D2E9E-6C35-4B0C-9C2D-5F0D8E4A7A01}"), ("SessionOptions", "{0B1D2E9E-6C35-4B0C-9C2D-5F0D8E4A7A02}"), ("FilePermissions", "{0B1D2E9E-6C35-4B0C-9C2D-5F0D8E4A7A03}"),
        ("TransferOptions", "{0B1D2E9E-6C35-4B0C-9C2D-5F0D8E4A7A04}"), ("RemotePath", "{0B1D2E9E-6C35-4B0C-9C2D-5F0D8E4A7A05}"),
    ];
    // Programs with 32 bits look into a part of their own.
    private static readonly string[] ClassIds = [@"Software\Classes\CLSID", @"Software\Classes\Wow6432Node\CLSID"];

    /// <summary>Lets scripts of this user create SuperSFTP.Session and the other classes through COM.</summary>
    public void RegisterAutomation(string server)
    {
        foreach (var (name, id) in AutomationClasses)
        {
            using (var key = User.CreateSubKey($@"Software\Classes\{Name}.{name}")) { key.SetValue("", $"{Name} {name}"); using var clsid = key.CreateSubKey("CLSID"); clsid.SetValue("", id); }
            foreach (var ids in ClassIds)
            {
                using var key = User.CreateSubKey($@"{ids}\{id}");
                key.SetValue("", $"{Name} {name}");
                using (var progId = key.CreateSubKey("ProgID")) progId.SetValue("", $"{Name}.{name}");
                using var command = key.CreateSubKey("LocalServer32");
                command.SetValue("", $"\"{server}\"");
            }
        }
    }

    public bool OffersAutomation(string server)
    {
        using var command = User.OpenSubKey($@"{ClassIds[0]}\{AutomationClasses[0].Id}\LocalServer32");
        return command?.GetValue("") is string text && Same(text.Trim('"'), server);
    }

    /// <summary>Takes back what <see cref="RegisterAutomation"/> did, unless another copy of the program has registered itself since.</summary>
    public void UnregisterAutomation(string server)
    {
        foreach (var (name, id) in AutomationClasses)
        {
            using (var command = User.OpenSubKey($@"{ClassIds[0]}\{id}\LocalServer32"))
                if (command?.GetValue("") is not string text || !Same(text.Trim('"'), server)) continue;
            foreach (var ids in ClassIds) User.DeleteSubKeyTree($@"{ids}\{id}", false);
            User.DeleteSubKeyTree($@"Software\Classes\{Name}.{name}", false);
        }
    }

    public void AddToSearchPath(string folder) { Record(Path.Combine(folder, Program), "SearchPath", true); ChangeSearchPath(folders => folders.Any(f => Same(f, folder)) ? folders : [.. folders, folder]); }
    public void RemoveFromSearchPath(string folder) { Record(Path.Combine(folder, Program), "SearchPath", false); ChangeSearchPath(folders => [.. folders.Where(f => !Same(f, folder))]); }

    /// <summary>Something changed after the installation is removed with it too.</summary>
    private void Record(string program, string name, bool on)
    {
        using var key = User.OpenSubKey(UninstallKey, true);
        if (key?.GetValue("InstallLocation") is string folder && Same(folder, Path.GetDirectoryName(program)!)) key.SetValue(name, on ? 1 : 0);
    }

    private void ChangeSearchPath(Func<string[], string[]> change)
    {
        using var key = User.CreateSubKey("Environment");
        // Read as it is written: expanding %USERPROFILE% and the like would freeze today's values.
        var before = key.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
        var folders = before.Split(';', StringSplitOptions.RemoveEmptyEntries);
        var after = change(folders);
        if (after.SequenceEqual(folders)) return;
        key.SetValue("Path", string.Join(';', after), key.GetValueNames().Contains("Path", StringComparer.OrdinalIgnoreCase) ? key.GetValueKind("Path") : RegistryValueKind.ExpandString);
        if (User == Registry.CurrentUser) SendMessageTimeout(0xFFFF, 0x1A, 0, "Environment", 2, 2000, out _);
    }

    private void AssociationsChanged() { if (User == Registry.CurrentUser) SHChangeNotify(0x08000000, 0, 0, 0); }

    [DllImport("user32", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeout(nint window, uint message, nint wParam, string lParam, uint flags, uint timeout, out nint result);
    [DllImport("shell32")] private static extern void SHChangeNotify(int id, uint flags, nint a, nint b);
}
