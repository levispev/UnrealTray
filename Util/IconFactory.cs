using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using UnrealTray.Config;
using UnrealTray.Unreal;

namespace UnrealTray.Util;

internal static class IconFactory
{
    /// <summary>The size Windows actually draws tray icons at (16 at 100% scaling, 32 at 200%).</summary>
    public static int TrayIconSize => Math.Max(16, SystemInformation.SmallIconSize.Width);

    private static readonly FontFamily LetterFont = CreateLetterFont();

    /// <summary>The embedded app.ico (Assets\app.ico), read once.</summary>
    public static byte[] AppIconBytes { get; } = ReadAppIcon();

    /// <summary>Loads the embedded app icon. With no size, every frame is kept (forms pick their own sizes).</summary>
    public static Icon LoadAppIcon(int? size = null)
    {
        using var stream = new MemoryStream(AppIconBytes, writable: false);
        return size is int s ? new Icon(stream, new Size(s, s)) : new Icon(stream);
    }

    private static byte[] ReadAppIcon()
    {
        using var stream = typeof(IconFactory).Assembly.GetManifestResourceStream("UnrealTray.app.ico")
                           ?? throw new InvalidOperationException("Embedded app icon is missing.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static FontFamily CreateLetterFont()
    {
        try { return new FontFamily("Segoe UI"); }
        catch (ArgumentException) { return new FontFamily(GenericFontFamilies.SansSerif); }
    }

    public static Icon CreateProjectIcon(ProjectEntry project, bool missing, EditorState? editor = null)
    {
        using var bitmap = RenderProjectBitmap(project, TrayIconSize, missing);
        if (editor is { } state)
            DrawEditorDot(bitmap, state);
        return ToIcon(bitmap);
    }

    /// <summary>
    /// Bottom-right status dot: yellow while the editor is loading or closing, green once it's open,
    /// red when it's not responding. A dark edge keeps it visible on any icon.
    /// </summary>
    public static void DrawEditorDot(Bitmap bitmap, EditorState state)
    {
        var color = state switch
        {
            EditorState.Starting or EditorState.Closing => Color.FromArgb(255, 250, 200, 40),
            EditorState.NotResponding => Color.FromArgb(255, 235, 64, 52),
            _ => Color.FromArgb(255, 60, 220, 90),
        };

        var size = bitmap.Width;
        var d = Math.Max(6f, size * 0.44f);
        var edge = Math.Max(1f, size / 16f);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        var outer = new RectangleF(size - d, size - d, d, d);
        using var edgeBrush = new SolidBrush(Color.FromArgb(255, 20, 20, 20));
        using var dotBrush = new SolidBrush(color);
        g.FillEllipse(edgeBrush, outer);
        g.FillEllipse(dotBrush, RectangleF.Inflate(outer, -edge, -edge));
    }

    /// <summary>
    /// Image files that can feed a project's icon in the given mode (the project's own mode if
    /// none is given), in priority order. Initials mode has none.
    /// </summary>
    public static IEnumerable<string> ImageSources(ProjectEntry project, IconMode? mode = null)
    {
        switch (mode ?? project.EffectiveIconMode)
        {
            case IconMode.Custom:
                if (!string.IsNullOrWhiteSpace(project.IconOverride))
                    yield return project.IconOverride;
                break;
            case IconMode.ProjectImage:
                // The thumbnail UE writes next to the .uproject, then the Project Browser's screenshot.
                yield return Path.Combine(project.ProjectDir, project.ProjectName + ".png");
                yield return Path.Combine(project.ProjectDir, "Saved", "AutoScreenshot.png");
                break;
        }
    }

    /// <summary>
    /// Identifies everything a rendered project icon depends on, including the image files'
    /// timestamps (so a new thumbnail from UE invalidates it). Used as a cache key.
    /// </summary>
    public static string RenderKey(ProjectEntry project, int size, bool missing) =>
        string.Join("|", project.EffectiveName, project.Path, project.EffectiveIconMode, missing, size,
            string.Join("|", ImageSources(project).Select(path => path + "@" + Stamp(path))));

    private static string Stamp(string path)
    {
        try { return File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks.ToString() : "-"; }
        catch { return "-"; }
    }

    /// <summary>
    /// Renders a project's icon for its icon mode (or the given one). Falls back to initials when
    /// the mode's image is missing or unusable.
    /// </summary>
    public static Bitmap RenderProjectBitmap(ProjectEntry project, int size, bool missing, IconMode? mode = null)
    {
        var bitmap = TryRenderImage(project, size, mode) ?? RenderInitials(project, size);
        if (!missing)
            return bitmap;

        using (bitmap)
            return ToGrayscale(bitmap, opacity: 0.55f);
    }

    /// <summary>The mode's image, or null if it has none (Initials mode, no thumbnail, bad custom file).</summary>
    public static Bitmap? TryRenderImage(ProjectEntry project, int size, IconMode? mode = null)
    {
        var effective = mode ?? project.EffectiveIconMode;
        return ImageSources(project, effective)
            .Select(path => TryLoadImage(path, size, rejectBlank: effective != IconMode.Custom))
            .FirstOrDefault(b => b is not null);
    }

    /// <summary>Gray dashed tile with a "+", shown for the Custom option before a file is chosen.</summary>
    public static Bitmap RenderPlaceholder(int size)
    {
        var result = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(result);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var inset = Math.Max(1f, size / 16f);
        using var path = RoundedRect(new RectangleF(inset, inset, size - inset * 2, size - inset * 2), size * 0.22f);
        using var pen = new Pen(Color.FromArgb(150, 128, 128, 128), Math.Max(1f, size / 16f)) { DashStyle = DashStyle.Dash };
        g.DrawPath(pen, path);
        using var plus = new Pen(Color.FromArgb(180, 128, 128, 128), Math.Max(1.5f, size / 12f));
        float c = size / 2f, arm = size * 0.18f;
        g.DrawLine(plus, c - arm, c, c + arm, c);
        g.DrawLine(plus, c, c - arm, c, c + arm);
        return result;
    }

    /// <summary>
    /// Converts a bitmap to an Icon that owns its own handle. The temporary HICON from
    /// GetHicon is destroyed straight away so repeated refreshes don't leak GDI handles.
    /// </summary>
    public static Icon ToIcon(Bitmap bitmap)
    {
        var hIcon = bitmap.GetHicon();
        try
        {
            using var borrowed = Icon.FromHandle(hIcon);
            return (Icon)borrowed.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static Bitmap? TryLoadImage(string? path, int size, bool rejectBlank)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        try
        {
            Bitmap result;
            if (path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
            {
                using var icon = new Icon(path, new Size(size, size));
                using var iconBitmap = icon.ToBitmap();
                result = FitSquare(iconBitmap, size);
            }
            else
            {
                // Read via a MemoryStream so the file isn't locked while we hold the image.
                using var stream = new MemoryStream(File.ReadAllBytes(path));
                using var image = Image.FromStream(stream);
                result = FitSquare(image, size);
            }

            if (rejectBlank && IsBlank(result))
            {
                result.Dispose();
                return null;
            }
            return result;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not load icon image {path}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// True for a solid-color image. UE's AutoScreenshot is often pure black (captured
    /// before the viewport drew anything), which is worse than the initials fallback.
    /// </summary>
    private static bool IsBlank(Bitmap bitmap)
    {
        int min = 255, max = 0;
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                var c = bitmap.GetPixel(x, y);
                var luma = (c.R * 299 + c.G * 587 + c.B * 114) / 1000;
                min = Math.Min(min, luma);
                max = Math.Max(max, luma);
                if (max - min > 12)
                    return false;
            }
        }
        return true;
    }

    /// <summary>Center-crops to a square and scales down with high-quality filtering.</summary>
    private static Bitmap FitSquare(Image source, int size)
    {
        var side = Math.Min(source.Width, source.Height);
        var src = new Rectangle((source.Width - side) / 2, (source.Height - side) / 2, side, side);

        var result = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(result);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.SmoothingMode = SmoothingMode.HighQuality;

        // TileFlipXY stops the bicubic filter from pulling transparent pixels in at the edges.
        using var attributes = new ImageAttributes();
        attributes.SetWrapMode(WrapMode.TileFlipXY);
        g.DrawImage(source, new Rectangle(0, 0, size, size), src.X, src.Y, src.Width, src.Height, GraphicsUnit.Pixel, attributes);
        return result;
    }

    private static Bitmap RenderInitials(ProjectEntry project, int size)
    {
        var result = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(result);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        // Color keyed on the .uproject file name so renaming the display name doesn't recolor it.
        var color = ColorFor(project.ProjectName);
        var rect = new RectangleF(0.5f, 0.5f, size - 1f, size - 1f);
        using (var path = RoundedRect(rect, size * 0.22f))
        using (var brush = new SolidBrush(color))
            g.FillPath(brush, path);

        using var letters = LettersPath(Initials(project.EffectiveName), size);
        g.FillPath(Brushes.White, letters);
        return result;
    }

    /// <summary>
    /// The initials as a filled outline, scaled and centered on their actual ink bounds. Centering
    /// a text line instead (DrawString) leaves capitals sitting low, because the line reserves
    /// room for descenders, and leaves narrow letters off-center because of side bearings.
    /// </summary>
    private static GraphicsPath LettersPath(string initials, int size)
    {
        var path = new GraphicsPath();
        path.AddString(initials, LetterFont, (int)FontStyle.Bold, 100f, PointF.Empty, StringFormat.GenericTypographic);

        var ink = path.GetBounds();
        if (ink.Width <= 0 || ink.Height <= 0)
            return path;

        // Capitals fill about half the tile's height, and wide pairs like "WW" are kept clear of the edges.
        var targetHeight = size * (initials.Length > 1 ? 0.42f : 0.50f);
        var scale = Math.Min(targetHeight / ink.Height, size * 0.80f / ink.Width);
        var x = (size - ink.Width * scale) / 2f;
        var y = (size - ink.Height * scale) / 2f;
        if (size <= 32)
        {
            // Whole-pixel placement keeps small letters' edges crisp rather than smeared across two pixels.
            x = MathF.Round(x);
            y = MathF.Round(y);
        }

        using var transform = new Matrix();
        transform.Translate(x, y);
        transform.Scale(scale, scale);
        transform.Translate(-ink.X, -ink.Y);
        path.Transform(transform);
        return path;
    }

    internal static string Initials(string name)
    {
        var words = SplitWords(name);
        if (words.Count >= 3 && IsArticle(words[0]))
            words.RemoveAt(0);

        return words.Count switch
        {
            0 => "?",
            1 => char.ToUpperInvariant(words[0][0]).ToString(),
            _ => $"{char.ToUpperInvariant(words[0][0])}{char.ToUpperInvariant(words[1][0])}",
        };

        static bool IsArticle(string w) =>
            w.Equals("the", StringComparison.OrdinalIgnoreCase) ||
            w.Equals("a", StringComparison.OrdinalIgnoreCase) ||
            w.Equals("an", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Splits on separators and case boundaries: "StarFall_v2" → Star, Fall, v2;
    /// "HUDBattleDemo" → HUD, Battle, Demo; "RPG7Demo" → RPG7, Demo.
    /// </summary>
    private static List<string> SplitWords(string name)
    {
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        for (int i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (!char.IsLetterOrDigit(c))
            {
                Flush();
                continue;
            }
            if (current.Length > 0 && char.IsUpper(c))
            {
                var prev = name[i - 1];
                var startsWord = char.IsLower(prev) || char.IsDigit(prev) ||
                                 (char.IsUpper(prev) && i + 1 < name.Length && char.IsLower(name[i + 1]));
                if (startsWord)
                    Flush();
            }
            current.Append(c);
        }
        Flush();
        return words;

        void Flush()
        {
            if (current.Length > 0)
                words.Add(current.ToString());
            current.Clear();
        }
    }

    private static Color ColorFor(string key)
    {
        // FNV-1a: stable across runs, unlike string.GetHashCode().
        uint hash = 2166136261;
        foreach (var c in key.ToLowerInvariant())
        {
            hash ^= c;
            hash *= 16777619;
        }
        return FromHsl(hash % 360, 0.55, 0.42);
    }

    private static Color FromHsl(double h, double s, double l)
    {
        double c = (1 - Math.Abs(2 * l - 1)) * s;
        double x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        double m = l - c / 2;
        var (r, g, b) = h switch
        {
            < 60 => (c, x, 0d),
            < 120 => (x, c, 0d),
            < 180 => (0d, c, x),
            < 240 => (0d, x, c),
            < 300 => (x, 0d, c),
            _ => (c, 0d, x),
        };
        return Color.FromArgb((int)Math.Round((r + m) * 255), (int)Math.Round((g + m) * 255), (int)Math.Round((b + m) * 255));
    }

    private static Bitmap ToGrayscale(Bitmap source, float opacity)
    {
        var result = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(result);
        using var attributes = new ImageAttributes();
        attributes.SetColorMatrix(new ColorMatrix(new[]
        {
            new[] { 0.30f, 0.30f, 0.30f, 0, 0 },
            new[] { 0.59f, 0.59f, 0.59f, 0, 0 },
            new[] { 0.11f, 0.11f, 0.11f, 0, 0 },
            new[] { 0f, 0, 0, opacity, 0 },
            new[] { 0f, 0, 0, 0, 1 },
        }));
        g.DrawImage(source, new Rectangle(0, 0, source.Width, source.Height),
            0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attributes);
        return result;
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
