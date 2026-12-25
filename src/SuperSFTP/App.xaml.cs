using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Scripting;
using SuperSFTP.Main;
using SuperSFTP.Ui;

namespace SuperSFTP;

public partial class App : Application
{
    public static ConfigStore Config { get; private set; } = new();
    private MainWindow? _main;
    internal static MainWindow? Main => ((App)Current)._main;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            Report(e.Exception);
            // A failed click must not take open sessions and unsaved files with it.
            if (_main == null) return;
            e.Handled = true;
            _ = Messages.ErrorAsync(_main, L.F($"An unexpected error occurred: {e.Exception.Message}"), e.Exception.ToString());
        };
        TaskScheduler.UnobservedTaskException += (_, e) => { Report(e.Exception); e.SetObserved(); };
    }

    private static void Report(Exception e)
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SuperSFTP");
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "errors.log"), $"{DateTime.Now:O}\n{e}\n\n");
        }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static readonly string[] ConsoleSwitches = ["script", "command", "console", "keygen", "info", "batchsettings", "fingerprintscan", "copyid", "version", "help", "h", "stdin", "stdout"];

    protected override async void OnLaunched(LaunchActivatedEventArgs launch)
    {
        var raw = Environment.GetCommandLineArgs().Skip(1).ToArray();
        var args = ProgramArguments.Parse(raw);
        var console = Path.Combine(AppContext.BaseDirectory, "SuperSFTP.Console.exe");
        if (ConsoleSwitches.Any(args.Has) && File.Exists(console))
        {
            var start = new ProcessStartInfo(console) { Environment = { ["SUPERSFTP_WAIT"] = "1" } };
            foreach (var a in raw) start.ArgumentList.Add(a);
            using var process = Process.Start(start)!;
            await process.WaitForExitAsync();
            Environment.Exit(process.ExitCode);
            return;
        }

        var setup = args.Has("setup") || args.Has("uninstall");
        if (args.Has("silent") || new[] { "registerfordefaultprotocols", "unregisterforprotocols", "addsearchpath", "removesearchpath" }.Any(args.Has))
        {
            try { RunSilently(args); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or System.Security.SecurityException or System.ComponentModel.Win32Exception or ArgumentException) { Report(e); Environment.Exit(1); }
            Environment.Exit(0);
            return;
        }

        // A session given on the command line opens as a tab of the running window, unless a new one is asked for.
        var instance = AppInstance.FindOrRegisterForKey("main");
        if (!setup && !instance.IsCurrent && (args.Positional.Count > 0 || args.Has("upload")) && !args.Has("newinstance") && !args.Has("ini"))
        {
            await instance.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
            Environment.Exit(0);
            return;
        }

        if (args.List("refresh") != null)
        {
            // Every window looks for itself whether it is meant.
            foreach (var other in AppInstance.GetInstances().Where(i => !i.IsCurrent)) await other.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
            Environment.Exit(0);
            return;
        }

        string? problem = null;
        try { Config = ProgramArguments.OpenConfig(args); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or ScriptException) { problem = e.Message; Config = new ConfigStore().Load(); }

        L.Use(Config.Settings.Language, Config.Directory);
        // The few texts that WinUI brings itself.
        if (Config.Settings.Language.Length > 0)
        {
            try { Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = Config.Settings.Language; }
            catch (Exception e) when (e is ArgumentException or System.Runtime.InteropServices.COMException) { }
        }
        if (setup)
        {
            DialogWindow window = args.Has("uninstall") ? new Dialogs.UninstallWindow() : new Dialogs.SetupWindow();
            Environment.Exit(await window.ShowAsync() ? 0 : 1);
            return;
        }
        _main = new MainWindow();
        AppInstance.GetCurrent().Activated += (_, e) =>
        {
            if (e.Data is not Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs { Arguments: { } line }) return;
            // The text starts with the program itself.
            var words = ScriptText.Split(line).Skip(1).ToList();
            var parsed = ProgramArguments.Parse(words);
            if (parsed.List("refresh") is { } refresh) { _main.DispatcherQueue.TryEnqueue(() => _ = _main.RefreshAsync(parsed, refresh)); return; }
            _main.DispatcherQueue.TryEnqueue(async () => { _main.Restore(); await _main.StartAsync(parsed, again: true); });
        };
        _main.Activate();
        if (problem != null) await Messages.ErrorAsync(_main, problem);
        while (Config.NeedsMasterPassword)
        {
            var answer = await Messages.PromptAsync(_main, "Master password", "Enter the master password to unlock stored passwords.", [new("Master password:", false)]);
            if (answer == null) break;
            if (!Config.UnlockMasterPassword(answer[0])) await Messages.ErrorAsync(_main, "The master password is not correct.");
        }
        await _main.StartAsync(args, again: false);
    }

    private static void RunSilently(Arguments args)
    {
        var (installation, program) = (new Installation(), Environment.ProcessPath!);
        if (args.Has("setup")) Dialogs.SetupWindow.InstallSilently(args);
        if (args.Has("uninstall")) installation.Uninstall();
        if (args.Has("registerfordefaultprotocols")) installation.RegisterProtocols(program);
        if (args.Has("unregisterforprotocols")) installation.UnregisterProtocols(program);
        if (args.Has("addsearchpath")) installation.AddToSearchPath(Path.GetDirectoryName(program)!);
        if (args.Has("removesearchpath")) installation.RemoveFromSearchPath(Path.GetDirectoryName(program)!);
    }

    private static bool _registered;
    public static void Notify(string title, string text)
    {
        var manager = Microsoft.Windows.AppNotifications.AppNotificationManager.Default;
        if (!_registered) { manager.Register(); _registered = true; AppDomain.CurrentDomain.ProcessExit += (_, _) => manager.Unregister(); }
        manager.Show(new Microsoft.Windows.AppNotifications.Builder.AppNotificationBuilder().AddText(L.T(title)).AddText(L.T(text)).BuildNotification());
    }
}
