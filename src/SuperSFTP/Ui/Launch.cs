using System.Diagnostics;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Ui;

/// <summary>Starts other programs.</summary>
internal static class Launch
{
    public static void Open(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true, WorkingDirectory = File.Exists(target) ? Path.GetDirectoryName(target) : "" })?.Dispose();

    /// <summary>A program of Windows, by its full path: a bare name could start a file of that name from the current folder.</summary>
    public static string SystemFile(string program) => Path.Combine(Environment.SystemDirectory, program);

    /// <summary>Runs a command in a console window that stays open.</summary>
    public static void CommandPrompt(string command, string directory) => Process.Start(new ProcessStartInfo(SystemFile("cmd.exe")) { Arguments = $"/e:on /v:off /s /k \"{command}\"", WorkingDirectory = directory, UseShellExecute = true })?.Dispose();

    /// <summary>Opens the session in the configured terminal, PuTTY, or the OpenSSH client of Windows. Passwords are never put on a command line.</summary>
    public static void Terminal(SessionData s, string directory)
    {
        var configured = Environment.ExpandEnvironmentVariables(App.Config.Settings.TerminalPath);
        var putty = configured.Length > 0 ? configured : new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }.Select(f => Path.Combine(Environment.GetFolderPath(f), "PuTTY", "putty.exe")).FirstOrDefault(File.Exists);
        var isPutty = putty != null && Path.GetFileName(putty).Contains("putty", StringComparison.OrdinalIgnoreCase);
        ProcessStartInfo start;
        if (putty != null && isPutty)
        {
            start = new ProcessStartInfo(putty);
            foreach (var a in new[] { "-ssh", "-P", s.PortNumber.ToString(System.Globalization.CultureInfo.InvariantCulture) }) start.ArgumentList.Add(a);
            if (s.PublicKeyFile.Length > 0) { start.ArgumentList.Add("-i"); start.ArgumentList.Add(s.PublicKeyFile); }
            if (s.UserName.Length > 0) { start.ArgumentList.Add("-l"); start.ArgumentList.Add(s.UserName); }
            start.ArgumentList.Add(s.HostName);
        }
        else
        {
            var ssh = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
            if (putty == null && !File.Exists(ssh)) throw new FileNotFoundException("Neither PuTTY nor the Windows OpenSSH client is installed. Set a terminal program in Preferences, Applications.");
            start = new ProcessStartInfo(putty ?? ssh) { UseShellExecute = putty == null };
            if (putty != null) start.ArgumentList.Add("ssh");
            foreach (var a in new[] { "-t", "-p", s.PortNumber.ToString(System.Globalization.CultureInfo.InvariantCulture) }) start.ArgumentList.Add(a);
            if (s.PublicKeyFile.Length > 0 && !s.PublicKeyFile.EndsWith(".ppk", StringComparison.OrdinalIgnoreCase)) { start.ArgumentList.Add("-i"); start.ArgumentList.Add(s.PublicKeyFile); }
            if (s.UserName.Length > 0) { start.ArgumentList.Add("-l"); start.ArgumentList.Add(s.UserName); }
            start.ArgumentList.Add("--");
            start.ArgumentList.Add(s.HostName);
            start.ArgumentList.Add($"cd {RemotePath.ShellQuote(directory)}; exec $SHELL -l");
        }
        Process.Start(start)?.Dispose();
    }
}
