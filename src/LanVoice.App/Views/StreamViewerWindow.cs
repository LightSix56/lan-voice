using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LanVoice.Core.Session;

namespace LanVoice.App.Views;

/// <summary>Shows another participant's screen share. Double-click or F11 toggles full screen, Esc leaves it.</summary>
public sealed class StreamViewerWindow : Window
{
    private readonly VoiceClient _client;
    private readonly ushort _publisherId;
    private readonly CancellationTokenSource _cts = new();
    private readonly Image _image;
    private readonly TextBlock _overlay;
    private readonly TextBlock _stats;
    private BitmapSource? _pending;
    private int _renderQueued;
    private int _framesThisSecond;
    private readonly Stopwatch _fpsClock = Stopwatch.StartNew();
    private WindowState _restoreState;
    private bool _isFullScreen;

    public StreamViewerWindow(VoiceClient client, ushort publisherId, string nickname)
    {
        _client = client;
        _publisherId = publisherId;
        PublisherId = publisherId;

        Title = $"Трансляция: {nickname} — LanVoice";
        Width = 1100;
        Height = 680;
        MinWidth = 320;
        MinHeight = 200;
        Background = Brushes.Black;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _image = new Image { Stretch = Stretch.Uniform, SnapsToDevicePixels = true };
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);

        _overlay = new TextBlock
        {
            Text = "Подключение к трансляции…",
            Foreground = new SolidColorBrush(Color.FromRgb(0xD1, 0xD5, 0xDB)),
            FontSize = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center
        };

        _stats = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)),
            Background = new SolidColorBrush(Color.FromArgb(0x80, 0, 0, 0)),
            Padding = new Thickness(6, 2, 6, 2),
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8),
            Text = "Двойной клик / F11 — полный экран"
        };

        var grid = new Grid();
        grid.Children.Add(_image);
        grid.Children.Add(_overlay);
        grid.Children.Add(_stats);
        Content = grid;

        MouseDoubleClick += (_, _) => ToggleFullScreen();
        KeyDown += OnKeyDown;
        Loaded += async (_, _) => await RunAsync();
    }

    public ushort PublisherId { get; }

    /// <summary>True once the stream has finished or failed; a new "Смотреть" click should open a fresh window.</summary>
    public bool IsEnded { get; private set; }

    private async Task RunAsync()
    {
        try
        {
            await _client.WatchStreamAsync(_publisherId, OnFrame, null, _cts.Token);
            IsEnded = true;
            _overlay.Text = "Трансляция завершена.";
            _overlay.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            IsEnded = true;
            _overlay.Text = $"Не удалось открыть трансляцию:\n{ex.Message}";
            _overlay.Visibility = Visibility.Visible;
        }
    }

    // Called on the network thread. Decoding happens here; the UI thread only ever shows the latest frame.
    private void OnFrame(byte[] jpeg)
    {
        BitmapSource bitmap;
        try
        {
            using var ms = new MemoryStream(jpeg, writable: false);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            bitmap = decoder.Frames[0];
            bitmap.Freeze();
        }
        catch
        {
            return; // Corrupt frame: skip it.
        }

        Interlocked.Exchange(ref _pending, bitmap);
        if (Interlocked.Exchange(ref _renderQueued, 1) == 0)
            Dispatcher.BeginInvoke(RenderPending);
    }

    private void RenderPending()
    {
        Volatile.Write(ref _renderQueued, 0);
        var bitmap = Interlocked.Exchange(ref _pending, null);
        if (bitmap == null)
            return;

        _image.Source = bitmap;
        _overlay.Visibility = Visibility.Collapsed;
        _framesThisSecond++;

        // First frame updates the caption immediately: a static screen may send only one frame.
        if (_fpsClock.ElapsedMilliseconds >= 1000 || _framesThisSecond == 1 && _stats.Text.StartsWith("Двойной", StringComparison.Ordinal))
        {
            _stats.Text = $"{bitmap.PixelWidth}×{bitmap.PixelHeight} · {_framesThisSecond} кадр/с · двойной клик / F11 — полный экран";
            _framesThisSecond = 0;
            _fpsClock.Restart();
        }
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            ToggleFullScreen();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _isFullScreen)
        {
            ToggleFullScreen();
            e.Handled = true;
        }
    }

    private void ToggleFullScreen()
    {
        if (!_isFullScreen)
        {
            _restoreState = WindowState;
            WindowState = WindowState.Normal; // required for the style change to cover the taskbar
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            _stats.Visibility = Visibility.Collapsed;
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            WindowState = _restoreState;
            _stats.Visibility = Visibility.Visible;
        }
        _isFullScreen = !_isFullScreen;
    }

    protected override void OnClosed(EventArgs e)
    {
        _cts.Cancel();
        base.OnClosed(e);
    }
}
