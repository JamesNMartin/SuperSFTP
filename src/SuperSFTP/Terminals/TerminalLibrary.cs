using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.FileSystems;

namespace SuperSFTP.Terminals;

/// <summary>The terminal itself, which is written in Rust: src/SuperSFTP.Terminal.</summary>
internal static unsafe partial class TerminalLibrary
{
    private const string Name = "supersftp_terminal";

    [StructLayout(LayoutKind.Sequential)]
    public struct State
    {
        public uint Columns, Rows;
        /// <summary>Lines above the screen, and which of them is the first one shown.</summary>
        public uint History, First;
        public float CursorX, CursorY, CellWidth, CellHeight;
        public uint Flags;
        public readonly bool HasSelection => (Flags & 1) != 0;
        /// <summary>The program can tell pasted from typed text.</summary>
        public readonly bool MarksPaste => (Flags & 2) != 0;
        public readonly bool HasNewTitle => (Flags & 8) != 0;
    }

    public enum Select : uint { Start, Word, Line, Extend, All, None }
    public enum Pointer : uint { Down, Up, Move }

    [LibraryImport(Name)] public static partial TerminalHandle term_new(nint panel, uint history);
    [LibraryImport(Name)] public static partial void term_free(nint terminal);
    [LibraryImport(Name)] public static partial void term_detach(TerminalHandle terminal);
    [LibraryImport(Name)] public static partial void term_font(TerminalHandle terminal, byte[] family, nuint length, float size);
    [LibraryImport(Name)] public static partial void term_theme(TerminalHandle terminal, uint dark, uint accent);
    [LibraryImport(Name)] public static partial void term_ground(TerminalHandle terminal, uint color);
    [LibraryImport(Name)] public static partial uint term_resize(TerminalHandle terminal, uint width, uint height, float scale);
    [LibraryImport(Name)] public static partial void term_feed(TerminalHandle terminal, byte[] data, nuint length);
    [LibraryImport(Name)] public static partial nuint term_output(TerminalHandle terminal, byte* to, nuint room);
    [LibraryImport(Name)] public static partial int term_render(TerminalHandle terminal, uint focused, out State state);
    [LibraryImport(Name)] public static partial nuint term_title(TerminalHandle terminal, byte* to, nuint room);
    [LibraryImport(Name)] public static partial uint term_key(TerminalHandle terminal, uint key, uint modifiers);
    [LibraryImport(Name)] public static partial void term_text(TerminalHandle terminal, byte[] text, nuint length);
    [LibraryImport(Name)] public static partial void term_paste(TerminalHandle terminal, byte[] text, nuint length);
    [LibraryImport(Name)] public static partial void term_focus(TerminalHandle terminal, uint focused);
    [LibraryImport(Name)] public static partial uint term_mouse(TerminalHandle terminal, Pointer kind, uint button, float x, float y, uint modifiers);
    [LibraryImport(Name)] public static partial void term_wheel(TerminalHandle terminal, int lines, float x, float y, uint modifiers);
    [LibraryImport(Name)] public static partial void term_select(TerminalHandle terminal, Select how, float x, float y);
    [LibraryImport(Name)] public static partial nuint term_selection(TerminalHandle terminal, byte* to, nuint room);
    [LibraryImport(Name)] public static partial nuint term_link(TerminalHandle terminal, float x, float y, byte* to, nuint room);
    [LibraryImport(Name)] public static partial void term_scroll_to(TerminalHandle terminal, uint line);
    [LibraryImport(Name)] public static partial void term_clear(TerminalHandle terminal);
    [LibraryImport(Name)] public static partial void term_restart(TerminalHandle terminal);
    [LibraryImport(Name)] private static partial nuint term_fonts(byte* to, nuint room);

