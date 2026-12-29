using System.Buffers.Binary;
using System.Globalization;

namespace SuperSFTP.Core.Config;

/// <summary>Reads and writes the values of settings as scripts, session addresses and WinSCP's INI files have them.</summary>
internal static class RawValue
{
    /// <summary>Null when the text is neither on nor off.</summary>
    public static bool? ReadSwitch(string text) => text.Trim().ToUpperInvariant() switch
    {
        "ON" or "1" or "YES" or "TRUE" => true,
        "OFF" or "0" or "NO" or "FALSE" => false,
        _ => null,
    };

    /// <summary>The value for a property of the given type, or null when the text does not fit.</summary>
    public static object? Read(Type type, string text)
    {
        if (type == typeof(string)) return text;
        text = text.Trim();
        if (type == typeof(bool)) return ReadSwitch(text) ?? (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var any) ? any != 0 : null);
        if (type == typeof(double)) return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real) ? real : null;
        if (type == typeof(AutoSwitch) && ReadSwitch(text) is { } on && !char.IsAsciiDigit(text[0])) return on ? AutoSwitch.On : AutoSwitch.Off;
        if (type == typeof(AutoSwitch) && text.Equals("auto", StringComparison.OrdinalIgnoreCase)) return AutoSwitch.Auto;
        if (!int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)) return null;
        if (type == typeof(int)) return number;
        var value = Enum.ToObject(type, number);
        return Enum.IsDefined(type, value) ? value : null;
    }

    public static string Write(object value) => value switch
    {
        bool on => on ? "1" : "0",
        Enum e => Convert.ToInt32(e, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => (string)value,
    };

    /// <summary>A time as WinSCP stores it: the eight bytes of a floating-point number of days, in hexadecimal digits.</summary>
    public static double? ReadDays(string text)
    {
        if (text.Length != 16 || !text.All(char.IsAsciiHexDigit)) return null;
        var days = BinaryPrimitives.ReadDoubleLittleEndian(Convert.FromHexString(text));
        return double.IsFinite(days) ? days : null;
    }
}
