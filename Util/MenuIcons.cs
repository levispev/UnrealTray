using System.Drawing.Text;

namespace UnrealTray.Util;

/// <summary>
/// Images for menu items, at the size Windows uses for small icons. Symbols come from Windows' own
/// icon font, in the menu's text color unless they're a warning; the rest are the icons of the programs they stand for.
/// </summary>
internal static class MenuIcons
{
    private static readonly Dictionary<string, Bitmap?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static Size Size => new(IconFactory.TrayIconSize, IconFactory.TrayIconSize);

    public static Bitmap? Pull => Symbol('\uE896');
    public static Bitmap? Settings => Symbol('\uE713');
    public static Bitmap? Remove => Symbol('\uE711');
    public static Bitmap? End => Symbol('\uE711', Theme.IsDark ? Color.FromArgb(255, 90, 90) : Color.FromArgb(232, 17, 35));

    public static Bitmap? Folder => Cached("folder", () => SystemIcons.GetStockIcon(StockIconId.Folder, Size.Width));

    public static Bitmap? ForApp(string? exe) => exe is null ? null : Cached(exe, () => Icon.ExtractIcon(exe, 0, Size.Width));

    private static Bitmap? Cached(string key, Func<Icon?> load)
    {
        key += $"|{Size.Width}";
        if (Cache.TryGetValue(key, out var image))
            return image;
        try
        {
            using var icon = load();
            image = icon?.ToBitmap();
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not load the menu icon {key}: {ex.Message}");
        }
        return Cache[key] = image;
    }

    private static Bitmap? Symbol(char symbol, Color? fixedColor = null)
    {
        var color = fixedColor ?? SystemColors.ControlText; // Differs between the light and dark themes.
        var size = Size.Width;
        var key = $"{(int)symbol:X}|{color.ToArgb():X}|{size}";
        if (Cache.TryGetValue(key, out var image))
            return image;

        using var font = new Font("Segoe MDL2 Assets", size, GraphicsUnit.Pixel);
        if (font.Name == "Segoe MDL2 Assets") // Otherwise it's missing, and the substitute would draw an empty box.
        {
            image = new Bitmap(size, size);
            using var g = Graphics.FromImage(image);
            using var brush = new SolidBrush(color);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.DrawString(symbol.ToString(), font, brush, 0, 0, StringFormat.GenericTypographic);
        }
        return Cache[key] = image;
    }
}
