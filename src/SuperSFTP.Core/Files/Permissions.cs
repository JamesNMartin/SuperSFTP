using SuperSFTP.Core.Config;
namespace SuperSFTP.Core.Files;

/// <summary>Unix permission bits (the low 12 bits of st_mode).</summary>
public readonly record struct Permissions(int Mode)
{
    private const string Letters = "rwxrwxrwx";

    public string Octal => Convert.ToString(Mode & 0xFFF, 8).PadLeft((Mode & 0xE00) != 0 ? 4 : 3, '0');

    public override string ToString()
    {
        var c = new char[9];
        for (var i = 0; i < 9; i++) c[i] = (Mode & (1 << (8 - i))) != 0 ? Letters[i] : '-';
        if ((Mode & 0x800) != 0) c[2] = c[2] == 'x' ? 's' : 'S';
        if ((Mode & 0x400) != 0) c[5] = c[5] == 'x' ? 's' : 'S';
        if ((Mode & 0x200) != 0) c[8] = c[8] == 'x' ? 't' : 'T';
        return new string(c);
    }

    public static bool TryParse(string text, out Permissions result)
    {
        result = default;
        text = text.Trim();
        if (text.Length is 3 or 4 && text.All(ch => ch is >= '0' and <= '7'))
        {
            result = new Permissions(Convert.ToInt32(text, 8));
            return true;
        }
        if (text.Length == 10) text = text[1..];
        if (text.Length != 9) return false;
        var mode = 0;
        for (var i = 0; i < 9; i++)
        {
            var ch = text[i];
            var bit = 1 << (8 - i);
            if (ch == '-') continue;
            if (ch == Letters[i]) mode |= bit;
            else if (i is 2 or 5 && ch is 's' or 'S') mode |= (i == 2 ? 0x800 : 0x400) | (ch == 's' ? bit : 0);
            else if (i == 8 && ch is 't' or 'T') mode |= 0x200 | (ch == 't' ? bit : 0);
            else return false;
        }
        result = new Permissions(mode);
        return true;
    }

    public static Permissions Parse(string text) =>
        TryParse(text, out var p) ? p : throw new FormatException(L.F($"'{text}' is not a valid permission mode."));

    /// <summary>Adds the execute bit wherever read is granted, as WinSCP does for directories.</summary>
    public Permissions WithExecuteForReadable() => new(Mode | ((Mode & 0x124) >> 2));
}
