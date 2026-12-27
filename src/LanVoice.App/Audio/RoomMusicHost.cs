using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using LanVoice.App.Sharing;
using LanVoice.Core.Audio;
using LanVoice.Core.Protocol;
using LanVoice.Core.Session;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace LanVoice.App.Audio;

/// <summary>
/// Host-side synchronized room music player:
/// - Plays local files (.mp3/.wav/.flac/.ogg/.m4a), direct audio URLs, YouTube/SoundCloud/Yandex Music links, and text search queries.
/// - Supports endless "Wave" (auto-radio of similar tracks based on the current track via YouTube RD Mix).
/// - Supports live single-window audio capture (e.g. Yandex Music "Моя волна" / Spotify / browser) with zero extra RAM.
/// - Streams 48 kHz stereo Opus frames to all peers; every peer controls their own volume, mute, and auto-ducking.
/// </summary>
public sealed partial class RoomMusicHost : IAsyncDisposable
{
    private const int MaxQueueLength = 50;
    private const int MaxPlayedHistory = 100;
    private const int MaxPendingResolves = 6;
    private static readonly TimeSpan GuestAddUrlCooldown = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan YtDlpTimeout = TimeSpan.FromSeconds(25);
    private static readonly SemaphoreSlim YtDlpDownloadLock = new(1, 1);

    private sealed record QueuedTrack(
        string TrackId,
        string Title,
        string AddedBy,
        string Source,
        double DurationSeconds,
        string? DisplayUrl,
        bool DeleteAfterPlay,
        string? SeedVideoId = null,
        bool NeedsResolve = false);

    private static readonly HttpClient SharedHttp = CreateHttpClient();

    private readonly RoomServer _server;
    private readonly Action<string> _onStatus;
    private readonly object _sync = new();
    private readonly List<QueuedTrack> _queue = [];
    private readonly HashSet<string> _playedVideoIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _playedOrder = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly SemaphoreSlim _resolveLock = new(1, 1);
    private readonly ConcurrentDictionary<ushort, long> _guestAddUrlLastMs = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _workerTask;

    private QueuedTrack? _current;
    private StreamAudioCapture? _liveCapture;
    private string? _liveCaptureTitle;
    private string? _liveCaptureAddedBy;
    private string? _lastSeedVideoId;
    private string? _lastSeedTitle;
    private bool _isWaveEnabled;
    private bool _isPaused;
    private bool _skipRequested;
    private bool _stopRequested;
    private double _positionSeconds;
    private int _pendingResolves;
    private int _disposed;

    /// <summary>Optional confirmation callback invoked when a guest requests a track and yt-dlp.exe must be downloaded.</summary>
    public Func<bool>? ConfirmYtDlpDownload { get; set; }

    public RoomMusicHost(RoomServer server, Action<string> onStatus)
    {
        _server = server;
        _onStatus = onStatus;
        _server.MusicCommandReceived += OnMusicCommand;
        _server.MusicFileUploaded += OnMusicFileUploaded;
        _workerTask = Task.Run(() => PlaybackLoopAsync(_cts.Token));
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("ru-RU,ru;q=0.9,en;q=0.7");
        return client;
    }

    private void OnMusicCommand(ushort peerId, string nickname, string action, string? target)
    {
        switch (action.ToLowerInvariant())
        {
            case "add_url" when !string.IsNullOrWhiteSpace(target):
                if (peerId != 1)
                {
                    long nowMs = Environment.TickCount64;
                    if (_guestAddUrlLastMs.TryGetValue(peerId, out long lastMs) &&
                        nowMs - lastMs < (long)GuestAddUrlCooldown.TotalMilliseconds)
                    {
                        return;
                    }
                    _guestAddUrlLastMs[peerId] = nowMs;
                }
                _ = EnqueueQueryOrUrlAsync(target.Trim(), nickname, isHostRequester: peerId == 1);
                break;
            case "play_pause":
                TogglePlayPause();
                break;
            case "skip":
                Skip();
                break;
            case "stop":
                Stop();
                break;
            case "clear":
                ClearQueue();
                break;
            case "toggle_wave":
                ToggleWave();
                break;
            case "remove" when !string.IsNullOrWhiteSpace(target):
                RemoveTrack(target);
                break;
        }
    }

