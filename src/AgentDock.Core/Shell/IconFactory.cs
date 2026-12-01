using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;

namespace AgentDock.Core.Shell;

/// <summary>
/// Workspace icons (2.7): a color + letter badge, or a user image converted to a multi-size .ico (16–256px).
/// The taskbar groups every Desktop window under one "Claude" icon, so this is the main way to tell them apart.
/// </summary>
public static class IconFactory
{
    public static readonly int[] Sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];

    public static readonly string[] Palette =
        ["#D97757", "#2563EB", "#16A34A", "#9333EA", "#DB2777", "#EA580C", "#0891B2", "#4B5563", "#CA8A04", "#DC2626"];

    /// <summary>Default badge letters: first letters of up to two words, or the first two characters.</summary>
    public static string DefaultBadgeText(string name)
    {
        var words = name.Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 2) return string.Concat(words.Take(2).Select(w => char.ToUpperInvariant(w[0])));
        var w0 = words.FirstOrDefault() ?? "W";
        var info = new StringInfo(w0);
        return (info.LengthInTextElements >= 2 ? info.SubstringByTextElements(0, 2) : w0).ToUpperInvariant();
    }

    public static void Render(IconSpec spec, string outPath)
    {
        if (spec.Kind == "image" && !string.IsNullOrEmpty(spec.Source) && File.Exists(spec.Source))
            FromImage(spec.Source, outPath);
        else
            Badge(spec.Color, spec.Text, outPath);
    }

    public static void Badge(string colorHex, string text, string outPath)
    {
        var color = ParseColor(colorHex);
        WriteIco(outPath, Sizes.Select(s => RenderBadge(s, color, text)).ToList());
    }

    public static void FromImage(string imagePath, string outPath)
    {
        if (Path.GetExtension(imagePath).Equals(".ico", StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.Copy(imagePath, outPath, overwrite: true);
            return;
        }
        using var src = Image.FromFile(imagePath);
        WriteIco(outPath, Sizes.Select(s => Fit(src, s)).ToList());
    }

    /// <summary>A PNG preview (for the app list) taken from the same rendering.</summary>
    public static void RenderPng(IconSpec spec, int size, string outPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        using var bmp = spec.Kind == "image" && !string.IsNullOrEmpty(spec.Source) && File.Exists(spec.Source) && !spec.Source.EndsWith(".ico", StringComparison.OrdinalIgnoreCase)
            ? FitFromFile(spec.Source, size)
            : RenderBadge(size, ParseColor(spec.Color), spec.Text);
        bmp.Save(outPath, ImageFormat.Png);
    }

    private static Bitmap FitFromFile(string path, int size)
    {
        using var src = Image.FromFile(path);
        return Fit(src, size);
    }

    public static Color ParseColor(string hex)
    {
        try { return ColorTranslator.FromHtml(string.IsNullOrWhiteSpace(hex) ? Palette[0] : hex); }
        catch { return ColorTranslator.FromHtml(Palette[0]); }
    }

    private static Bitmap RenderBadge(int size, Color color, string text)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        var inset = Math.Max(0.5f, size / 32f);
        var rect = new RectangleF(inset, inset, size - 2 * inset, size - 2 * inset);
        using (var path = RoundedRect(rect, size * 0.22f))
        using (var brush = new LinearGradientBrush(rect, Lighten(color, 0.12f), Darken(color, 0.12f), LinearGradientMode.Vertical))
            g.FillPath(brush, path);

        text = (text ?? "").Trim();
        if (text.Length > 3) text = text[..3];
        if (text.Length > 0)
        {
            var scale = text.Length switch { 1 => 0.62f, 2 => 0.46f, _ => 0.34f };
            using var font = new Font("Segoe UI", size * scale, FontStyle.Bold, GraphicsUnit.Pixel);
            using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            var textColor = color.GetBrightness() > 0.72f ? Color.FromArgb(40, 40, 40) : Color.White;
            using var tb = new SolidBrush(textColor);
            g.DrawString(text, font, tb, new RectangleF(0, size * 0.02f, size, size), fmt);
        }
        return bmp;
    }

    private static Bitmap Fit(Image src, int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);
        var scale = Math.Min((float)size / src.Width, (float)size / src.Height);
        var w = src.Width * scale;
        var h = src.Height * scale;
        g.DrawImage(src, (size - w) / 2, (size - h) / 2, w, h);
        return bmp;
    }

    /// <summary>ICO container with PNG-compressed entries (supported by Windows Vista+ at every size).</summary>
    private static void WriteIco(string outPath, List<Bitmap> images)
    {
        try
        {
            var pngs = images.Select(b =>
            {
                using var ms = new MemoryStream();
                b.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }).ToList();

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            var tmp = outPath + ".tmp";
            using (var fs = File.Create(tmp))
            using (var w = new BinaryWriter(fs))
            {
                w.Write((ushort)0);
                w.Write((ushort)1);
                w.Write((ushort)images.Count);
                var offset = 6 + 16 * images.Count;
                for (var i = 0; i < images.Count; i++)
                {
                    var s = images[i].Width;
                    w.Write((byte)(s >= 256 ? 0 : s));
                    w.Write((byte)(s >= 256 ? 0 : s));
                    w.Write((byte)0);
                    w.Write((byte)0);
                    w.Write((ushort)1);
                    w.Write((ushort)32);
                    w.Write(pngs[i].Length);
                    w.Write(offset);
                    offset += pngs[i].Length;
                }
                foreach (var p in pngs) w.Write(p);
            }
            File.Move(tmp, outPath, overwrite: true);
        }
        finally
        {
            foreach (var b in images) b.Dispose();
        }
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    private static Color Lighten(Color c, float a) => Color.FromArgb(c.A, (int)(c.R + (255 - c.R) * a), (int)(c.G + (255 - c.G) * a), (int)(c.B + (255 - c.B) * a));
    private static Color Darken(Color c, float a) => Color.FromArgb(c.A, (int)(c.R * (1 - a)), (int)(c.G * (1 - a)), (int)(c.B * (1 - a)));
}
