namespace SuperSFTP.Core.Config;

/// <summary>Finds the public half of a key file. PuTTY and .pub files hold it in clear, so no passphrase is needed.</summary>
public static class PublicKeyReader
{
    public static string ReadAuthorizedKeyLine(string file)
    {
        var lines = File.ReadAllLines(file);
        if (lines.Length > 0 && lines[0].StartsWith("PuTTY-User-Key-File-", StringComparison.Ordinal))
        {
            string Value(string name) => lines.FirstOrDefault(l => l.StartsWith(name + ": ", StringComparison.Ordinal))?[(name.Length + 2)..] ?? "";
            var start = Array.FindIndex(lines, l => l.StartsWith("Public-Lines: ", StringComparison.Ordinal));
            if (start < 0 || !int.TryParse(lines[start][14..], out var count)) throw new FormatException(L.F($"'{file}' is damaged."));
            return Check($"{lines[0][(lines[0].IndexOf(' ') + 1)..]} {string.Concat(lines.Skip(start + 1).Take(count))} {Value("Comment")}".TrimEnd(), file);
        }
        if (lines.Length > 0 && lines[0].StartsWith("---- BEGIN SSH2 PUBLIC KEY", StringComparison.Ordinal))
        {
            var body = string.Concat(lines.Skip(1).TakeWhile(l => !l.StartsWith("----", StringComparison.Ordinal)).Where(l => !l.Contains(':')));
            var blob = Convert.FromBase64String(body);
            var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(blob);
            return Check($"{System.Text.Encoding.ASCII.GetString(blob, 4, length)} {body}", file);
        }
        if (lines.Any(l => l.Contains("PRIVATE KEY")))
            return File.Exists(file + ".pub") ? ReadAuthorizedKeyLine(file + ".pub") : throw new FormatException(L.F($"'{file}' is a private key without a public key file next to it. Select the .pub file."));
        return Check(lines.FirstOrDefault(l => l.Trim().Length > 0 && !l.StartsWith('#')) ?? "", file);
    }

    private static string Check(string line, string file)
    {
        var parts = line.Trim().Split(' ', 3);
        if (parts.Length < 2 || !(parts[0].StartsWith("ssh-", StringComparison.Ordinal) || parts[0].StartsWith("ecdsa-", StringComparison.Ordinal) || parts[0].StartsWith("sk-", StringComparison.Ordinal)) || !Convert.TryFromBase64String(parts[1], new byte[parts[1].Length], out _))
            throw new FormatException(L.F($"'{file}' does not contain a public key."));
        return SshKeyFile.WithoutCertificate(line.Trim());
    }
}