    private void OnMusicFileUploaded(ushort peerId, string nickname, string fileName, string savedPath)
    {
        string title = Path.GetFileNameWithoutExtension(fileName);
        EnqueueFile(savedPath, string.IsNullOrWhiteSpace(title) ? fileName : title, nickname, deleteAfterPlay: true);
    }

    public void EnqueueFile(string filePath, string? title, string addedBy, bool deleteAfterPlay = false)
    {
        if (!File.Exists(filePath))
            return;

        _ = StopLiveCaptureInternalAsync();
        string cleanTitle = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(filePath) : title.Trim();
        var track = new QueuedTrack(
            Guid.NewGuid().ToString("N")[..8],
            cleanTitle,
            addedBy,
            filePath,
            DurationSeconds: 0,
            DisplayUrl: null,
            DeleteAfterPlay: deleteAfterPlay);

        QueuedTrack? evicted = null;
        lock (_sync)
        {
            if (_queue.Count >= MaxQueueLength)
            {
                evicted = _queue[0];
                _queue.RemoveAt(0);
            }
            _queue.Add(track);
        }
        if (evicted != null)
            ReleaseTrackFile(evicted);

        _signal.Release();
        BroadcastState();
        _onStatus($"🎵 В очередь добавлен трек: {cleanTitle} ({addedBy})");
    }

    /// <summary>
    /// Captures audio directly from a chosen application window on the host PC (e.g. Yandex Music "Моя волна",
    /// Spotify, or browser) using WASAPI IncludeTargetProcessTree — zero extra RAM and full personal volume/mute for peers.
    /// </summary>
    public async Task StartWindowCaptureAsync(CaptureTarget windowTarget, string addedBy)
    {
        if (!windowTarget.IsWindow)
        {
            _onStatus("Выберите окно приложения (например, Яндекс Музыка или браузер).");
            return;
        }

        uint? pid = CaptureCatalog.GetWindowProcessId(windowTarget.Window);
        if (pid is null or 0)
        {
            _onStatus("Не удалось определить процесс выбранного окна.");
            return;
        }

        Stop();
        await StopLiveCaptureInternalAsync().ConfigureAwait(false);

        try
        {
            var capture = await StreamAudioCapture.StartAsync(
                pkt =>
                {
                    if (!_isPaused)
                        _server.PublishMusicOpusPacket(pkt);
                },
                err => _onStatus($"Захват музыки из окна остановлен: {err}"),
                includeProcessId: pid).ConfigureAwait(false);

            lock (_sync)
            {
                _liveCapture = capture;
                _liveCaptureTitle = windowTarget.DisplayName.Replace("🗔 ", "").Trim();
                _liveCaptureAddedBy = addedBy;
                _isPaused = false;
            }
            BroadcastState();
            _onStatus($"🎧 Транслируется музыка из окна: {_liveCaptureTitle}");
        }
        catch (Exception ex)
        {
            _onStatus($"Не удалось захватить звук окна: {ex.Message}");
        }
    }

    private async Task StopLiveCaptureInternalAsync()
    {
        StreamAudioCapture? cap;
        lock (_sync)
        {
            cap = _liveCapture;
            _liveCapture = null;
            _liveCaptureTitle = null;
            _liveCaptureAddedBy = null;
        }
        if (cap != null)
        {
            try { await cap.DisposeAsync().ConfigureAwait(false); } catch { }
            BroadcastState();
        }
    }

