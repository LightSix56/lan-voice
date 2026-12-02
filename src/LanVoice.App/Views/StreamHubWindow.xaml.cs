using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LanVoice.App.Audio;
using LanVoice.App.Sharing;
using LanVoice.App.ViewModels;

namespace LanVoice.App.Views;

/// <summary>
/// Discord-like stream viewer: a strip of everyone who is live (click to switch), stream audio with
/// its own volume, pop-out into another window, full screen (double click / F11, Esc to leave).
/// </summary>
public partial class StreamHubWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly StreamAudioPlayer _audio;
    private readonly Stopwatch _fpsClock = Stopwatch.StartNew();
    private readonly object _h264Lock = new();
    private CancellationTokenSource? _watchCts;
    private H264VideoDecoder? _h264Decoder;
    private WriteableBitmap? _h264Bitmap;
    private BitmapSource? _pending;
    private (byte[] Bgra, int Width, int Height)? _pendingBgra;
    private byte[] _bgraStaging = [];
    private int _renderQueued;
    private int _framesThisSecond;
    private int _generation;
    private bool _isFullScreen;
    private WindowState _restoreState;

    public StreamHubWindow(MainViewModel vm, ushort peerId)
    {
        InitializeComponent();
        _vm = vm;
        _audio = new StreamAudioPlayer(vm.OutputDeviceId);
        StreamTabs.ItemsSource = vm.LiveStreams;

        VolumeSlider.Value = vm.StreamVolumePercent;
        _audio.Volume = (float)(vm.StreamVolumePercent / 100.0);
        UpdateAudioUi();

        Stage.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) ToggleFullScreen(); };
        KeyDown += OnKeyDown;
        Loaded += (_, _) => SwitchTo(peerId);
    }

    public static readonly DependencyProperty CurrentPeerIdProperty = DependencyProperty.Register(
        nameof(CurrentPeerId), typeof(ushort), typeof(StreamHubWindow), new PropertyMetadata((ushort)0));

    /// <summary>Peer whose stream is shown (dependency property so the tab strip can highlight it).</summary>
    public ushort CurrentPeerId
    {
        get => (ushort)GetValue(CurrentPeerIdProperty);
        private set => SetValue(CurrentPeerIdProperty, value);
    }

    public void SwitchTo(ushort peerId)
    {
        if (CurrentPeerId == peerId && _watchCts is { IsCancellationRequested: false })
            return;

        _watchCts?.Cancel();
        _watchCts = new CancellationTokenSource();
        int generation = ++_generation;
        CurrentPeerId = peerId;
        _audio.Clear();

        string nick = _vm.Participants.FirstOrDefault(p => p.PeerId == peerId)?.Nickname ?? $"#{peerId}";
        Title = $"Трансляция: {nick} — LanVoice";
        Picture.Source = null;
        _h264Bitmap = null;
        _pending = null;
        _pendingBgra = null;
        lock (_h264Lock)
        {
            _h264Decoder?.Dispose();
            _h264Decoder = null;
        }
        Overlay.Text = $"Подключение к трансляции {nick}…";
        Overlay.Visibility = Visibility.Visible;
        Stats.Text = nick;
        _ = WatchAsync(peerId, generation, _watchCts.Token);
    }

    private async Task WatchAsync(ushort peerId, int generation, CancellationToken ct)
    {
        try
        {
            await _vm.Client.WatchStreamAsync(
                peerId,
                jpeg => OnVideo(jpeg, generation),
                _audio.Push,
                (isKey, au) => OnH264(isKey, au, generation),
                ct);
            if (generation != _generation)
                return;

            Overlay.Text = "Трансляция завершена.";
            Overlay.Visibility = Visibility.Visible;
            Picture.Source = null;
            _audio.Clear();

            // Like Discord: move on to another live stream if there is one.
            await Task.Delay(1500);
            if (generation == _generation && _vm.LiveStreams.FirstOrDefault(p => p.PeerId != peerId) is { } next)
                SwitchTo(next.PeerId);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (generation == _generation)
            {
                Overlay.Text = $"Не удалось открыть трансляцию:\n{ex.Message}";
                Overlay.Visibility = Visibility.Visible;
            }
        }
    }

    // Network thread: decode here, the UI thread only shows the newest picture.
    private void OnH264(bool isKeyframe, byte[] annexBAu, int generation)
    {
        if (generation != Volatile.Read(ref _generation))
            return;

        byte[] copy;
        int w, h;
        lock (_h264Lock)
        {
            if (generation != Volatile.Read(ref _generation))
                return;

            try
            {
                _h264Decoder ??= new H264VideoDecoder();
                if (!_h264Decoder.Decode(annexBAu, out var bgra, out w, out h))
                    return;

                int needed = w * 4 * h;
                if (_bgraStaging.Length != needed)
                    _bgraStaging = new byte[needed];
                Buffer.BlockCopy(bgra, 0, _bgraStaging, 0, needed);
                copy = _bgraStaging;
                _pendingBgra = (copy, w, h);
                _pending = null;
            }
            catch
            {
                _h264Decoder?.Dispose();
                _h264Decoder = null;
                return;
            }
        }

        if (Interlocked.Exchange(ref _renderQueued, 1) == 0)
            Dispatcher.BeginInvoke(RenderPending, DispatcherPriority.Render);
    }

    private void OnVideo(byte[] jpeg, int generation)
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
            return;
        }

        if (generation != Volatile.Read(ref _generation))
            return;

        lock (_h264Lock)
            _pendingBgra = null;
        Interlocked.Exchange(ref _pending, bitmap);
        if (Interlocked.Exchange(ref _renderQueued, 1) == 0)
            Dispatcher.BeginInvoke(RenderPending, DispatcherPriority.Render);
    }

    private void RenderPending()
    {
        Volatile.Write(ref _renderQueued, 0);

        BitmapSource? shownSource = null;
        lock (_h264Lock)
        {
            if (_pendingBgra is { } raw)
            {
                _pendingBgra = null;
                if (_h264Bitmap == null || _h264Bitmap.PixelWidth != raw.Width || _h264Bitmap.PixelHeight != raw.Height)
                    _h264Bitmap = new WriteableBitmap(raw.Width, raw.Height, 96, 96, PixelFormats.Bgr32, null);

                _h264Bitmap.WritePixels(new Int32Rect(0, 0, raw.Width, raw.Height), raw.Bgra, raw.Width * 4, 0);
                shownSource = _h264Bitmap;
            }
        }
        if (shownSource == null && Interlocked.Exchange(ref _pending, null) is { } bmp)
        {
            shownSource = bmp;
        }

        if (shownSource == null)
            return;

        bool first = Picture.Source == null;
        if (!ReferenceEquals(Picture.Source, shownSource))
            Picture.Source = shownSource;
        Overlay.Visibility = Visibility.Collapsed;
        _framesThisSecond++;

        if (first || _fpsClock.ElapsedMilliseconds >= 1000)
        {
            string nick = _vm.Participants.FirstOrDefault(p => p.PeerId == CurrentPeerId)?.Nickname ?? "";
            Stats.Text = $"{nick} · {shownSource.PixelWidth}×{shownSource.PixelHeight} · {_framesThisSecond} кадр/с · двойной клик / F11 — полный экран";
            _framesThisSecond = 0;
            _fpsClock.Restart();
        }
    }

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ushort peerId })
            SwitchTo(peerId);
    }

    private void NewWindow_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentPeerId != 0)
            _vm.OpenStreamWindow(CurrentPeerId);
    }

    private void FullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        _audio.Muted = !_audio.Muted;
        UpdateAudioUi();
    }

    private void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_audio == null)
            return;
        _audio.Volume = (float)(e.NewValue / 100.0);
        _vm.StreamVolumePercent = e.NewValue;
        if (_audio.Muted && e.NewValue > 0)
            _audio.Muted = false;
        UpdateAudioUi();
    }

    private void UpdateAudioUi()
    {
        if (!_audio.HasOutput)
        {
            MuteButton.Content = "🔇";
            MuteButton.ToolTip = "Нет устройства вывода звука";
            VolumeLabel.Text = "—";
            return;
        }
        MuteButton.Content = _audio.Muted || _audio.Volume <= 0 ? "🔇" : "🔊";
        VolumeLabel.Text = $"{Math.Round(VolumeSlider.Value)}%";
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11 || (e.Key == Key.Escape && _isFullScreen))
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
            TopBar.Visibility = Visibility.Collapsed;
            StatsBox.Visibility = Visibility.Collapsed;
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            WindowState = _restoreState;
            TopBar.Visibility = Visibility.Visible;
            StatsBox.Visibility = Visibility.Visible;
        }
        _isFullScreen = !_isFullScreen;
    }

    protected override void OnClosed(EventArgs e)
    {
        _generation++;
        _watchCts?.Cancel();
        lock (_h264Lock)
        {
            _h264Decoder?.Dispose();
            _h264Decoder = null;
        }
        _audio.Dispose();
        base.OnClosed(e);
    }
}
