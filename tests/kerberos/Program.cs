using Renci.SshNet;
using SuperSFTP.Core.FileSystems;

// Arguments: host, user, whether credentials are delegated.
var (host, user, delegated) = (args[0], args[1], bool.Parse(args[2]));
var info = new ConnectionInfo(host, user, new NoneAuthenticationMethod(user), new GssApiMethod(user, host, delegated, Console.WriteLine));
using var client = new SshClient(info);
client.HostKeyReceived += (_, e) => e.CanTrust = true;
try { client.Connect(); }
catch (Renci.SshNet.Common.SshAuthenticationException e) { Console.WriteLine($"refused: {e.Message}"); return 2; }
using var command = client.RunCommand("whoami; klist 2>/dev/null | grep -c krbtgt");
Console.WriteLine($"in as {command.Result.ReplaceLineEndings(" ")}");
return 0;
