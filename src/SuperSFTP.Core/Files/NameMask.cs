using System.Text;

namespace SuperSFTP.Core.Files;

/// <summary>
/// Makes the new name of a file: in <c>*.bak</c>, "*" keeps the rest of the name or extension and "?" one character. Any other
/// character takes the place of one. After a backslash, a character stands for itself.
/// </summary>
/// <remarks>Written after the public description at https://winscp.net/eng/docs/operation_mask.</remarks>
public static class NameMask
{
    /// <summary>Whether the mask can change a name.</summary>
    public static bool IsEffective(string mask) => mask is not ("" or "*" or "*.*");

    /// <summary>Makes a mask that gives exactly this name.</summary>
    public static string Literal(string name)
    {
        var result = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            // A dot at the end would mean "without an extension".
            if (name[i] is '*' or '?' or '\\' || (name[i] == '.' && i == name.Length - 1)) result.Append('\\');
            result.Append(name[i]);
        }
        return result.ToString();
    }

    public static string Apply(string fileName, string mask)
    {
        if (!IsEffective(mask)) return fileName;
        var maskDot = LastDot(mask);
        string result;
        if (maskDot < 0) result = Fill(fileName, mask);
        else
        {
            // The dot of ".htaccess" does not begin an extension.
            var dot = fileName.LastIndexOf('.');
            var (name, extension) = dot > 0 ? (fileName[..dot], fileName[(dot + 1)..]) : (fileName, "");
            extension = Fill(extension, mask[(maskDot + 1)..]);
            result = Fill(name, mask[..maskDot]) + (extension.Length > 0 ? "." + extension : "");
        }
        // A file cannot be without a name.
        return result.Length > 0 ? result : fileName;
    }

    private static int LastDot(string mask)
    {
        var result = -1;
        for (var i = 0; i < mask.Length; i++)
        {
            if (mask[i] == '\\') i++;
            else if (mask[i] == '.') result = i;
        }
        return result;
    }

    private static string Fill(string source, string mask)
    {
        var result = new StringBuilder();
        var position = 0;
        for (var i = 0; i < mask.Length; i++)
        {
            switch (mask[i])
            {
                case '*':
                    result.Append(source.AsSpan(Math.Min(position, source.Length)));
                    position = source.Length;
                    break;
                case '?':
                    if (position < source.Length) result.Append(source[position]);
                    position++;
                    break;
                default:
                    if (mask[i] == '\\' && ++i == mask.Length) break;
                    result.Append(mask[i]);
                    position++;
                    break;
            }
        }
        return result.ToString();
    }
}
