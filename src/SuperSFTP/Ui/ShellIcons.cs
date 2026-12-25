using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Ui;

/// <summary>Icons and type names from the shell. Remote and most local files are looked up by extension only, without touching the disk.</summary>
internal static class ShellIcons
{
    private static readonly Dictionary<string, ImageSource?> Icons = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase);
    // These carry their own icon, so the extension is not enough.
    private static readonly HashSet<string> OwnIcon = new(StringComparer.OrdinalIgnoreCase) { "exe", "ico", "lnk", "scr", "cur", "url" };
    private const uint DirectoryAttribute = 0x10, NormalAttribute = 0x80;

    private static string Key(FileItem item) => item.IsDirectory ? "\\" : "." + item.Extension;

    public static ImageSource? Get(FileItem item, bool local, bool large)
    {
        var own = local && !item.IsParent && (OwnIcon.Contains(item.Extension) || (item.IsDirectory && (item.LocalAttributes & (FileAttributes.System | FileAttributes.ReadOnly)) != 0));
        return Load(own ? item.FullPath : Key(item), item.IsDirectory, own, large);
    }

    public static ImageSource? GetPath(string path) => Load(path, true, true, false);

    private static ImageSource? Load(string path, bool directory, bool own, bool large)
    {
        var key = (large ? "L" : "S") + path;
        if (Icons.TryGetValue(key, out var icon)) return icon;
        if (Icons.Count > 4000) Icons.Clear();
        var info = new Native.ShFileInfo();
        var flags = Native.ShgfiIcon | (large ? Native.ShgfiLarge : Native.ShgfiSmall) | (own ? 0 : Native.ShgfiUseAttributes);
        var name = own ? path : directory ? "folder" : "file" + path;
        if (Native.SHGetFileInfo(name, directory ? DirectoryAttribute : NormalAttribute, ref info, (uint)Marshal.SizeOf<Native.ShFileInfo>(), flags) == 0 || info.Icon == 0) return Icons[key] = null;
        try { return Icons[key] = ToBitmap(info.Icon, large ? 32 : 16); }
        finally { Native.DestroyIcon(info.Icon); }
    }

    private static WriteableBitmap? ToBitmap(nint icon, int size)
    {
        var header = new Native.BitmapInfoHeader { Size = Marshal.SizeOf<Native.BitmapInfoHeader>(), Width = size, Height = -size, Planes = 1, BitCount = 32 };
        var dc = Native.CreateCompatibleDC(0);
        var dib = Native.CreateDIBSection(dc, ref header, 0, out var bits, 0, 0);
        try
        {
            if (dib == 0) return null;
            var old = Native.SelectObject(dc, dib);
            Native.DrawIconEx(dc, 0, 0, icon, size, size, 0, 0, 3);
            Native.SelectObject(dc, old);
            var pixels = new byte[size * size * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            // XAML wants premultiplied alpha; old icons without alpha come out fully transparent.
            var hasAlpha = false;
            for (var i = 3; i < pixels.Length; i += 4) hasAlpha |= pixels[i] != 0;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                if (!hasAlpha) { if ((pixels[i] | pixels[i + 1] | pixels[i + 2]) != 0) pixels[i + 3] = 255; continue; }
                var a = pixels[i + 3];
                for (var c = 0; c < 3; c++) pixels[i + c] = Math.Min(pixels[i + c], a);
            }
            var bitmap = new WriteableBitmap(size, size);
            pixels.CopyTo(bitmap.PixelBuffer);
            bitmap.Invalidate();
            return bitmap;
        }
        finally { Native.DeleteObject(dib); Native.DeleteDC(dc); }
    }

    public static string TypeName(FileItem item)
    {
        if (item.IsParent) return Core.Config.L.T("Parent directory");
        var key = Key(item);
        if (Types.TryGetValue(key, out var type)) return type;
        var info = new Native.ShFileInfo();
        Native.SHGetFileInfo(item.IsDirectory ? "folder" : "file" + key, item.IsDirectory ? DirectoryAttribute : NormalAttribute, ref info, (uint)Marshal.SizeOf<Native.ShFileInfo>(), Native.ShgfiTypeName | Native.ShgfiUseAttributes);
        return Types[key] = string.IsNullOrEmpty(info.TypeName) ? item.Extension.ToUpperInvariant() + " file" : info.TypeName;
    }
}
