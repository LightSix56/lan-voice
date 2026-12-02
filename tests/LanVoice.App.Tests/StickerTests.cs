using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LanVoice.App.Stickers;

namespace LanVoice.App.Tests;


public class StickerTests
{
    private static void RunSta(Action body)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { error = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error != null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    [Fact]
    public void BuiltInPack_IsGenerated_AndUserStickersCanBeAddedAndRemoved()
    {
        string root = Path.Combine(Path.GetTempPath(), "LanVoiceUiTests", "stickers-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable("LANVOICE_SETTINGS_PATH", Path.Combine(root, "settings.json"));

        RunSta(() =>
        {
            var lib = new StickerLibrary();
            lib.EnsureBuiltInPack();
            Assert.Equal(16, lib.BuiltIn.Count);
            Assert.All(lib.BuiltIn, s => Assert.True(new FileInfo(s.Path).Length > 1000));

            // Contact sheet for visual inspection.
            const int cell = 128;
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x31, 0x33, 0x38)), null, new Rect(0, 0, cell * 8, cell * 2));
                for (int i = 0; i < lib.BuiltIn.Count; i++)
                {
                    var bmp = new BitmapImage(new Uri(lib.BuiltIn[i].Path));
                    dc.DrawImage(bmp, new Rect(i % 8 * cell, i / 8 * cell, cell, cell));
                }
            }
            var rtb = new RenderTargetBitmap(cell * 8, cell * 2, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using (var fs = File.Create(Path.Combine(Path.GetTempPath(), "LanVoiceUiTests", "stickers-sheet.png")))
                enc.Save(fs);

            // A big photo becomes a 320 px PNG sticker.
            string photo = Path.Combine(root, "фото кота.jpg");
            var big = new RenderTargetBitmap(1600, 1200, 96, 96, PixelFormats.Pbgra32);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
                dc.DrawRectangle(Brushes.OrangeRed, null, new Rect(0, 0, 1600, 1200));
            big.Render(dv);
            var jpg = new JpegBitmapEncoder();
            jpg.Frames.Add(BitmapFrame.Create(big));
            using (var fs = File.Create(photo))
                jpg.Save(fs);

            var added = lib.Add(photo);
            Assert.EndsWith(".png", added.Path);
            var decoded = BitmapDecoder.Create(new Uri(added.Path), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            Assert.Equal(320, decoded.PixelWidth);
            Assert.True(lib.Contains(added.Path));
            Assert.Single(lib.Mine);

            var reloaded = new StickerLibrary();
            Assert.Single(reloaded.Mine);

            lib.Remove(added);
            Assert.Empty(lib.Mine);
            Assert.False(File.Exists(added.Path));

            Assert.Throws<InvalidOperationException>(() => lib.Add(Path.Combine(root, "settings.json")));
        });
    }
}