    public async Task EnqueueQueryOrUrlAsync(string input, string addedBy, bool isHostRequester = true)
    {
        await StopLiveCaptureInternalAsync().ConfigureAwait(false);
        string trimmed = input.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return;

        // 1. Check if it's a Yandex Music link -> extract "Artist - Track" from page metadata and resolve via YouTube.
        if (TryExtractYandexMusicLink(trimmed))
        {
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var yandexUri) ||
                !await IsSafeExternalMediaUriAsync(yandexUri, _cts.Token).ConfigureAwait(false))
            {
                _onStatus("Ссылка отклонена по соображениям безопасности.");
                return;
            }
            _onStatus("🎵 Определение трека из Яндекс Музыки…");
            string? searchQuery = await TryResolveYandexTitleAsync(trimmed, _cts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(searchQuery))
            {
                _onStatus("Не удалось прочитать название трека с Яндекс Музыки. Введите название трека текстом или используйте «🎧 Из окна».");
                return;
            }
            await ResolveAndEnqueueViaYtDlpAsync($"ytsearch1:{searchQuery}", addedBy, displayUrl: trimmed, isHostRequester).ConfigureAwait(false);
            return;
        }

        // 2. Check if it's a URL.
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            if (!await IsSafeExternalMediaUriAsync(uri, _cts.Token).ConfigureAwait(false))
            {
                _onStatus("Внутренние и локальные сетевые адреса запрещены для загрузки музыки.");
                return;
            }

            string host = uri.Host.ToLowerInvariant();
            bool needsYtDlp = host.Contains("youtube.com") || host.Contains("youtu.be") ||
                              host.Contains("soundcloud.com") || host.Contains("twitch.tv") ||
                              host.Contains("bandcamp.com") || host.Contains("vimeo.com");

            if (!needsYtDlp)
            {
                string title = Uri.UnescapeDataString(Path.GetFileNameWithoutExtension(uri.AbsolutePath));
                if (string.IsNullOrWhiteSpace(title))
                    title = uri.Host;
                EnqueueResolvedTrack(new QueuedTrack(Guid.NewGuid().ToString("N")[..8], title, addedBy, trimmed, 0, trimmed, false));
                return;
            }

            await ResolveAndEnqueueViaYtDlpAsync(trimmed, addedBy, displayUrl: trimmed, isHostRequester).ConfigureAwait(false);
            return;
        }

        // 3. Plain text query (e.g. "Кино Группа крови" or "Phonk") -> search YouTube directly!
        await ResolveAndEnqueueViaYtDlpAsync($"ytsearch1:{trimmed}", addedBy, displayUrl: null, isHostRequester).ConfigureAwait(false);
    }

    private async Task ResolveAndEnqueueViaYtDlpAsync(string target, string addedBy, string? displayUrl, bool isHostRequester)
    {
        if (Interlocked.Increment(ref _pendingResolves) > MaxPendingResolves)
        {
            Interlocked.Decrement(ref _pendingResolves);
            _onStatus("Слишком много одновременных запросов на поиск музыки. Подождите немного.");
            return;
        }

        bool lockAcquired = false;
        try
        {
            await _resolveLock.WaitAsync(_cts.Token).ConfigureAwait(false);
            lockAcquired = true;

            _onStatus("🎵 Поиск и загрузка трека…");
            string? ytDlp = await EnsureYtDlpAsync(isHostRequester, _cts.Token).ConfigureAwait(false);
            if (ytDlp == null)
            {
                _onStatus("Не удалось найти или скачать yt-dlp.exe.");
                return;
            }

            var resolved = await ResolveWithYtDlpAsync(ytDlp, target, _cts.Token).ConfigureAwait(false);
            if (resolved == null)
            {
                _onStatus("Не удалось найти аудиопоток по запросу.");
                return;
            }

            EnqueueResolvedTrack(new QueuedTrack(
                Guid.NewGuid().ToString("N")[..8],
                resolved.Value.Title,
                addedBy,
                resolved.Value.StreamUrl,
                resolved.Value.DurationSeconds,
                displayUrl ?? resolved.Value.WebUrl,
                DeleteAfterPlay: false,
                SeedVideoId: resolved.Value.VideoId));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _onStatus($"Ошибка загрузки трека: {ex.Message}");
        }
        finally
        {
            if (lockAcquired)
                _resolveLock.Release();
            Interlocked.Decrement(ref _pendingResolves);
        }
    }

    private void EnqueueResolvedTrack(QueuedTrack track)
    {
        QueuedTrack? evicted = null;
        lock (_sync)
        {
            if (_queue.Count >= MaxQueueLength)
            {
                evicted = _queue[0];
                _queue.RemoveAt(0);
            }
            _queue.Add(track);
        }
        if (evicted != null)
            ReleaseTrackFile(evicted);
        _signal.Release();
        BroadcastState();
        _onStatus($"🎵 В очередь добавлен трек: {track.Title} ({track.AddedBy})");
    }

    private void ReleaseTrackFile(QueuedTrack track)
    {
        if (track.DeleteAfterPlay)
            _server.ReleaseUploadedMusicFile(track.Source);
    }

    public void ToggleWave()
    {
        bool enabled;
        lock (_sync)
        {
            _isWaveEnabled = !_isWaveEnabled;
            enabled = _isWaveEnabled;
            if (enabled)
                _stopRequested = false;
        }
        BroadcastState();
        _onStatus(enabled
            ? "🌊 Волна включена: после окончания очереди будут подбираться похожие треки."
            : "🌊 Волна выключена.");
        if (enabled)
            _signal.Release();
    }

    public void TogglePlayPause()
    {
        lock (_sync)
        {
            if (_current == null && _liveCapture == null)
                return;
            _isPaused = !_isPaused;
        }
        BroadcastState();
    }

    public void Skip()
    {
        bool isLive;
        lock (_sync)
        {
            isLive = _liveCapture != null;
            if (!isLive)
            {
                _skipRequested = true;
                _isPaused = false;
            }
        }
        if (isLive)
        {
            _ = StopLiveCaptureInternalAsync();
            return;
        }
        BroadcastState();
    }

    public void Stop()
    {
        _ = StopLiveCaptureInternalAsync();
        List<QueuedTrack> removed;
        lock (_sync)
        {
            removed = new List<QueuedTrack>(_queue);
            _queue.Clear();
            _stopRequested = true;
            _isPaused = false;
            _isWaveEnabled = false;
        }
        foreach (var track in removed)
            ReleaseTrackFile(track);
        BroadcastState();
    }

    public void ClearQueue()
    {
        List<QueuedTrack> removed;
        lock (_sync)
        {
            removed = new List<QueuedTrack>(_queue);
            _queue.Clear();
        }
        foreach (var track in removed)
            ReleaseTrackFile(track);
        BroadcastState();
    }

    public void RemoveTrack(string trackId)
    {
        List<QueuedTrack> removed = [];
        lock (_sync)
        {
            for (int i = _queue.Count - 1; i >= 0; i--)
            {
                if (_queue[i].TrackId == trackId)
                {
                    removed.Add(_queue[i]);
                    _queue.RemoveAt(i);
                }
            }
        }
        foreach (var track in removed)
            ReleaseTrackFile(track);
        BroadcastState();
    }

    private void RecordPlayedVideo(string? videoId)
    {
        if (string.IsNullOrWhiteSpace(videoId))
            return;
        lock (_sync)
        {
            if (_playedVideoIds.Add(videoId))
            {
                _playedOrder.Enqueue(videoId);
                while (_playedOrder.Count > MaxPlayedHistory)
                    _playedVideoIds.Remove(_playedOrder.Dequeue());
            }
        }
    }

    private async Task PlaybackLoopAsync(CancellationToken ct)
    {
        using var encoder = new StreamAudioEncoder();
        float[] frameBuf = new float[StreamAudioEncoder.FrameFloats];

        while (!ct.IsCancellationRequested)
        {
            QueuedTrack? next;
            bool shouldFetchWave = false;
            lock (_sync)
            {
                if (_liveCapture != null)
                {
                    next = null;
                }
                else if (_queue.Count > 0)
                {
                    next = _queue[0];
                    _queue.RemoveAt(0);
                    _current = next;
                    _positionSeconds = 0;
                    _isPaused = false;
                    _skipRequested = false;
                    _stopRequested = false;
                    if (!string.IsNullOrWhiteSpace(next.SeedVideoId))
                        _lastSeedVideoId = next.SeedVideoId;
                    _lastSeedTitle = next.Title;
                }
                else
                {
                    next = null;
                    _current = null;
                    _positionSeconds = 0;
                    _isPaused = false;
                    shouldFetchWave = _isWaveEnabled && !_stopRequested &&
                                      (!string.IsNullOrWhiteSpace(_lastSeedVideoId) || !string.IsNullOrWhiteSpace(_lastSeedTitle));
                }
            }

            if (next == null)
            {
                if (shouldFetchWave)
                {
                    bool queued = await TryQueueNextWaveTrackAsync(ct).ConfigureAwait(false);
                    if (queued)
                        continue;
                    // Avoid tight loop if Wave temporarily fails (e.g. offline).
                    try { await Task.Delay(3000, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }

                BroadcastState();
                try { await _signal.WaitAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            RecordPlayedVideo(next.SeedVideoId);

            try
            {
                // Lazy-resolve Wave track stream URL right before playing (URLs expire after a few hours).
                if (next.NeedsResolve)
                {
                    string? ytDlp = await EnsureYtDlpAsync(isHostRequester: true, ct).ConfigureAwait(false);
                    if (ytDlp != null)
                    {
                        var resolved = await ResolveWithYtDlpAsync(ytDlp, next.Source, ct).ConfigureAwait(false);
                        if (resolved == null)
                            continue;
                        next = next with
                        {
                            Source = resolved.Value.StreamUrl,
                            DurationSeconds = resolved.Value.DurationSeconds,
                            SeedVideoId = resolved.Value.VideoId ?? next.SeedVideoId,
                            NeedsResolve = false
                        };
                        lock (_sync)
                        {
                            if (_current?.TrackId == next.TrackId)
                                _current = next;
                        }
                    }
                }

                await StreamTrackAsync(next, encoder, frameBuf, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _onStatus($"Не удалось воспроизвести «{next.Title}»: {ex.Message}");
            }
            finally
            {
                ReleaseTrackFile(next);
            }
        }
    }

    private async Task<bool> TryQueueNextWaveTrackAsync(CancellationToken ct)
    {
        try
        {
            string? ytDlp = await EnsureYtDlpAsync(isHostRequester: true, ct).ConfigureAwait(false);
            if (ytDlp == null)
                return false;

            string? seedId;
            string? seedTitle;
            lock (_sync)
            {
                seedId = _lastSeedVideoId;
                seedTitle = _lastSeedTitle;
            }

            // If we started from a local file without a YouTube video ID, find a seed ID by title.
            if (string.IsNullOrWhiteSpace(seedId) && !string.IsNullOrWhiteSpace(seedTitle))
            {
                var found = await ResolveWithYtDlpAsync(ytDlp, $"ytsearch1:{seedTitle}", ct).ConfigureAwait(false);
                seedId = found?.VideoId;
                lock (_sync)
                    _lastSeedVideoId = seedId;
                RecordPlayedVideo(seedId);
            }

            if (string.IsNullOrWhiteSpace(seedId))
                return false;

            _onStatus("🌊 Волна подбирает похожие треки…");
            var candidates = await FetchYouTubeMixCandidatesAsync(ytDlp, seedId, ct).ConfigureAwait(false);
            var added = 0;
            lock (_sync)
            {
                foreach (var c in candidates)
                {
                    if (_playedVideoIds.Contains(c.VideoId))
                        continue;
                    if (_queue.Any(q => string.Equals(q.SeedVideoId, c.VideoId, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    if (c.DurationSeconds > 720) // skip multi-hour mixes/podcasts
                        continue;

                    _queue.Add(new QueuedTrack(
                        Guid.NewGuid().ToString("N")[..8],
                        c.Title,
                        "🌊 Волна",
                        c.WebUrl,
                        c.DurationSeconds,
                        c.WebUrl,
                        DeleteAfterPlay: false,
                        SeedVideoId: c.VideoId,
                        NeedsResolve: true));
                    added++;
                    if (added >= 3)
                        break;
                }
            }

            if (added > 0)
            {
                BroadcastState();
                return true;
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private async Task StreamTrackAsync(QueuedTrack track, StreamAudioEncoder encoder, float[] frameBuf, CancellationToken ct)
    {
        if (Uri.TryCreate(track.Source, UriKind.Absolute, out var sourceUri) &&
            (sourceUri.Scheme == Uri.UriSchemeHttp || sourceUri.Scheme == Uri.UriSchemeHttps))
        {
            if (!await IsSafeExternalMediaUriAsync(sourceUri, ct).ConfigureAwait(false))
                throw new InvalidOperationException("URL аудиопотока указывает на внутренний или недопустимый адрес.");
        }

        using var reader = new MediaFoundationReader(track.Source);
        double duration = reader.TotalTime.TotalSeconds;
        if (duration > 0)
        {
            lock (_sync)
            {
                if (_current?.TrackId == track.TrackId)
                    _current = _current with { DurationSeconds = duration };
            }
        }
        BroadcastState();

        ISampleProvider provider = reader.ToSampleProvider();
        if (provider.WaveFormat.SampleRate != StreamAudioEncoder.SampleRate)
            provider = new WdlResamplingSampleProvider(provider, StreamAudioEncoder.SampleRate);
        if (provider.WaveFormat.Channels == 1)
            provider = new MonoToStereoSampleProvider(provider);
        else if (provider.WaveFormat.Channels > 2)
        {
            var mux = new MultiplexingSampleProvider([provider], 2);
            mux.ConnectInputToOutput(0, 0);
            mux.ConnectInputToOutput(1, 1);
            provider = mux;
        }

        var clock = Stopwatch.StartNew();
        long sentFrames = 0;
        long lastBroadcastMs = 0;

        while (!ct.IsCancellationRequested)
        {
            bool shouldBreak;
            bool paused;
            lock (_sync)
            {
                shouldBreak = _skipRequested || _stopRequested;
                paused = _isPaused;
            }
            if (shouldBreak)
                break;

            if (paused)
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
                clock.Restart();
                sentFrames = 0;
                continue;
            }

            int totalRead = 0;
            while (totalRead < frameBuf.Length)
            {
                int n = provider.Read(frameBuf.AsSpan(totalRead, frameBuf.Length - totalRead));
                if (n <= 0)
                    break;
                totalRead += n;
            }

            if (totalRead == 0)
                break;
            if (totalRead < frameBuf.Length)
                Array.Clear(frameBuf, totalRead, frameBuf.Length - totalRead);

            byte[] opus = encoder.Encode(frameBuf);
            _server.PublishMusicOpusPacket(opus);
            sentFrames++;
            _positionSeconds = reader.CurrentTime.TotalSeconds;

            long targetMs = sentFrames * 20;
            long delayMs = targetMs - clock.ElapsedMilliseconds;
            if (delayMs > 1)
                await Task.Delay((int)delayMs, ct).ConfigureAwait(false);

            long nowMs = Environment.TickCount64;
            if (nowMs - lastBroadcastMs >= 1000)
            {
                lastBroadcastMs = nowMs;
                BroadcastState();
            }
        }
    }

    private void BroadcastState()
    {
        MusicStateInfo state;
        lock (_sync)
        {
            if (_liveCapture != null)
            {
                state = new MusicStateInfo(
                    IsPlaying: !_isPaused,
                    IsPaused: _isPaused,
                    CurrentTrack: new MusicTrackInfo("live", $"🎧 {_liveCaptureTitle ?? "Окно"}", _liveCaptureAddedBy ?? "Хост", 0),
                    PositionSeconds: 0,
                    Queue: [],
                    IsWaveEnabled: _isWaveEnabled,
                    IsLiveWindowCapture: true);
            }
            else
            {
                state = new MusicStateInfo(
                    IsPlaying: _current != null && !_isPaused,
                    IsPaused: _current != null && _isPaused,
                    CurrentTrack: _current == null ? null : new MusicTrackInfo(_current.TrackId, _current.Title, _current.AddedBy, _current.DurationSeconds, _current.DisplayUrl),
                    PositionSeconds: _positionSeconds,
                    Queue: _queue.Select(t => new MusicTrackInfo(t.TrackId, t.Title, t.AddedBy, t.DurationSeconds, t.DisplayUrl)).ToList(),
                    IsWaveEnabled: _isWaveEnabled,
                    IsLiveWindowCapture: false);
            }
        }
        _ = _server.BroadcastMusicStateAsync(state);
    }

    internal static bool TryExtractYandexMusicLink(string input)
    {
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri))
            return false;
        string host = uri.Host.ToLowerInvariant();
        return host.Contains("music.yandex.");
    }

    [GeneratedRegex(@"<meta[^>]+property=[""']og:title[""'][^>]+content=[""'](?<t>[^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex OgTitleRegex();

    [GeneratedRegex(@"<title>(?<t>[^<]+)</title>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTitleRegex();

    internal static string? CleanYandexTitle(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
            return null;
        string decoded = WebUtility.HtmlDecode(rawTitle).Trim();
        foreach (string suffix in new[] { "— Яндекс Музыка", "- Яндекс Музыка", "— Яндекс.Музыка", "| Яндекс Музыка", "— Yandex Music" })
        {
            int idx = decoded.IndexOf(suffix, StringComparison.OrdinalIgnoreCase);
            if (idx > 0)
                decoded = decoded[..idx].Trim();
        }
        return decoded.Length >= 2 ? decoded : null;
    }

    private static async Task<string?> TryResolveYandexTitleAsync(string url, CancellationToken ct)
    {
        try
        {
            string html = await SharedHttp.GetStringAsync(url, ct).ConfigureAwait(false);
            var og = OgTitleRegex().Match(html);
            if (og.Success && CleanYandexTitle(og.Groups["t"].Value) is { } cleanedOg)
                return cleanedOg;
            var title = HtmlTitleRegex().Match(html);
            if (title.Success && CleanYandexTitle(title.Groups["t"].Value) is { } cleanedTitle)
                return cleanedTitle;
        }
        catch { }
        return null;
    }

    internal static async Task<bool> IsSafeExternalMediaUriAsync(Uri uri, CancellationToken ct)
    {
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return false;

        string host = uri.Host;
        if (string.IsNullOrWhiteSpace(host) ||
            host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var parsedIp))
        {
            addresses = [parsedIp];
        }
        else
        {
            try
            {
                addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            }
            catch
            {
                return false;
            }
        }

        if (addresses.Length == 0)
            return false;

        foreach (var rawAddr in addresses)
        {
            var addr = rawAddr.IsIPv4MappedToIPv6 ? rawAddr.MapToIPv4() : rawAddr;
            if (IsBlockedIpAddress(addr))
                return false;
        }
        return true;
    }

    internal static bool IsBlockedIpAddress(IPAddress addr)
    {
        if (addr.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = addr.GetAddressBytes();
            if (b[0] == 0) return true;                                // 0.0.0.0/8
            if (b[0] == 10) return true;                               // 10.0.0.0/8
            if (b[0] == 26) return true;                               // 26.0.0.0/8 (Radmin VPN)
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true; // 100.64.0.0/10 (CGNAT / Tailscale)
            if (b[0] == 127) return true;                              // 127.0.0.0/8
            if (b[0] == 169 && b[1] == 254) return true;               // 169.254.0.0/16
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;  // 172.16.0.0/12
            if (b[0] == 192 && b[1] == 168) return true;               // 192.168.0.0/16
            if (b[0] >= 224) return true;                              // 224.0.0.0/4 multicast & reserved
            return false;
        }

        if (addr.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IsLoopback(addr) || addr.Equals(IPAddress.IPv6Any))
                return true;
            if (addr.IsIPv6LinkLocal || addr.IsIPv6SiteLocal || addr.IsIPv6Multicast)
                return true;
            byte[] b = addr.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) // fc00::/7 unique local
                return true;
            return false;
        }

        return true;
    }

    private async Task<string?> EnsureYtDlpAsync(bool isHostRequester, CancellationToken ct)
    {
        string appDataTool = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "LanVoice", "tools", "yt-dlp.exe");
        if (File.Exists(appDataTool))
            return appDataTool;

        string localTool = Path.Combine(AppContext.BaseDirectory, "yt-dlp.exe");
        if (File.Exists(localTool))
            return localTool;

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator))
            {
                string candidate = Path.Combine(dir.Trim(), "yt-dlp.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        await YtDlpDownloadLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(appDataTool))
                return appDataTool;

            if (!isHostRequester && ConfirmYtDlpDownload?.Invoke() != true)
            {
                _onStatus("Гость запросил трек, но скачивание yt-dlp.exe требует подтверждения хоста.");
                return null;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(appDataTool)!);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("LanVoice/5.2");

            string sumsText = await http.GetStringAsync(
                "https://github.com/yt-dlp/yt-dlp/releases/latest/download/SHA2-256SUMS", ct).ConfigureAwait(false);
            string? expectedSha256 = ParseYtDlpSha256(sumsText, "yt-dlp.exe");
            if (string.IsNullOrWhiteSpace(expectedSha256))
                return null;

            string part = appDataTool + ".part";
            try
            {
                using var resp = await http.GetAsync(
                    "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe",
                    HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    await src.CopyToAsync(dst, ct).ConfigureAwait(false);

                string actualSha256;
                await using (var checkStream = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
                {
                    byte[] hash = await SHA256.HashDataAsync(checkStream, ct).ConfigureAwait(false);
                    actualSha256 = Convert.ToHexString(hash);
                }

                if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(part); } catch { }
                    _onStatus("Контрольная сумма yt-dlp.exe не совпала — загрузка отменена.");
                    return null;
                }

                File.Move(part, appDataTool, overwrite: true);
                return appDataTool;
            }
            catch
            {
                try { File.Delete(part); } catch { }
                return null;
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            YtDlpDownloadLock.Release();
        }
    }

    internal static string? ParseYtDlpSha256(string sha256SumsText, string fileName)
    {
        foreach (string line in sha256SumsText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 &&
                parts[0].Length == 64 &&
                string.Equals(parts[1].TrimStart('*'), fileName, StringComparison.OrdinalIgnoreCase))
            {
                return parts[0];
            }
        }
        return null;
    }

    private static async Task<string?> RunYtDlpAsync(string ytDlpPath, IReadOnlyList<string> args, string target, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ytDlpPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(target);

        using var proc = Process.Start(psi);
        if (proc == null)
            return null;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(YtDlpTimeout);
        try
        {
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return proc.ExitCode == 0 ? stdoutTask.Result : null;
        }
        catch
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
            if (ct.IsCancellationRequested)
                throw;
            return null;
        }
    }

    private static async Task<(string Title, string StreamUrl, double DurationSeconds, string? VideoId, string? WebUrl)?> ResolveWithYtDlpAsync(string ytDlpPath, string target, CancellationToken ct)
    {
        string? output = await RunYtDlpAsync(ytDlpPath,
            [
                "--no-playlist",
                "-f", "bestaudio[ext=m4a]/bestaudio[ext=mp3]/bestaudio",
                "--print", "%(title)s",
                "--print", "%(duration)s",
                "--print", "%(id)s",
                "--print", "%(webpage_url)s",
                "--print", "%(url)s"
            ],
            target, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(output))
            return null;

        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 5)
            return null;

        string title = lines[0].Trim();
        double.TryParse(lines[1].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double duration);
        string videoId = lines[2].Trim();
        string webUrl = lines[3].Trim();
        string streamUrl = lines[4].Trim();
        if (!Uri.TryCreate(streamUrl, UriKind.Absolute, out _))
            return null;

        return (string.IsNullOrWhiteSpace(title) ? "Трек" : title, streamUrl, duration, string.IsNullOrWhiteSpace(videoId) ? null : videoId, webUrl);
    }

    private static async Task<List<(string VideoId, string Title, double DurationSeconds, string WebUrl)>> FetchYouTubeMixCandidatesAsync(
        string ytDlpPath, string seedVideoId, CancellationToken ct)
    {
        var results = new List<(string VideoId, string Title, double DurationSeconds, string WebUrl)>();
        string mixUrl = $"https://www.youtube.com/watch?v={seedVideoId}&list=RD{seedVideoId}";

        string? output = await RunYtDlpAsync(ytDlpPath,
            [
                "--flat-playlist",
                "--playlist-items", "2:12",
                "--print", "%(id)s\t%(duration)s\t%(title)s"
            ],
            mixUrl, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(output))
            return results;

        foreach (string line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\t', 3);
            if (parts.Length < 3)
                continue;
            string id = parts[0].Trim();
            if (string.IsNullOrWhiteSpace(id) || id == "NA")
                continue;
            double.TryParse(parts[1].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double dur);
            string title = parts[2].Trim();
            if (string.IsNullOrWhiteSpace(title))
                continue;
            results.Add((id, title, dur, $"https://www.youtube.com/watch?v={id}"));
        }
        return results;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _server.MusicCommandReceived -= OnMusicCommand;
        _server.MusicFileUploaded -= OnMusicFileUploaded;
        await StopLiveCaptureInternalAsync().ConfigureAwait(false);
        _cts.Cancel();
        try { await _workerTask.ConfigureAwait(false); }
        catch { }

        List<QueuedTrack> remaining;
        lock (_sync)
        {
            remaining = new List<QueuedTrack>(_queue);
            _queue.Clear();
        }
        foreach (var track in remaining)
            ReleaseTrackFile(track);

        _cts.Dispose();
        _signal.Dispose();
        _resolveLock.Dispose();
    }
}
