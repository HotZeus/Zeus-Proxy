using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Zeus.Core;

namespace Zeus.Desktop;

/// <summary>
/// Draws the Zeus banner shown at the top of the in-game /news panel and saves it into the game's own
/// install folder as a texture (RTTEX), where the game looks up "interface/large/..." images. Only this one file
/// of Zeus's own is written; nothing of the game is changed.
/// </summary>
internal static class GameBanner
{
    private const string GamePath = "interface/large/zeus_banner.rttex";
    private const int Width = 1024, Height = 256;

    /// <summary>Writes the banner (in the background) and tells the relay where the game finds it.</summary>
    public static void Install(string version) => Task.Run(() =>
    {
        try
        {
            // The game reads its own interface images from its install folder (where other proxies put
            // theirs too); a copy in its download cache is not picked up.
            string cache = Path.GetDirectoryName(ItemDatabase.DefaultPath)!;
            string game = Path.GetDirectoryName(cache)!;
            if (!File.Exists(Path.Combine(game, "Growtopia.exe"))) return;
            string stale = Path.Combine(cache, GamePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(stale)) File.Delete(stale); // written there by 0.3.20
            string target = Path.Combine(game, GamePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            byte[] texture = Encode(Draw(version));
            if (!File.Exists(target) || !File.ReadAllBytes(target).AsSpan().SequenceEqual(texture))
            {
                string temporary = target + ".tmp";
                File.WriteAllBytes(temporary, texture);
                File.Move(temporary, target, true);
            }
            RelayEngine.NewsBanner = GamePath;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ExternalException or ArgumentException)
        {
            try { if (Telemetry.LogFilePath is { } log) File.AppendAllText(log, $"Haber banner'ı yazılamadı: {error.Message}{Environment.NewLine}"); } catch (IOException) { }
        }
    });

    /// <summary>
    /// The banner made with ChatGPT, title included (Assets/banner_bg.png; the original in assets/ai).
    /// The version is shown under the news panel's heading instead. Falls back to the drawn banner.
    /// </summary>
    internal static Bitmap Draw(string version)
    {
        using var stream = typeof(GameBanner).Assembly.GetManifestResourceStream("Zeus.Desktop.banner_bg.png");
        if (stream == null) return DrawClassic(version);
        var bitmap = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        using (var picture = Image.FromStream(stream)) g.DrawImage(picture, new Rectangle(0, 0, Width, Height));
        return bitmap;
    }

    private static Bitmap DrawClassic(string version)
    {
        var bitmap = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;

        Color night = Color.FromArgb(15, 13, 9), deep = Color.FromArgb(38, 30, 12);
        Color gold = Color.FromArgb(245, 197, 66), bright = Color.FromArgb(255, 228, 92), amber = Color.FromArgb(255, 159, 28);
        var frame = new Rectangle(4, 4, Width - 9, Height - 9);

        // Background: dark night with a warm glow behind the bolt and title.
        using (var path = Rounded(frame, 26))
        {
            using (var fill = new LinearGradientBrush(frame, deep, night, LinearGradientMode.Vertical)) g.FillPath(fill, path);
            using (var glowPath = new GraphicsPath())
            {
                glowPath.AddEllipse(-60, -120, 620, 500);
                using var glow = new PathGradientBrush(glowPath) { CenterColor = Color.FromArgb(110, amber), SurroundColors = [Color.FromArgb(0, amber)] };
                g.SetClip(path);
                g.FillPath(glow, glowPath);
                // Thin diagonal rays.
                using var ray = new Pen(Color.FromArgb(18, gold), 2);
                for (int x = -200; x < Width + 200; x += 34) g.DrawLine(ray, x, Height, x + 160, 0);
                g.ResetClip();
            }
            using var border = new Pen(gold, 6);
            g.DrawPath(border, path);
            using var inner = new Pen(Color.FromArgb(120, amber), 2);
            using var innerPath = Rounded(Rectangle.Inflate(frame, -9, -9), 20);
            g.DrawPath(inner, innerPath);
        }

        // The logo: a Z whose diagonal is a lightning strike (same shape as the exe icon, assets/logo.py).
        (float X, float Y)[] z = [(22, 18), (78, 18), (78, 29), (52, 50), (64, 50), (40, 71), (78, 71), (78, 82), (22, 82), (22, 71), (48, 50), (36, 50), (60, 29), (22, 29)];
        // Drawn as the icon's badge: dark rounded square, gold frame, the Z inside.
        var badge = new Rectangle(30, 50, 156, 156);
        using (var badgeShadow = Rounded(new Rectangle(badge.X + 6, badge.Y + 7, badge.Width, badge.Height), 36))
        using (var shade = new SolidBrush(Color.FromArgb(140, 0, 0, 0))) g.FillPath(shade, badgeShadow);
        using (var badgePath = Rounded(badge, 36))
        {
            using (var badgeFill = new LinearGradientBrush(badge, Color.FromArgb(46, 36, 14), night, LinearGradientMode.Vertical)) g.FillPath(badgeFill, badgePath);
            using var frameFill = new LinearGradientBrush(badge, bright, amber, LinearGradientMode.Vertical);
            using var framePen = new Pen(frameFill, 8);
            g.DrawPath(framePen, badgePath);
        }
        PointF[] bolt = z.Select(p => new PointF(108 + (p.X - 50) * 1.78f, 128 + (p.Y - 50) * 1.78f)).ToArray();
        using (var shadow = new SolidBrush(Color.FromArgb(150, 0, 0, 0)))
            g.FillPolygon(shadow, bolt.Select(p => new PointF(p.X + 3, p.Y + 4)).ToArray());
        using (var boltFill = new LinearGradientBrush(new RectangleF(55, 76, 102, 104), bright, amber, LinearGradientMode.Vertical))
            g.FillPolygon(boltFill, bolt);
        using (var boltEdge = new Pen(Color.FromArgb(70, 40, 0), 4) { LineJoin = LineJoin.Round })
            g.DrawPolygon(boltEdge, bolt);

        // Title with an outline, like the game's own banners.
        using var family = new FontFamily(GenericFontFamilies.SansSerif);
        FontFamily titleFamily = FontFamily.Families.FirstOrDefault(f => f.Name == "Segoe UI Black") ?? FontFamily.Families.FirstOrDefault(f => f.Name == "Arial Black") ?? family;
        DrawOutlined(g, "ZEUS PROXY", titleFamily, FontStyle.Regular, 92, new PointF(196, 34), bright, amber, Color.FromArgb(55, 30, 0), 12);
        FontFamily subFamily = FontFamily.Families.FirstOrDefault(f => f.Name == "Segoe UI Semibold") ?? family;
        DrawOutlined(g, "GROWTOPIA PROXY  ·  v" + version, subFamily, FontStyle.Regular, 34, new PointF(204, 160), Color.White, Color.FromArgb(255, 236, 190), Color.FromArgb(55, 30, 0), 7);
        return bitmap;
    }

    private static void DrawOutlined(Graphics g, string text, FontFamily family, FontStyle style, float size, PointF at, Color top, Color bottom, Color outline, float width)
    {
        using var path = new GraphicsPath();
        path.AddString(text, family, (int)style, size, at, StringFormat.GenericTypographic);
        using (var shadow = new GraphicsPath())
        {
            shadow.AddString(text, family, (int)style, size, new PointF(at.X + 5, at.Y + 6), StringFormat.GenericTypographic);
            using var shadowPen = new Pen(Color.FromArgb(140, 0, 0, 0), width) { LineJoin = LineJoin.Round };
            g.DrawPath(shadowPen, shadow);
        }
        using (var pen = new Pen(outline, width) { LineJoin = LineJoin.Round }) g.DrawPath(pen, path);
        var bounds = path.GetBounds();
        using var fill = new LinearGradientBrush(new RectangleF(bounds.X, bounds.Y - 1, bounds.Width, bounds.Height + 2), top, bottom, LinearGradientMode.Vertical);
        g.FillPath(fill, path);
    }

    private static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        int d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>
    /// RTPACK (zlib) around an RTTXTR texture: a 124-byte header, then RGBA rows from the bottom up —
    /// the same layout as the game's own banners in its cache.
    /// </summary>
    internal static byte[] Encode(Bitmap bitmap)
    {
        int w = bitmap.Width, h = bitmap.Height;
        var texture = new byte[124 + w * h * 4];
        "RTTXTR"u8.CopyTo(texture);
        BitConverter.TryWriteBytes(texture.AsSpan(8), h);
        BitConverter.TryWriteBytes(texture.AsSpan(12), w);
        BitConverter.TryWriteBytes(texture.AsSpan(16), 5121); // GL_UNSIGNED_BYTE (RGBA)
        BitConverter.TryWriteBytes(texture.AsSpan(20), h);
        BitConverter.TryWriteBytes(texture.AsSpan(24), w);
        texture[28] = 1; // uses alpha
        texture[29] = 0; // not compressed
        BitConverter.TryWriteBytes(texture.AsSpan(32), 1); // one mip level
        // The mip table at 100: height, width and byte size of each level. The game's interface image loader
        // draws nothing without it (seen live in December 2026: every Zeus banner blank, the game's own and
        // other proxies' images, which carry the table, fine).
        BitConverter.TryWriteBytes(texture.AsSpan(100), h);
        BitConverter.TryWriteBytes(texture.AsSpan(104), w);
        BitConverter.TryWriteBytes(texture.AsSpan(108), w * h * 4);
        var data = bitmap.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            var row = new byte[w * 4];
            for (int y = 0; y < h; y++)
            {
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                int target = 124 + (h - 1 - y) * w * 4; // bottom row first
                for (int x = 0; x < w; x++)
                {
                    int i = x * 4;
                    texture[target + i] = row[i + 2];     // R
                    texture[target + i + 1] = row[i + 1]; // G
                    texture[target + i + 2] = row[i];     // B
                    texture[target + i + 3] = row[i + 3]; // A
                }
            }
        }
        finally { bitmap.UnlockBits(data); }

        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.SmallestSize, leaveOpen: true)) zlib.Write(texture);
        var result = new byte[32 + packed.Length];
        "RTPACK"u8.CopyTo(result);
        BitConverter.TryWriteBytes(result.AsSpan(8), (int)packed.Length);
        BitConverter.TryWriteBytes(result.AsSpan(12), texture.Length);
        result[16] = 1; // zlib
        packed.ToArray().CopyTo(result, 32);
        return result;
    }
}
