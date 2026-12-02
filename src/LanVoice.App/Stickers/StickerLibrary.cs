using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LanVoice.Core.Session;
using LanVoice.Core.Storage;

namespace LanVoice.App.Stickers;

public sealed record StickerItem(string Path, string Name, bool IsBuiltIn);

/// <summary>
/// Built-in sticker pack (drawn at runtime, no image assets) plus the user's own collection
/// stored next to settings.json in "stickers". Must be used on the UI thread.
/// </summary>
public sealed class StickerLibrary
{
    public const int BuiltInPackVersion = 1;
    public const int StickerSize = 256;
    public const int MaxUserStickerDimension = 320;

    private static readonly string[] AllowedExtensions = [".png", ".gif", ".jpg", ".jpeg", ".webp", ".bmp"];

    private readonly string _builtInDir;
    private readonly string _userDir;
    private bool _builtInReady;

    public StickerLibrary()
    {
        string root = Path.Combine(Path.GetDirectoryName(AppSettingsStore.DefaultPath) ?? Path.GetTempPath(), "stickers");
        _builtInDir = Path.Combine(root, $"builtin-v{BuiltInPackVersion}");
        _userDir = Path.Combine(root, "mine");
        LoadUserStickers();
    }

    public ObservableCollection<StickerItem> BuiltIn { get; } = [];
    public ObservableCollection<StickerItem> Mine { get; } = [];

    public string UserDirectory => _userDir;

    public void EnsureBuiltInPack()
    {
        if (_builtInReady)
            return;
        _builtInReady = true;

        Directory.CreateDirectory(_builtInDir);
        foreach (var design in Designs)
        {
            string path = Path.Combine(_builtInDir, design.File + ".png");
            if (!File.Exists(path))
            {
                try { SavePng(Render(design), path); }
                catch { continue; }
            }
            BuiltIn.Add(new StickerItem(path, design.Label, true));
        }
    }

