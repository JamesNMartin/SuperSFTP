using System.Security.Cryptography;
using System.Text;

namespace SuperSFTP.Core.Config;

/// <summary>Reads and writes WinSCP's obfuscated passwords. This is obfuscation, not encryption: it is only used for import and export.</summary>
public static class WinScpPassword
{
    private const byte Magic = 0xA3, Flag = 0xFF;

    public static string Decode(string hex, string key)
    {
        var bytes = hex.Trim();
        var position = 0;
        byte Next()
        {
            if (position + 1 >= bytes.Length) return 0;
            var b = Convert.ToByte(bytes.Substring(position, 2), 16);
            position += 2;
            return (byte)(~b ^ Magic);
        }
        try
        {
            var flag = Next();
            int length;
            if (flag != Flag) length = flag;
            else
            {
                switch (Next())
                {
                    case 0: length = Next(); break;
                    case 2: length = Next() << 8; length += Next(); break;
                    default: return ""; // protected by a WinSCP master password
                }
            }
            var shift = Next();
            position += shift * 2;
            var data = new byte[length];
            for (var i = 0; i < length; i++) data[i] = Next();
            var text = Encoding.UTF8.GetString(data);
            if (flag != Flag) return text;
            return text.StartsWith(key, StringComparison.Ordinal) ? text[key.Length..] : "";
        }
        catch (FormatException) { return ""; }
    }

    public static string Encode(string password, string key)
    {
        var data = Encoding.UTF8.GetBytes(key + password);
        var output = new List<byte> { Flag };
        if (data.Length > 255) output.AddRange([2, (byte)(data.Length >> 8), (byte)data.Length]);
        else output.AddRange([0, (byte)data.Length]);
        output.Add(0);
        output.AddRange(data);
        if (output.Count < 50) output.AddRange(RandomNumberGenerator.GetBytes(50 - output.Count));
        return Convert.ToHexString([.. output.Select(b => (byte)~(b ^ Magic))]);
    }
}
