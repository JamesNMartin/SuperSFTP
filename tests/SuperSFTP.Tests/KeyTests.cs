using Renci.SshNet;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Scripting;
using Xunit;

namespace SuperSFTP.Tests;

public sealed class KeyTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ssftp-keys").FullName;
    public void Dispose() => Directory.Delete(_folder, true);
    private string At(string name) => Path.Combine(_folder, name);

    public static TheoryData<KeyKind, string> Kinds { get; } = [.. Enum.GetValues<KeyKind>().SelectMany(k => new[] { (k, ""), (k, "täst phrase") })];

    [Theory]
    [MemberData(nameof(Kinds))]
    public void WhatIsWrittenCanBeRead(KeyKind kind, string passphrase)
    {
        var key = SshKeyFile.Generate(kind, "me@here");
        key.Save(At("k.ppk"), passphrase);
        var read = SshKeyFile.Load(At("k.ppk"), passphrase.Length > 0 ? passphrase : null);
        Assert.Equal((key.PublicLine, "me@here"), (read.PublicLine, read.Comment));
        Assert.Equal(key.PublicLine, PublicKeyReader.ReadAuthorizedKeyLine(At("k.ppk")));
        using var used = passphrase.Length > 0 ? new PrivateKeyFile(At("k.ppk"), passphrase) : new PrivateKeyFile(At("k.ppk"));
        var data = "signed"u8.ToArray();
        foreach (var algorithm in used.HostKeyAlgorithms) Assert.True(algorithm.VerifySignature(data, algorithm.Sign(data)));
        if (passphrase.Length > 0)
        {
            Assert.Throws<PassphraseException>(() => SshKeyFile.Load(At("k.ppk"), null));
            Assert.Throws<PassphraseException>(() => SshKeyFile.Load(At("k.ppk"), "wrong"));
        }
    }

    private Task<string> Run(params string[] args) => KeyTool.RunAsync(ProgramArguments.Parse(args), null);

    [Theory]
    [InlineData("ed25519")]
    [InlineData("rsa")]
    [InlineData("ecdsa")]
    public async Task ConvertsOpenSshKeys(string type)
    {
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ssh-keygen", $"-q -t {type} -C \"old comment\" -N \"first\" -f \"{At("id")}\"") { UseShellExecute = false })!) await p.WaitForExitAsync(TestContext.Current.CancellationToken);
        var expected = File.ReadAllText(At("id.pub")).Trim();
        await Assert.ThrowsAsync<ScriptException>(() => Run("/keygen", At("id"), $"/output={At("id.ppk")}"));
        await Run("/keygen", At("id"), $"/output={At("id.ppk")}", "/passphrase=first");
        Assert.Equal(expected, SshKeyFile.Load(At("id.ppk"), "first").PublicLine);
        await Run("/keygen", At("id.ppk"), "/passphrase=first", "/changepassphrase=second", "/comment=new comment");
        Assert.Equal(expected.Replace("old comment", "new comment"), SshKeyFile.Load(At("id.ppk"), "second").PublicLine);
        // An existing key is never replaced by another one.
        await Assert.ThrowsAsync<ScriptException>(() => Run("/keygen", "/generate", $"/output={At("id.ppk")}"));
        Assert.Contains("PuTTY key file", await Run("/keygen", At("id.ppk"), "/passphrase=second"));
    }

    [Fact]
    public async Task RefusesOtherFiles()
    {
        File.WriteAllText(At("notes.txt"), "not a key");
        await Assert.ThrowsAsync<FormatException>(() => Run("/keygen", At("notes.txt"), $"/output={At("n.ppk")}"));
        await Assert.ThrowsAsync<ScriptException>(() => Run("/keygen", At("missing"), $"/output={At("n.ppk")}"));
        await Assert.ThrowsAsync<ScriptException>(() => Run("/keygen", "/generate=dsa", $"/output={At("n.ppk")}"));
    }
}