    [LibraryImport(Name)] public static partial LocalShellHandle pty_open(byte[] command, nuint commandLength, byte[] folder, nuint folderLength, ushort columns, ushort rows, out int error);
    [LibraryImport(Name)] public static partial nuint pty_read(LocalShellHandle shell, byte[] to, nuint room);
    [LibraryImport(Name)] public static partial uint pty_write(LocalShellHandle shell, byte[] data, nuint length);
    [LibraryImport(Name)] public static partial void pty_resize(LocalShellHandle shell, ushort columns, ushort rows);
    [LibraryImport(Name)] public static partial void pty_close(LocalShellHandle shell);
    [LibraryImport(Name)] public static partial void pty_free(nint shell);

    /// <summary>Installed fonts that suit a terminal.</summary>
    public static string[] Fonts() => Read(term_fonts).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Everything that has to go to the shell.</summary>
    public static byte[] Output(TerminalHandle terminal)
    {
        var all = new List<byte>();
        var part = stackalloc byte[4096];
        while (term_output(terminal, part, 4096) is > 0 and var n) all.AddRange(new ReadOnlySpan<byte>(part, (int)n));
        return [.. all];
    }

    public delegate nuint Reader(byte* to, nuint room);
    /// <summary>Reads a text of unknown length.</summary>
    public static string Read(Reader read)
    {
        var data = new byte[1024];
        while (true)
        {
            nuint length;
            fixed (byte* to = data) length = read(to, (nuint)data.Length);
            if (length <= (nuint)data.Length) return Encoding.UTF8.GetString(data, 0, (int)length);
            data = new byte[length];
        }
    }
}

internal sealed class TerminalHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public TerminalHandle() : base(true) { }
    protected override bool ReleaseHandle() { TerminalLibrary.term_free(handle); return true; }
}

internal sealed class LocalShellHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public LocalShellHandle() : base(true) { }
    protected override bool ReleaseHandle() { TerminalLibrary.pty_free(handle); return true; }
}

/// <summary>A shell of this computer.</summary>
internal sealed class LocalShell : IShell
{
    private readonly LocalShellHandle _shell;
    public bool IsConnected => true;

    public LocalShell(string command, string folder, int columns, int rows)
    {
        var (c, f) = (Encoding.UTF8.GetBytes(command), Encoding.UTF8.GetBytes(folder));
        _shell = TerminalLibrary.pty_open(c, (nuint)c.Length, f, (nuint)f.Length, (ushort)columns, (ushort)rows, out var error);
        if (_shell.IsInvalid) throw new IOException(L.F($"'{command}' cannot be started. {Marshal.GetExceptionForHR(error)?.Message}"));
    }

    /// <summary>The shell from the settings, or else PowerShell 7 where it is installed, and Windows PowerShell otherwise.</summary>
    public static string DefaultCommand()
    {
        var own = Environment.ExpandEnvironmentVariables(App.Config.Settings.LocalShell).Trim();
        if (own.Length > 0) return own.StartsWith('"') || !File.Exists(own) ? own : $"\"{own}\"";
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(Path.IsPathFullyQualified)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7"));
        var found = folders.Select(f => Path.Combine(f, "pwsh.exe")).FirstOrDefault(File.Exists) ?? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        return $"\"{found}\" -NoLogo";
    }

    public int Read(byte[] buffer)
    {
        try { return (int)TerminalLibrary.pty_read(_shell, buffer, (nuint)buffer.Length); }
        catch (ObjectDisposedException) { return 0; }
    }
    public void Write(byte[] data)
    {
        try { TerminalLibrary.pty_write(_shell, data, (nuint)data.Length); }
        catch (ObjectDisposedException) { }
    }
    public void Resize(int columns, int rows)
    {
        try { TerminalLibrary.pty_resize(_shell, (ushort)columns, (ushort)rows); }
        catch (ObjectDisposedException) { }
    }
    public void Dispose()
    {
        if (_shell.IsClosed) return;
        TerminalLibrary.pty_close(_shell); // lets a Read that waits return
        _shell.Dispose();
    }
}
