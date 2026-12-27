using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LanVoice.App.Audio;
using LanVoice.App.Sharing;

namespace LanVoice.App.ViewModels;

/// <summary>
/// Represents a single watched screen stream rendered inline inside the main window (Discord style):
/// compact tile in the voice stage grid (video + nickname + mute/close, no avatar) that expands to
/// fill the entire top stage on click and collapses back on a second click.
/// </summary>
public sealed class InlineStreamViewItem : INotifyPropertyChanged, IDisposable
{
    private readonly MainViewModel _vm;
    private readonly Dispatcher _dispatcher;
    private readonly Action<InlineStreamViewItem> _onEnded;
    private readonly StreamAudioPlayer _audio;
    private readonly Stopwatch _fpsClock = Stopwatch.StartNew();
    private readonly object _decoderLock = new();
    private readonly object _frameLock = new();
    private readonly List<byte[]> _spareBgra = new(1);
    private readonly CancellationTokenSource _watchCts = new();

    private H264VideoDecoder? _h264Decoder;
    private WriteableBitmap? _h264Bitmap;
    private BitmapSource? _pending;
    private (byte[] Bgra, int Width, int Height)? _pendingBgra;
    private int _renderQueued;
    private int _framesThisSecond;
    private int _disposed;

    private ushort _peerId;
    private string _nickname;
    private ImageSource? _frameSource;
    private string _overlayText;
    private bool _showOverlay = true;
    private string _statsText = "";
    private double _volumePercent;
    private bool _isMuted;

    public InlineStreamViewItem(
        MainViewModel vm,
        Dispatcher dispatcher,
        ushort peerId,
        string nickname,
        Action<InlineStreamViewItem> onEnded)
    {
        _vm = vm;
        _dispatcher = dispatcher;
        _peerId = peerId;
        _nickname = nickname;
        _onEnded = onEnded;

        _audio = new StreamAudioPlayer(vm.OutputDeviceId);
        _volumePercent = vm.StreamVolumePercent;
        _audio.Volume = (float)(_volumePercent / 100.0);
        _overlayText = $"Подключение к {nickname}…";

        _ = WatchAsync(peerId, _watchCts.Token);
    }

    public ushort PeerId
    {
        get => _peerId;
        private set { if (_peerId != value) { _peerId = value; OnPropertyChanged(); } }
    }

    public string Nickname
    {
        get => _nickname;
        private set { if (_nickname != value) { _nickname = value; OnPropertyChanged(); } }
    }

    public ImageSource? FrameSource
    {
        get => _frameSource;
        private set { if (!ReferenceEquals(_frameSource, value)) { _frameSource = value; OnPropertyChanged(); } }
    }

    public string OverlayText
    {
        get => _overlayText;
        private set { if (_overlayText != value) { _overlayText = value; OnPropertyChanged(); } }
    }

    public bool ShowOverlay
    {
        get => _showOverlay;
        private set { if (_showOverlay != value) { _showOverlay = value; OnPropertyChanged(); } }
    }

