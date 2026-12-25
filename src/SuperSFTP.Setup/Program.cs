using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;

// Unpacks the program into a temporary folder, lets it install itself from there, and cleans up.
var folder = Directory.CreateTempSubdirectory("SuperSFTP-Setup-").FullName;
try
{
    using (var payload = typeof(Program).Assembly.GetManifestResourceStream("program.zip") ?? throw new InvalidDataException("This setup program was built without its content. Use package.ps1."))
    using (var archive = new ZipArchive(payload)) archive.ExtractToDirectory(folder);
    var start = new ProcessStartInfo(Path.Combine(folder, "SuperSFTP.exe")) { WorkingDirectory = Environment.CurrentDirectory };
    start.ArgumentList.Add("/setup");
    foreach (var a in args) start.ArgumentList.Add(a);
    using var setup = Process.Start(start)!;
    setup.WaitForExit();
    return setup.ExitCode;
}
catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
{
    // Nothing of WinUI is available before the program is unpacked.
    if (!args.Contains("/silent", StringComparer.OrdinalIgnoreCase)) _ = MessageBox(0, e.Message, "SuperSFTP Setup", 0x10);
    return 1;
}
finally
{
    // Files stay in use for a moment after the program ends.
    for (var i = 0; i < 10 && Directory.Exists(folder); i++)
        try { Directory.Delete(folder, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(300); }
}

internal partial class Program
{
    [LibraryImport("user32", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint owner, string text, string title, uint type);
}
