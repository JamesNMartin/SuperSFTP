using System.Text;
using SuperSFTP.ConsoleApp;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Scripting;

Console.OutputEncoding = Encoding.UTF8;
using var interrupt = new Interrupt();
// Started by the window program, in a console of its own that would close before anyone can read it.
if (Environment.GetEnvironmentVariable("SUPERSFTP_WAIT") != null && args.Any(a => a.TrimStart('/', '-').Split('=')[0].ToLowerInvariant() is "help" or "h" or "?" or "version" or "info" or "keygen" or "batchsettings" or "fingerprintscan" or "copyid"))
    AppDomain.CurrentDomain.ProcessExit += (_, _) => { if (Console.IsInputRedirected || Console.IsOutputRedirected) return; Console.Write("\nPress any key to close this window."); Console.ReadKey(true); };
try
{
    var a = ProgramArguments.Parse(args);
    if (a.Has("help") || a.Has("h")) { Console.WriteLine(ProgramArguments.Usage); return 0; }
    if (a.Has("version")) { Console.WriteLine($"SuperSFTP {typeof(ScriptEngine).Assembly.GetName().Version?.ToString(3)}"); return 0; }
    if (a.Has("info"))
    {
        Console.WriteLine($"Configuration: {ConfigStore.DefaultDirectory}\n.NET: {Environment.Version}\nWindows: {Environment.OSVersion.Version}\nSSH.NET: {typeof(Renci.SshNet.SftpClient).Assembly.GetName().Version}\nFluentFTP: {typeof(FluentFTP.AsyncFtpClient).Assembly.GetName().Version}");
        var ssh = new Renci.SshNet.ConnectionInfo("localhost", "user", new Renci.SshNet.NoneAuthenticationMethod("user"));
        foreach (var (name, list) in new (string, IEnumerable<string>)[] { ("SSH encryption", ssh.Encryptions.Keys), ("SSH key exchange", ssh.KeyExchangeAlgorithms.Keys), ("SSH host keys", ssh.HostKeyAlgorithms.Keys), ("SSH integrity", ssh.HmacAlgorithms.Keys) })
            Console.WriteLine($"{name}:\n  {string.Join("\n  ", list)}");
        return 0;
    }

    var toStdout = a.Has("stdout");
    var silent = a.Has("nointeractiveinput");
    // With /stdout the file content owns the standard output, so messages move aside.
    var host = new ConsoleHost(toStdout ? Console.Error : Console.Out, interactive: !silent && !Console.IsInputRedirected);
    if (a.Has("keygen"))
    {
        Console.WriteLine(await KeyTool.RunAsync(a, silent || Console.IsInputRedirected ? null : async text => (await host.PromptAsync("Private key", "", [new(text, false)], interrupt.Token))?[0]));
        return 0;
    }
    var config = ProgramArguments.OpenConfig(a);
    if (config.NeedsMasterPassword)
    {
        var master = await host.PromptAsync("Master password", "Saved passwords are protected by a master password.", [new("Master password: ", false)], default);
        if (master == null || !config.UnlockMasterPassword(master[0])) { Console.Error.WriteLine("The master password is needed to use this configuration."); return 1; }
    }
    if (a.Value("loglevel") is { } level && int.TryParse(level.TrimEnd('*', '-'), out var l)) (config.Settings.LogLevel, config.Settings.LogSensitive) = (l, level.EndsWith('*') || (config.Settings.LogSensitive && !level.EndsWith("*-", StringComparison.Ordinal)));

    await using var script = new ScriptEngine(config, host);
    if (a.Value("log") is { } log)
    {
        // As in WinSCP, the ending says which kind of log is meant.
        if (log.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) script.Xml = new XmlLog(log) { Groups = a.Has("xmlgroups") };
        else script.LogPath = log;
    }
    if (a.Value("xmllog") is { } xml) script.Xml = new XmlLog(xml) { Groups = a.Has("xmlgroups") };

    if (a.List("batchsettings") is { } batch) { foreach (var text in SiteTools.BatchSettings(config, batch)) Console.WriteLine(text); return 0; }
    if (a.Has("fingerprintscan")) { Console.WriteLine(await SiteTools.FingerprintScanAsync(ScriptEngine.ParseSession(a.Positional.FirstOrDefault(), a, config), interrupt.Token)); return 0; }
    if (a.Has("copyid"))
    {
        var line = PublicKeyReader.ReadAuthorizedKeyLine(a.Value("identity") ?? throw new ScriptException("Specify the key file with /identity."));
        var data = ScriptEngine.ParseSession(a.Positional.FirstOrDefault() ?? throw new ScriptException("No session was specified."), a, config);
        await using var session = new SuperSFTP.Core.Session(data, config, host);
        await session.ConnectAsync(interrupt.Token);
        Console.WriteLine(await SiteTools.InstallPublicKeyAsync(session.FileSystem, line, interrupt.Token) ? "The public key was installed." : "The key was already installed.");
        return 0;
    }

    var file = a.Value("script");
    var commands = a.List("command");
    var parameters = a.List("parameter") ?? [];
    var unattended = file != null || commands != null;
    if (unattended) script.Unattended();

    if (a.Positional.Count > 0 || a.List("rawsettings") != null)
    {
        await script.OpenAsync(ScriptEngine.ParseSession(a.Positional.FirstOrDefault(), a, config), interrupt.Token);
    }

    if (unattended)
    {
        var lines = (file == null ? [] : File.ReadLines(file)).Concat(commands ?? []);
        await script.RunAsync(lines, parameters, interrupt.Token);
        return script.AnyError || interrupt.WasInterrupted ? 1 : 0;
    }

    if (!Console.IsInputRedirected) Console.WriteLine("SuperSFTP console. Type 'help' for commands.");
    while (!script.Exited)
    {
        if (!Console.IsInputRedirected) Console.Write(script.PromptText);
        var line = Console.ReadLine();
        if (line == null) { if (Console.IsInputRedirected) break; Console.WriteLine(); interrupt.Reset(); continue; }
        interrupt.Reset();
        if (!await script.RunLineAsync(line, parameters, interrupt.Token) && script.Batch == BatchMode.Abort) break;
    }
    return Console.IsInputRedirected && script.AnyError ? 1 : 0;
}
catch (Exception e) when (e is ScriptException or IOException or FormatException or UnauthorizedAccessException or OperationCanceledException)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
