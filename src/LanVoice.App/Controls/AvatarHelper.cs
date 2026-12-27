using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LanVoice.Core.Session;

namespace LanVoice.App.Controls;

/// <summary>
/// Resizes/crops user-picked avatar images to compact 128x128 JPEG Base64 and caches decoded frozen ImageSources.
/// </summary>
public static class AvatarHelper
{
    public const int AvatarSize = 128;
    private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new();

    public static string EncodeAvatarFromFile(string filePath)
    {
        var raw = new BitmapImage();
        raw.BeginInit();
        raw.CacheOption = BitmapCacheOption.OnLoad;
        raw.UriSource = new Uri(filePath, UriKind.Absolute);
        raw.EndInit();
        raw.Freeze();

        int side = Math.Min(raw.PixelWidth, raw.PixelHeight);
        if (side <= 0)
            throw new InvalidOperationException("Изображение повреждено или пустое.");

        int cropX = (raw.PixelWidth - side) / 2;
        int cropY = (raw.PixelHeight - side) / 2;
        var cropped = new CroppedBitmap(raw, new Int32Rect(cropX, cropY, side, side));

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, AvatarSize, AvatarSize));
            dc.DrawImage(cropped, new Rect(0, 0, AvatarSize, AvatarSize));
        }

        var rtb = new RenderTargetBitmap(AvatarSize, AvatarSize, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();

        // Try quality 82 first, step down if a complex image exceeds the server limit.
        foreach (int q in new[] { 82, 70, 55, 40 })
        {
            using var ms = new MemoryStream();
            var encoder = new JpegBitmapEncoder { QualityLevel = q };
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            encoder.Save(ms);
            string b64 = Convert.ToBase64String(ms.ToArray());
            if (b64.Length <= RoomServer.MaxAvatarBase64Length)
                return b64;
        }

        throw new InvalidOperationException("Не удалось сжать аватар до допустимого размера.");
    }

    public static ImageSource? Decode(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
            return null;

        if (Cache.Count > 64)
            Cache.Clear();

        return Cache.GetOrAdd(base64, static b64 =>
        {
            try
            {
                byte[] bytes = Convert.FromBase64String(b64);
                using var ms = new MemoryStream(bytes, writable: false);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                return null;
            }
        });
    }
}
