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
using LanVoice.Core.Protocol;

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
    private readonly object _decoderLock = new();
    private readonly object _frameLock = new();
    private readonly List<byte[]> _spareBgra = new(1);
    private CancellationTokenSource? _watchCts;
    private H264VideoDecoder? _h264Decoder;
    private int _decoderGeneration;
    private WriteableBitmap? _h264Bitmap;
    private BitmapSource? _pending;
    private (byte[] Bgra, int Width, int Height)? _pendingBgra;
    private int _renderQueued;
    private int _framesThisSecond;
    private int _generation;
    private int _closed;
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
        SyncDrawUi();

        AnnotationCanvas.StrokeSegmentProduced += OnLocalStrokeSegment;
        AnnotationCanvas.VideoDoubleClicked += ToggleFullScreen;
        _vm.StreamAnnotationReceived += OnStreamAnnotationReceived;
        _vm.PropertyChanged += OnVmPropertyChanged;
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

    public void SwitchOutputDevice(string? deviceId)
    {
        if (Volatile.Read(ref _closed) != 0)
            return;
        _audio.SwitchOutputDevice(deviceId);
        UpdateAudioUi();
    }

    public void SwitchTo(ushort peerId)
    {
        if (CurrentPeerId == peerId && _watchCts is { IsCancellationRequested: false })
            return;

        _watchCts?.Cancel();
        _watchCts = new CancellationTokenSource();
        int generation = Interlocked.Increment(ref _generation);
        CurrentPeerId = peerId;
        _audio.Clear();

        string nick = _vm.Participants.FirstOrDefault(p => p.PeerId == peerId)?.Nickname ?? $"#{peerId}";
        Title = $"Трансляция: {nick} — LanVoice";
        Picture.Source = null;
        AnnotationCanvas.VideoSource = null;
        AnnotationCanvas.Clear();
        _h264Bitmap = null;
        lock (_frameLock)
        {
            if (_pendingBgra is { } dropped)
                RecycleBgraBufferLocked(dropped.Bgra);
            _pendingBgra = null;
            _pending = null;
        }
        _ = Task.Run(() => ResetDecoderForGeneration(generation));
        Overlay.Text = $"Подключение к трансляции {nick}…";
        Overlay.Visibility = Visibility.Visible;
        Stats.Text = nick;
        _ = WatchAsync(peerId, generation, _watchCts.Token);
    }

    private ParticipantViewItem? FindMatchingLiveStream(ushort peerId, string targetNick) =>
        _vm.LiveStreams.FirstOrDefault(p => p.PeerId == peerId)
        ?? _vm.LiveStreams.FirstOrDefault(p => string.Equals(p.Nickname, targetNick, StringComparison.OrdinalIgnoreCase));

    private async Task WatchAsync(ushort peerId, int generation, CancellationToken ct)
    {
        string targetNick = _vm.Participants.FirstOrDefault(p => p.PeerId == peerId)?.Nickname ?? $"#{peerId}";
        const int maxRetries = 5;
        int retry = 0;

        while (!ct.IsCancellationRequested && generation == Volatile.Read(ref _generation))
        {
            bool receivedFrame = false;
            try
            {
                await _vm.Client.WatchStreamAsync(
                    peerId,
                    jpeg => { receivedFrame = true; OnVideo(jpeg, generation); },
                    _audio.Push,
                    (isKey, au) => { receivedFrame = true; OnH264(isKey, au, generation); },
                    ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                if (generation != Volatile.Read(ref _generation) || ct.IsCancellationRequested)
                    return;

                if (retry < maxRetries && _vm.IsInRoom)
                {
                    retry++;
                    Overlay.Text = $"Переподключение к трансляции {targetNick}… ({retry}/{maxRetries})";
                    Overlay.Visibility = Visibility.Visible;
                    _audio.Clear();
                    try { await Task.Delay(1000, ct); }
                    catch (OperationCanceledException) { return; }

                    if (generation != Volatile.Read(ref _generation) || ct.IsCancellationRequested)
                        return;

                    if (FindMatchingLiveStream(peerId, targetNick) is { } live)
                    {
                        peerId = live.PeerId;
                        CurrentPeerId = peerId;
                        continue;
                    }

                    // Stream actually ended while we were retrying: auto-switch to another live stream if any.
                    if (_vm.LiveStreams.FirstOrDefault(p => p.PeerId != peerId) is { } nextLive)
                    {
                        SwitchTo(nextLive.PeerId);
                        return;
                    }
                }

                if (generation == Volatile.Read(ref _generation))
                {
                    Overlay.Text = FindMatchingLiveStream(peerId, targetNick) == null
                        ? "Трансляция завершена."
                        : $"Не удалось открыть трансляцию:\n{ex.Message}";
                    Overlay.Visibility = Visibility.Visible;
                }
                return;
            }

            if (generation != Volatile.Read(ref _generation) || ct.IsCancellationRequested)
                return;

            if (receivedFrame)
                retry = 0;

            // Allow PeerStreamChanged on the UI dispatcher to update LiveStreams before deciding
            // whether this was a transient drop vs intentional stream stop.
            try { await Task.Delay(150, ct); }
            catch (OperationCanceledException) { return; }

            if (generation != Volatile.Read(ref _generation) || ct.IsCancellationRequested)
                return;

            if (retry < maxRetries && _vm.IsInRoom && FindMatchingLiveStream(peerId, targetNick) is { } stillLive)
            {
                retry++;
                peerId = stillLive.PeerId;
                CurrentPeerId = peerId;
                Overlay.Text = $"Переподключение к трансляции {targetNick}…";
                Overlay.Visibility = Visibility.Visible;
                _audio.Clear();
                try { await Task.Delay(800, ct); }
                catch (OperationCanceledException) { return; }
                continue;
            }

            Overlay.Text = "Трансляция завершена.";
            Overlay.Visibility = Visibility.Visible;
            Picture.Source = null;
            _audio.Clear();

            // Like Discord: move on to another live stream if there is one, or reconnect if the same peer resumes.
            try { await Task.Delay(1500, ct); }
            catch (OperationCanceledException) { return; }

            if (generation != Volatile.Read(ref _generation) || ct.IsCancellationRequested)
                return;

            if (retry < maxRetries && _vm.IsInRoom && FindMatchingLiveStream(peerId, targetNick) is { } resumed)
            {
                retry++;
                peerId = resumed.PeerId;
                CurrentPeerId = peerId;
                Overlay.Text = $"Переподключение к трансляции {targetNick}…";
                Overlay.Visibility = Visibility.Visible;
                continue;
            }

            if (_vm.LiveStreams.FirstOrDefault(p => p.PeerId != peerId) is { } next)
                SwitchTo(next.PeerId);
            return;
        }
    }

    // Network thread: decode outside UI/frame locks; under _frameLock only swap buffer references.
    private void OnH264(bool isKeyframe, byte[] annexBAu, int generation)
    {
        if (generation != Volatile.Read(ref _generation) || Volatile.Read(ref _closed) != 0)
            return;

        byte[]? staged = null;
        int w, h;
        lock (_decoderLock)
        {
            if (generation != Volatile.Read(ref _generation) || Volatile.Read(ref _closed) != 0)
                return;

            if (_decoderGeneration < generation)
            {
                _h264Decoder?.Dispose();
                _h264Decoder = null;
                _decoderGeneration = generation;
            }

            try
            {
                _h264Decoder ??= new H264VideoDecoder();
                if (!_h264Decoder.Decode(annexBAu, out var bgra, out w, out h))
                    return;

                int needed = w * 4 * h;
                staged = RentBgraBuffer(needed);
                Buffer.BlockCopy(bgra, 0, staged, 0, needed);
            }
            catch
            {
                _h264Decoder?.Dispose();
                _h264Decoder = null;
                if (staged != null)
                {
                    lock (_frameLock)
                        RecycleBgraBufferLocked(staged);
                }
                return;
            }
        }

        lock (_frameLock)
        {
            if (generation != Volatile.Read(ref _generation) || Volatile.Read(ref _closed) != 0)
            {
                RecycleBgraBufferLocked(staged);
                return;
            }

            if (_pendingBgra is { } dropped)
                RecycleBgraBufferLocked(dropped.Bgra);
            _pendingBgra = (staged, w, h);
            _pending = null;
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

        lock (_frameLock)
        {
            if (generation != Volatile.Read(ref _generation) || Volatile.Read(ref _closed) != 0)
                return;

            if (_pendingBgra is { } dropped)
                RecycleBgraBufferLocked(dropped.Bgra);
            _pendingBgra = null;
            _pending = bitmap;
        }

        if (Interlocked.Exchange(ref _renderQueued, 1) == 0)
            Dispatcher.BeginInvoke(RenderPending, DispatcherPriority.Render);
    }

    private void RenderPending()
    {
        Volatile.Write(ref _renderQueued, 0);

        (byte[] Bgra, int Width, int Height)? raw;
        BitmapSource? jpegBitmap = null;
        lock (_frameLock)
        {
            raw = _pendingBgra;
            _pendingBgra = null;
            if (raw == null)
            {
                jpegBitmap = _pending;
                _pending = null;
            }
        }

        BitmapSource? shownSource = null;
        if (raw is { } frame)
        {
            try
            {
                if (_h264Bitmap == null || _h264Bitmap.PixelWidth != frame.Width || _h264Bitmap.PixelHeight != frame.Height)
                    _h264Bitmap = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Bgr32, null);

                _h264Bitmap.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Bgra, frame.Width * 4, 0);
                shownSource = _h264Bitmap;
            }
            finally
            {
                lock (_frameLock)
                    RecycleBgraBufferLocked(frame.Bgra);
            }
        }
        else if (jpegBitmap != null)
        {
            shownSource = jpegBitmap;
        }

        if (shownSource == null)
            return;

        bool first = Picture.Source == null;
        if (!ReferenceEquals(Picture.Source, shownSource))
        {
            Picture.Source = shownSource;
            AnnotationCanvas.VideoSource = shownSource;
        }
        Overlay.Visibility = Visibility.Collapsed;
        _framesThisSecond++;

        if (first || _fpsClock.ElapsedMilliseconds >= 1000)
        {
            string nick = _vm.Participants.FirstOrDefault(p => p.PeerId == CurrentPeerId)?.Nickname ?? "";
            Stats.Text = $"{nick} · {shownSource.PixelWidth}×{shownSource.PixelHeight} · {_framesThisSecond} кадр/с · ЛКМ — рисовать подсказку · F11 — полный экран";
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

    private void DrawMode_Click(object sender, RoutedEventArgs e)
    {
        _vm.IsDrawModeActive = !_vm.IsDrawModeActive;
        SyncDrawUi();
    }

    private void DrawColor_Click(object sender, RoutedEventArgs e)
    {
        _vm.CycleAnnotationColor();
        SyncDrawUi();
    }

    private void SyncDrawUi()
    {
        AnnotationCanvas.StrokeColorHex = _vm.AnnotationColorHex;
        AnnotationCanvas.DrawOnClickOnlyMode = _vm.IsDrawModeActive;
        DrawModeButton.Background = _vm.IsDrawModeActive
            ? new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6))
            : new SolidColorBrush(Color.FromRgb(0x2A, 0x30, 0x3D));
        try
        {
            if (ColorConverter.ConvertFromString(_vm.AnnotationColorHex) is Color c)
                DrawColorDot.Fill = new SolidColorBrush(c);
        }
        catch { }
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.AnnotationColorHex) or nameof(MainViewModel.IsDrawModeActive))
            SyncDrawUi();
    }

    private void OnLocalStrokeSegment(float[] points, string colorHex)
    {
        if (CurrentPeerId != 0)
            _vm.SendStreamAnnotation(CurrentPeerId, colorHex, points);
    }

    private void OnStreamAnnotationReceived(StreamAnnotationPacket pkt)
    {
        if (Volatile.Read(ref _closed) != 0 || pkt.StreamPeerId != CurrentPeerId)
            return;
        AnnotationCanvas.AddRemoteStroke(pkt.Points, pkt.ColorHex, pkt.FromNickname);
    }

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

    private byte[] RentBgraBuffer(int needed)
    {
        lock (_frameLock)
        {
            for (int i = _spareBgra.Count - 1; i >= 0; i--)
            {
                var candidate = _spareBgra[i];
                _spareBgra.RemoveAt(i);
                if (candidate.Length == needed)
                    return candidate;
            }
        }
        return new byte[needed];
    }

    private void RecycleBgraBufferLocked(byte[] buffer)
    {
        if (Volatile.Read(ref _closed) == 0 && _spareBgra.Count < 1)
            _spareBgra.Add(buffer);
    }

    private void ResetDecoderForGeneration(int generation)
    {
        lock (_decoderLock)
        {
            if (_decoderGeneration < generation)
            {
                _h264Decoder?.Dispose();
                _h264Decoder = null;
                _decoderGeneration = generation;
            }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        Volatile.Write(ref _closed, 1);
        _vm.StreamAnnotationReceived -= OnStreamAnnotationReceived;
        _vm.PropertyChanged -= OnVmPropertyChanged;
        AnnotationCanvas.Clear();
        Interlocked.Increment(ref _generation);
        _watchCts?.Cancel();
        lock (_frameLock)
        {
            _pendingBgra = null;
            _pending = null;
            _spareBgra.Clear();
        }
        _ = Task.Run(() =>
        {
            lock (_decoderLock)
            {
                _h264Decoder?.Dispose();
                _h264Decoder = null;
            }
        });
        _audio.Dispose();
        base.OnClosed(e);
    }
}
