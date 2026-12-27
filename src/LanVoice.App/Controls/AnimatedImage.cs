using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace LanVoice.App.Controls;

/// <summary>
/// Attached property for <see cref="Image"/>: shows a picture from a file path and plays animated GIFs
/// (WPF only shows their first frame). Large animations fall back to a static first frame.
/// Usage: &lt;Image controls:AnimatedImage.Path="{Binding StickerPath}"/&gt;
/// </summary>
public static class AnimatedImage
{
    private const long MaxAnimationPixels = 6_000_000; // ~24 MB max per GIF to keep RAM low
    private const int MaxDecodeWidth = 640;

    public static readonly DependencyProperty PathProperty = DependencyProperty.RegisterAttached(
        "Path", typeof(string), typeof(AnimatedImage), new PropertyMetadata(null, OnPathChanged));

    private static readonly DependencyProperty AnimationProperty = DependencyProperty.RegisterAttached(
        "Animation", typeof(GifAnimation), typeof(AnimatedImage), new PropertyMetadata(null));

    public static string? GetPath(DependencyObject d) => (string?)d.GetValue(PathProperty);
    public static void SetPath(DependencyObject d, string? value) => d.SetValue(PathProperty, value);

    private static void OnPathChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Image image)
            return;

        (image.GetValue(AnimationProperty) as GifAnimation)?.Stop();
        image.ClearValue(AnimationProperty);

        string? path = e.NewValue as string;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            image.Source = null;
            return;
        }

        try
        {
            if (string.Equals(System.IO.Path.GetExtension(path), ".gif", StringComparison.OrdinalIgnoreCase) &&
                GifAnimation.TryCreate(path, image) is { } animation)
            {
                image.SetValue(AnimationProperty, animation);
                image.Source = animation.FirstFrame;
                animation.Start();
                return;
            }

            image.Source = LoadStatic(path);
        }
        catch
        {
            image.Source = null;
        }
    }

    public static BitmapSource LoadStatic(string path)
    {
        int width;
        using (var fs = File.OpenRead(path))
        {
            var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            width = decoder.Frames[0].PixelWidth;
        }

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bmp.UriSource = new Uri(path);
        if (width > MaxDecodeWidth)
            bmp.DecodePixelWidth = MaxDecodeWidth;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private sealed class GifAnimation
    {
        private readonly Image _image;
        private readonly List<(BitmapSource Frame, TimeSpan Delay)> _frames;
        private readonly DispatcherTimer _timer;
        private int _index;
        private bool _stopped;

        private GifAnimation(Image image, List<(BitmapSource, TimeSpan)> frames)
        {
            _image = image;
            _frames = frames;
            _timer = new DispatcherTimer(DispatcherPriority.Render, image.Dispatcher);
            _timer.Tick += (_, _) => Advance();
            image.Unloaded += OnUnloaded;
            image.Loaded += OnLoaded;
        }

        private void OnUnloaded(object sender, RoutedEventArgs e) => _timer.Stop();
        private void OnLoaded(object sender, RoutedEventArgs e) => Start();

        public BitmapSource FirstFrame => _frames[0].Frame;

        public static GifAnimation? TryCreate(string path, Image image)
        {
            using var fs = File.OpenRead(path);
            var decoder = new GifBitmapDecoder(fs, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count < 2)
                return null;

            int width = ReadUShort(decoder.Metadata, "/logscrdesc/Width") ?? decoder.Frames[0].PixelWidth;
            int height = ReadUShort(decoder.Metadata, "/logscrdesc/Height") ?? decoder.Frames[0].PixelHeight;
            if (width <= 0 || height <= 0 || (long)width * height * decoder.Frames.Count > MaxAnimationPixels)
                return null;

            var full = new Rect(0, 0, width, height);
            var frames = new List<(BitmapSource, TimeSpan)>(decoder.Frames.Count);
            BitmapSource? background = null; // what the canvas looks like before drawing the next frame

            foreach (var frame in decoder.Frames)
            {
                var meta = frame.Metadata as BitmapMetadata;
                int left = ReadUShort(meta, "/imgdesc/Left") ?? 0;
                int top = ReadUShort(meta, "/imgdesc/Top") ?? 0;
                int delayCs = ReadUShort(meta, "/grctlext/Delay") ?? 10;
                int disposal = ReadByte(meta, "/grctlext/Disposal") ?? 0;
                var frameRect = new Rect(left, top, frame.PixelWidth, frame.PixelHeight);

                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                {
                    if (background != null)
                        dc.DrawImage(background, full);
                    dc.DrawImage(frame, frameRect);
                }
                var composed = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                composed.Render(visual);
                composed.Freeze();

                // Browsers treat 0/1 hundredths as 100 ms; do the same so "fast" GIFs are not frantic.
                var delay = TimeSpan.FromMilliseconds(delayCs <= 1 ? 100 : delayCs * 10);
                frames.Add((composed, delay));

                background = disposal switch
                {
                    2 => ClearRect(composed, full, frameRect, width, height), // restore to background
                    3 => background,                                         // restore to previous
                    _ => composed
                };
            }

            return new GifAnimation(image, frames);
        }

        private static BitmapSource ClearRect(BitmapSource source, Rect full, Rect hole, int width, int height)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.PushClip(new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(full), new RectangleGeometry(hole)));
                dc.DrawImage(source, full);
                dc.Pop();
            }
            var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();
            return rtb;
        }

        private static int? ReadUShort(BitmapMetadata? meta, string query)
        {
            try { return meta?.GetQuery(query) is ushort v ? v : null; }
            catch { return null; }
        }

        private static int? ReadByte(BitmapMetadata? meta, string query)
        {
            try { return meta?.GetQuery(query) is byte v ? v : null; }
            catch { return null; }
        }

        public void Start()
        {
            if (!_stopped && !_timer.IsEnabled)
            {
                _timer.Interval = _frames[_index].Delay;
                _timer.Start();
            }
        }

        public void Stop()
        {
            _stopped = true;
            _timer.Stop();
            _image.Loaded -= OnLoaded;
            _image.Unloaded -= OnUnloaded;
        }

        private void Advance()
        {
            _index = (_index + 1) % _frames.Count;
            _image.Source = _frames[_index].Frame;
            _timer.Interval = _frames[_index].Delay;
        }
    }
}