    private void LoadUserStickers()
    {
        Mine.Clear();
        if (!Directory.Exists(_userDir))
            return;
        foreach (var file in Directory.EnumerateFiles(_userDir)
                     .Where(f => AllowedExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                     .OrderBy(File.GetCreationTimeUtc))
        {
            Mine.Add(new StickerItem(file, Path.GetFileNameWithoutExtension(file), false));
        }
    }

    /// <summary>
    /// Copies an image into "my stickers". GIFs are kept as-is (animation), other images larger than
    /// 320 px are downscaled to PNG. Returns the new sticker or throws with a user-facing message.
    /// </summary>
    public StickerItem Add(string sourcePath)
    {
        var info = new FileInfo(sourcePath);
        if (!info.Exists)
            throw new InvalidOperationException("Файл не найден.");
        string ext = info.Extension.ToLowerInvariant();
        if (!AllowedExtensions.Contains(ext))
            throw new InvalidOperationException("Стикером может быть только картинка (PNG, GIF, JPG, WebP).");

        Directory.CreateDirectory(_userDir);
        string baseName = RoomServer.SanitizeFileName(Path.GetFileNameWithoutExtension(info.Name));
        if (baseName.Length > 40)
            baseName = baseName[..40];

        string target;
        if (ext == ".gif")
        {
            if (info.Length > RoomServer.MaxStickerBytes)
                throw new InvalidOperationException("GIF-стикер должен быть не больше 4 МБ.");
            target = UniquePath(baseName, ".gif");
            File.Copy(sourcePath, target);
        }
        else
        {
            BitmapSource image = LoadForSticker(sourcePath);
            target = UniquePath(baseName, ".png");
            SavePng(image, target);
            if (new FileInfo(target).Length > RoomServer.MaxStickerBytes)
            {
                File.Delete(target);
                throw new InvalidOperationException("Картинка слишком большая для стикера.");
            }
        }

        var sticker = new StickerItem(target, Path.GetFileNameWithoutExtension(target), false);
        Mine.Add(sticker);
        return sticker;
    }

    public bool Contains(string sourcePath)
    {
        try
        {
            long len = new FileInfo(sourcePath).Length;
            byte[]? src = null;
            foreach (var s in Mine)
            {
                var fi = new FileInfo(s.Path);
                if (!fi.Exists || fi.Length != len)
                    continue;
                src ??= File.ReadAllBytes(sourcePath);
                if (src.AsSpan().SequenceEqual(File.ReadAllBytes(s.Path)))
                    return true;
            }
        }
        catch { }
        return false;
    }

    public void Remove(StickerItem sticker)
    {
        if (sticker.IsBuiltIn)
            return;
        try { File.Delete(sticker.Path); } catch { }
        Mine.Remove(sticker);
    }

    private string UniquePath(string baseName, string ext)
    {
        string path = Path.Combine(_userDir, baseName + ext);
        for (int i = 2; File.Exists(path); i++)
            path = Path.Combine(_userDir, $"{baseName} ({i}){ext}");
        return path;
    }

    private static BitmapSource LoadForSticker(string path)
    {
        using var fs = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
        BitmapSource frame = decoder.Frames[0];
        int max = Math.Max(frame.PixelWidth, frame.PixelHeight);
        if (max > MaxUserStickerDimension)
        {
            double scale = (double)MaxUserStickerDimension / max;
            frame = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
        }
        frame.Freeze();
        return frame;
    }

    private static void SavePng(BitmapSource image, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    // ---------------- Built-in pack ----------------

    private enum Shape { Circle, Rounded, Bubble, Heart, Star, Burst }

    private sealed record Design(string File, string Label, string Text, Shape Shape, Color Top, Color Bottom, double TextScale = 1.0);

    private static readonly Design[] Designs =
    [
        new("gg", "GG", "GG", Shape.Burst, Color.FromRgb(0x22, 0xC5, 0x5E), Color.FromRgb(0x15, 0x80, 0x3D)),
        new("lol", "ЛОЛ", "ЛОЛ", Shape.Bubble, Color.FromRgb(0xFB, 0x92, 0x3C), Color.FromRgb(0xEA, 0x58, 0x0C)),
        new("ahah", "АХАХ", "АХАХ", Shape.Rounded, Color.FromRgb(0xFA, 0xCC, 0x15), Color.FromRgb(0xCA, 0x8A, 0x04), 0.8),
        new("ok", "ОК", "ОК", Shape.Circle, Color.FromRgb(0x60, 0xA5, 0xFA), Color.FromRgb(0x25, 0x63, 0xEB)),
        new("no", "НЕТ", "НЕТ", Shape.Rounded, Color.FromRgb(0xF8, 0x71, 0x71), Color.FromRgb(0xDC, 0x26, 0x26)),
        new("yes", "ДА", "ДА", Shape.Circle, Color.FromRgb(0x2D, 0xD4, 0xBF), Color.FromRgb(0x0F, 0x76, 0x6E)),
        new("go", "ГО", "ГО!", Shape.Burst, Color.FromRgb(0xA7, 0x8B, 0xFA), Color.FromRgb(0x6D, 0x28, 0xD9)),
        new("wait", "ЖДУ", "ЖДУ", Shape.Bubble, Color.FromRgb(0x94, 0xA3, 0xB8), Color.FromRgb(0x47, 0x55, 0x69)),
        new("rep", "+REP", "+REP", Shape.Rounded, Color.FromRgb(0x4A, 0xDE, 0x80), Color.FromRgb(0x16, 0xA3, 0x4A), 0.8),
        new("what", "?!", "?!", Shape.Bubble, Color.FromRgb(0xF4, 0x72, 0xB6), Color.FromRgb(0xBE, 0x18, 0x5D)),
        new("glhf", "GL HF", "GL\nHF", Shape.Circle, Color.FromRgb(0x81, 0x8C, 0xF8), Color.FromRgb(0x43, 0x38, 0xCA), 0.8),
        new("afk", "AFK", "AFK", Shape.Rounded, Color.FromRgb(0x64, 0x74, 0x8B), Color.FromRgb(0x33, 0x41, 0x55)),
        new("brb", "БРБ", "БРБ", Shape.Bubble, Color.FromRgb(0x22, 0xD3, 0xEE), Color.FromRgb(0x08, 0x91, 0xB2)),
        new("ez", "ИЗИ", "ИЗИ", Shape.Burst, Color.FromRgb(0xE8, 0x79, 0xF9), Color.FromRgb(0xA2, 0x1C, 0xAF)),
        new("love", "Сердце", "", Shape.Heart, Color.FromRgb(0xFB, 0x71, 0x85), Color.FromRgb(0xE1, 0x1D, 0x48)),
        new("star", "Звезда", "", Shape.Star, Color.FromRgb(0xFD, 0xE0, 0x47), Color.FromRgb(0xEA, 0xB3, 0x08))
    ];

    private static BitmapSource Render(Design d)
    {
        const double s = StickerSize;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var fill = new LinearGradientBrush(d.Top, d.Bottom, 90);
            var outline = new Pen(new SolidColorBrush(Color.FromArgb(0xFF, 0x11, 0x14, 0x1A)), 10) { LineJoin = PenLineJoin.Round };
            var highlight = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));

            Geometry shape = d.Shape switch
            {
                Shape.Circle => new EllipseGeometry(new Point(s / 2, s / 2), s * 0.42, s * 0.42),
                Shape.Rounded => new RectangleGeometry(new Rect(s * 0.08, s * 0.2, s * 0.84, s * 0.6), 40, 40),
                Shape.Bubble => Bubble(s),
                Shape.Heart => Heart(s),
                Shape.Star => Star(s, 5, s * 0.44, s * 0.2),
                _ => Star(s, 12, s * 0.46, s * 0.36)
            };

            // Drop shadow, body, glossy highlight.
            dc.PushTransform(new TranslateTransform(0, 8));
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(0x60, 0, 0, 0)), null, shape);
            dc.Pop();
            dc.DrawGeometry(fill, outline, shape);
            dc.PushClip(shape);
            dc.DrawEllipse(highlight, null, new Point(s * 0.38, s * 0.22), s * 0.42, s * 0.16);
            dc.Pop();

            if (!string.IsNullOrEmpty(d.Text))
            {
                var typeface = new Typeface(new FontFamily("Segoe UI Black, Segoe UI"), FontStyles.Normal, FontWeights.Black, FontStretches.Normal);
                double size = s * 0.3 * d.TextScale * (d.Text.Replace("\n", "").Length <= 2 ? 1.25 : 1.0);
                var text = new FormattedText(d.Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, size, Brushes.White, 1.0)
                {
                    TextAlignment = TextAlignment.Center,
                    LineHeight = size * 0.95
                };
                double yOffset = d.Shape == Shape.Bubble ? -s * 0.04 : 0;
                var origin = new Point(s / 2, (s - text.Height) / 2 + yOffset);
                var geometry = text.BuildGeometry(origin);
                dc.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromRgb(0x11, 0x14, 0x1A)), 12) { LineJoin = PenLineJoin.Round }, geometry);
                dc.DrawGeometry(Brushes.White, null, geometry);
            }
        }

        var rtb = new RenderTargetBitmap(StickerSize, StickerSize, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private static Geometry Bubble(double s)
    {
        var body = new RectangleGeometry(new Rect(s * 0.08, s * 0.14, s * 0.84, s * 0.58), 48, 48);
        var tail = new StreamGeometry();
        using (var ctx = tail.Open())
        {
            ctx.BeginFigure(new Point(s * 0.26, s * 0.66), true, true);
            ctx.LineTo(new Point(s * 0.2, s * 0.9), true, true);
            ctx.LineTo(new Point(s * 0.46, s * 0.7), true, true);
        }
        return new CombinedGeometry(GeometryCombineMode.Union, body, tail);
    }

    private static Geometry Heart(double s)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(s * 0.5, s * 0.88), true, true);
            ctx.BezierTo(new Point(s * 0.1, s * 0.6), new Point(s * 0.02, s * 0.3), new Point(s * 0.27, s * 0.17), true, true);
            ctx.BezierTo(new Point(s * 0.4, s * 0.1), new Point(s * 0.5, s * 0.2), new Point(s * 0.5, s * 0.3), true, true);
            ctx.BezierTo(new Point(s * 0.5, s * 0.2), new Point(s * 0.6, s * 0.1), new Point(s * 0.73, s * 0.17), true, true);
            ctx.BezierTo(new Point(s * 0.98, s * 0.3), new Point(s * 0.9, s * 0.6), new Point(s * 0.5, s * 0.88), true, true);
        }
        return g;
    }

    private static Geometry Star(double s, int points, double outer, double inner)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            for (int i = 0; i < points * 2; i++)
            {
                double r = i % 2 == 0 ? outer : inner;
                double a = Math.PI * i / points - Math.PI / 2;
                var p = new Point(s / 2 + r * Math.Cos(a), s / 2 + r * Math.Sin(a));
                if (i == 0)
                    ctx.BeginFigure(p, true, true);
                else
                    ctx.LineTo(p, true, true);
            }
        }
        return g;
    }
}