    public string StatsText
    {
        get => _statsText;
        private set { if (_statsText != value) { _statsText = value; OnPropertyChanged(); } }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (_isMuted != value)
            {
                _isMuted = value;
                _audio.Muted = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(MuteIcon));
                OnPropertyChanged(nameof(MuteTooltip));
            }
        }
    }

    public double VolumePercent
    {
        get => _volumePercent;
        set
        {
            double clamped = Math.Clamp(value, 0, 200);
            if (Math.Abs(_volumePercent - clamped) > 0.1)
            {
                _volumePercent = clamped;
                _audio.Volume = (float)(clamped / 100.0);
                _vm.StreamVolumePercent = clamped;
                if (_isMuted && clamped > 0)
                    IsMuted = false;
                OnPropertyChanged();
                OnPropertyChanged(nameof(VolumeLabel));
                OnPropertyChanged(nameof(MuteIcon));
            }
        }
    }

    public string MuteIcon => !_audio.HasOutput || _isMuted || _volumePercent <= 0.5 ? "🔇" : "🔊";
    public string MuteTooltip => _isMuted ? "Включить звук стрима" : "Выключить звук стрима";
    public string VolumeLabel => $"{Math.Round(_volumePercent)}%";

    public void ToggleMute() => IsMuted = !IsMuted;

    public void SwitchOutputDevice(string? deviceId)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        _audio.SwitchOutputDevice(deviceId);
        OnPropertyChanged(nameof(MuteIcon));
    }

    private ParticipantViewItem? FindMatchingLiveStream(ushort peerId, string targetNick) =>
        _vm.LiveStreams.FirstOrDefault(p => p.PeerId == peerId)
        ?? _vm.LiveStreams.FirstOrDefault(p => string.Equals(p.Nickname, targetNick, StringComparison.OrdinalIgnoreCase));

    private async Task WatchAsync(ushort peerId, CancellationToken ct)
    {
        string targetNick = _nickname;
        const int maxRetries = 5;
        int retry = 0;

        while (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            bool receivedFrame = false;
            try
            {
                await _vm.Client.WatchStreamAsync(
                    peerId,
                    jpeg => { receivedFrame = true; OnVideo(jpeg); },
                    _audio.Push,
                    (isKey, au) => { receivedFrame = true; OnH264(isKey, au); },
                    ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                    return;

                if (retry < maxRetries && _vm.IsInRoom)
                {
                    retry++;
                    await _dispatcher.InvokeAsync(() =>
                    {
                        OverlayText = $"Переподключение… ({retry}/{maxRetries})";
                        ShowOverlay = true;
                    });
                    _audio.Clear();
                    try { await Task.Delay(1000, ct); }
                    catch (OperationCanceledException) { return; }

                    if (FindMatchingLiveStream(peerId, targetNick) is { } live)
                    {
                        peerId = live.PeerId;
                        await _dispatcher.InvokeAsync(() => PeerId = peerId);
                        continue;
                    }

                    // Stream actually ended while retrying: close the inline tile cleanly.
                    await _dispatcher.InvokeAsync(() => _onEnded(this));
                    return;
                }

                await _dispatcher.InvokeAsync(() =>
                {
                    OverlayText = $"Ошибка: {ex.Message}";
                    ShowOverlay = true;
                });
                return;
            }

            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                return;

            if (receivedFrame)
                retry = 0;

            // Allow PeerStreamChanged on the UI dispatcher to update LiveStreams first.
            try { await Task.Delay(150, ct); }
            catch (OperationCanceledException) { return; }

            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                return;

            if (retry < maxRetries && _vm.IsInRoom && FindMatchingLiveStream(peerId, targetNick) is { } stillLive)
            {
                retry++;
                peerId = stillLive.PeerId;
                await _dispatcher.InvokeAsync(() =>
                {
                    PeerId = peerId;
                    OverlayText = "Переподключение…";
                    ShowOverlay = true;
                });
                _audio.Clear();
                try { await Task.Delay(800, ct); }
                catch (OperationCanceledException) { return; }
                continue;
            }

            // Brief grace window in case the friend's stream auto-resumes right away.
            await _dispatcher.InvokeAsync(() =>
            {
                OverlayText = "Трансляция завершена.";
                ShowOverlay = true;
                FrameSource = null;
            });
            _audio.Clear();

            try { await Task.Delay(1500, ct); }
            catch (OperationCanceledException) { return; }

            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                return;

            if (retry < maxRetries && _vm.IsInRoom && FindMatchingLiveStream(peerId, targetNick) is { } resumed)
            {
                retry++;
                peerId = resumed.PeerId;
                await _dispatcher.InvokeAsync(() =>
                {
                    PeerId = peerId;
                    OverlayText = "Переподключение…";
                    ShowOverlay = true;
                });
                continue;
            }

            await _dispatcher.InvokeAsync(() => _onEnded(this));
            return;
        }
    }

    private void OnH264(bool isKeyframe, byte[] annexBAu)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        byte[]? staged = null;
        int w, h;
        lock (_decoderLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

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
            if (Volatile.Read(ref _disposed) != 0)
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
            _dispatcher.BeginInvoke(RenderPending, DispatcherPriority.Render);
    }

    private void OnVideo(byte[] jpeg)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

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
            if (Volatile.Read(ref _disposed) != 0)
                return;

            if (_pendingBgra is { } dropped)
                RecycleBgraBufferLocked(dropped.Bgra);
            _pendingBgra = null;
            _pending = bitmap;
        }

        if (Interlocked.Exchange(ref _renderQueued, 1) == 0)
            _dispatcher.BeginInvoke(RenderPending, DispatcherPriority.Render);
    }

    private void RenderPending()
    {
        Volatile.Write(ref _renderQueued, 0);
        if (Volatile.Read(ref _disposed) != 0)
            return;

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

        BitmapSource? shown = null;
        if (raw is { } frame)
        {
            try
            {
                if (_h264Bitmap == null || _h264Bitmap.PixelWidth != frame.Width || _h264Bitmap.PixelHeight != frame.Height)
                    _h264Bitmap = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Bgr32, null);

                _h264Bitmap.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Bgra, frame.Width * 4, 0);
                shown = _h264Bitmap;
            }
            finally
            {
                lock (_frameLock)
                    RecycleBgraBufferLocked(frame.Bgra);
            }
        }
        else if (jpegBitmap != null)
        {
            shown = jpegBitmap;
        }

        if (shown == null)
            return;

        bool first = _frameSource == null;
        FrameSource = shown;
        ShowOverlay = false;
        _framesThisSecond++;

        if (first || _fpsClock.ElapsedMilliseconds >= 1000)
        {
            StatsText = $"{shown.PixelWidth}×{shown.PixelHeight} · {_framesThisSecond} к/с";
            _framesThisSecond = 0;
            _fpsClock.Restart();
        }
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
        if (Volatile.Read(ref _disposed) == 0 && _spareBgra.Count < 1)
            _spareBgra.Add(buffer);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _watchCts.Cancel(); } catch { }
        _watchCts.Dispose();
        lock (_frameLock)
        {
            _pendingBgra = null;
            _pending = null;
            _spareBgra.Clear();
        }
        _h264Bitmap = null;
        _ = Task.Run(() =>
        {
            lock (_decoderLock)
            {
                _h264Decoder?.Dispose();
                _h264Decoder = null;
            }
        });
        _audio.Dispose();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
