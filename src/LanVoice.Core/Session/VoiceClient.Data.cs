using System.Net;
using System.Net.Sockets;
using LanVoice.Core.Protocol;

namespace LanVoice.Core.Session;

/// <summary>An active screen-sharing session of the local participant.</summary>
public interface IScreenShareSession : IAsyncDisposable
{
    bool IsActive { get; }

    /// <summary>True when no picture is waiting to be sent (lets the capturer skip encoding while the network is busy).</summary>
    bool IsReadyForVideo { get; }

    /// <summary>Completes when the share ends (stopped locally, by the host, or on disconnect).</summary>
    Task Completion { get; }

    /// <summary>Queues a JPEG picture; a newer picture replaces one that has not been sent yet.</summary>
    bool TrySendVideo(byte[] jpeg);

    /// <summary>Queues an H.264 Annex-B access unit.</summary>
    bool TrySendH264(bool isKeyframe, ReadOnlySpan<byte> annexBAu);

    /// <summary>Queues an Opus packet (48 kHz stereo, 20 ms). Audio is sent before pending video.</summary>
    bool TrySendAudio(byte[] opusPacket);
}

public sealed partial class VoiceClient
{
    private static readonly TimeSpan DataConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DataIdleTimeout = TimeSpan.FromSeconds(30);
    private long _lastTypingSentMs = -10_000;

    // ---------------- Chat ----------------

    public Task SendChatAsync(string text, long? replyToId = null)
    {
        EnsureConnectedForChat();
        if (string.IsNullOrWhiteSpace(text))
            return Task.CompletedTask;

        Interlocked.Exchange(ref _lastTypingSentMs, -10_000);
        return SendControlAsync(ControlMessage.CreateChatSend(text, replyToId), CancellationToken.None);
    }

    public Task EditChatAsync(long messageId, string text)
    {
        EnsureConnectedForChat();
        return SendControlAsync(ControlMessage.CreateChatEdit(messageId, text), CancellationToken.None);
    }

    public Task DeleteChatAsync(long messageId)
    {
        EnsureConnectedForChat();
        return SendControlAsync(ControlMessage.CreateChatDelete(messageId), CancellationToken.None);
    }

    public Task ToggleReactionAsync(long messageId, string emoji)
    {
        EnsureConnectedForChat();
        return SendControlAsync(ControlMessage.CreateChatReact(messageId, emoji), CancellationToken.None);
    }

    public Task TogglePinAsync(long messageId)
    {
        EnsureConnectedForChat();
        return SendControlAsync(ControlMessage.CreateChatPin(messageId), CancellationToken.None);
    }

    public Task SendSoundboardClipAsync(SoundboardClipPacket clip)
    {
        EnsureConnectedForChat();
        return SendControlAsync(ControlMessage.CreateSoundboardPlay(clip), CancellationToken.None);
    }

    public Task SendMusicCommandAsync(string action, string? target = null)
    {
        EnsureConnectedForChat();
        return SendControlAsync(ControlMessage.CreateMusicCommand(action, target), CancellationToken.None);
    }

    /// <summary>Call on every keystroke in the message box; sends at most one notice per 3 seconds.</summary>
    public Task NotifyTypingAsync()
    {
        if (!_isConnected)
            return Task.CompletedTask;

        long now = _clock.ElapsedMilliseconds;
        long last = Interlocked.Read(ref _lastTypingSentMs);
        if (now - last < 3000 || Interlocked.CompareExchange(ref _lastTypingSentMs, now, last) != last)
            return Task.CompletedTask;

        return SendControlAsync(ControlMessage.CreateTyping(), CancellationToken.None);
    }

    private void EnsureConnectedForChat()
    {
        if (!_isConnected)
            throw new InvalidOperationException("Нет подключения к комнате.");
    }

    // ---------------- Files ----------------

    public async Task UploadFileAsync(string path, string? text, IProgress<double>? progress, CancellationToken ct,
        bool isSticker = false, long? replyToId = null)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            throw new FileNotFoundException("Файл не найден.", path);
        if (info.Length > RoomServer.MaxFileBytes)
            throw new InvalidOperationException("Файл слишком большой (максимум 2 ГБ).");

        long total = Math.Max(1, info.Length);
        var byteProgress = progress == null ? null : new Progress<long>(done => progress.Report((double)done / total));

        if (_localBridge is { } bridge)
        {
            await bridge.UploadLocalFileAsync(path, text, byteProgress, ct, isSticker, replyToId).ConfigureAwait(false);
            progress?.Report(1);
            return;
        }

        var hello = ControlMessage.CreateDataHello(
            DataPurpose.Upload, LocalPeerId, _sessionToken,
            fileName: info.Name, fileSize: info.Length, text: text, isSticker: isSticker, replyToId: replyToId);

        var (tcp, stream, _) = await OpenDataConnectionAsync(hello, ct).ConfigureAwait(false);
        using var _tcpScope = tcp;
        await using var _streamScope = stream;

        await using (var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true))
        {
            await RoomServer.CopyExactAsync(src, stream, info.Length, byteProgress, ct, DataIdleTimeout).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);

        using var replyTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        replyTimeout.CancelAfter(TimeSpan.FromSeconds(60));
        var reply = await ControlFraming.ReadAsync(stream, replyTimeout.Token).ConfigureAwait(false);
        if (reply?.Type == ControlMessageType.DataRejected)
            throw new InvalidOperationException(reply.Reason ?? "Хост отклонил файл.");
        if (reply?.Type != ControlMessageType.UploadComplete)
            throw new IOException("Хост не подтвердил получение файла.");

        progress?.Report(1);
    }

    public async Task DownloadFileAsync(string fileId, string destinationPath, IProgress<double>? progress, CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string partPath = destinationPath + ".part";
        try
        {
            if (_localBridge is { } bridge)
            {
                await using var src = bridge.OpenLocalFile(fileId, out long size);
                var byteProgress = progress == null ? null : new Progress<long>(done => progress.Report((double)done / Math.Max(1, size)));
                await using (var dst = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    await RoomServer.CopyExactAsync(src, dst, size, byteProgress, ct, idleTimeout: null).ConfigureAwait(false);
                }
            }
            else
            {
                var hello = ControlMessage.CreateDataHello(DataPurpose.Download, LocalPeerId, _sessionToken, fileId: fileId);
                var (tcp, stream, accepted) = await OpenDataConnectionAsync(hello, ct).ConfigureAwait(false);
                using var _tcpScope = tcp;
                await using var _streamScope = stream;
                if (accepted.FileSize is not long size || size < 0)
                    throw new InvalidDataException("Хост не сообщил размер файла.");

                var byteProgress = progress == null ? null : new Progress<long>(done => progress.Report((double)done / Math.Max(1, size)));
                await using (var dst = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    await RoomServer.CopyExactAsync(stream, dst, size, byteProgress, ct, DataIdleTimeout).ConfigureAwait(false);
                }
            }

            File.Move(partPath, destinationPath, overwrite: true);
            progress?.Report(1);
        }
        catch
        {
            try { File.Delete(partPath); } catch { }
            throw;
        }
    }

    /// <summary>Downloads the latest LanVoice.exe directly from the connected remote host PC.</summary>
    public async Task<string?> DownloadAppUpdateAsync(string destinationPath, IProgress<double>? progress, CancellationToken ct)
    {
        if (_localBridge != null)
            throw new InvalidOperationException("Вы сами являетесь хостом комнаты.");

        string? dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string partPath = destinationPath + ".part";
        try
        {
            var hello = ControlMessage.CreateDataHello(DataPurpose.AppUpdate, LocalPeerId, _sessionToken);
            var (tcp, stream, accepted) = await OpenDataConnectionAsync(hello, ct).ConfigureAwait(false);
            using var _tcpScope = tcp;
            await using var _streamScope = stream;
            if (accepted.FileSize is not long size || size <= 0)
                throw new InvalidDataException("Хост не сообщил размер файла обновления.");

            var byteProgress = progress == null ? null : new Progress<long>(done => progress.Report((double)done / Math.Max(1, size)));
            await using (var dst = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await RoomServer.CopyExactAsync(stream, dst, size, byteProgress, ct, DataIdleTimeout).ConfigureAwait(false);
            }

            File.Move(partPath, destinationPath, overwrite: true);
            progress?.Report(1);
            return accepted.AppVersion;
        }
        catch
        {
            try { File.Delete(partPath); } catch { }
            throw;
        }
    }

    /// <summary>Subscribes to the room's shared stereo Opus music stream until cancelled or disconnected.</summary>
    public async Task SubscribeMusicAsync(Action<byte[]> onOpusPacket, CancellationToken ct)
    {
        if (_localBridge is { } bridge)
        {
            using var sub = bridge.SubscribeLocalMusic(onOpusPacket);
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = ct.Register(() => tcs.TrySetResult());
            await tcs.Task.ConfigureAwait(false);
            return;
        }

        var hello = ControlMessage.CreateDataHello(DataPurpose.MusicSubscribe, LocalPeerId, _sessionToken);
        var (tcp, stream, _) = await OpenDataConnectionAsync(hello, ct).ConfigureAwait(false);
        using var _tcpScope = tcp;
        await using var _streamScope = stream;
        using var reg2 = ct.Register(() => { try { tcp.Dispose(); } catch { } });

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await BinaryFraming.ReadFrameAsync(stream, ct).ConfigureAwait(false);
                if (frame == null)
                    break;
                if (frame.Length > 1 && frame[0] == (byte)MediaFrameKind.Audio)
                    onOpusPacket(frame.AsSpan(1).ToArray());
            }
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is IOException or ObjectDisposedException or SocketException)
        {
            throw new OperationCanceledException(ct);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Uploads a local audio file to the room host's shared music queue.</summary>
    public async Task UploadMusicFileAsync(string path, IProgress<double>? progress, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            throw new FileNotFoundException("Аудиофайл не найден.", path);
        if (info.Length > 50L * 1024 * 1024)
            throw new InvalidOperationException("Аудиофайл слишком большой (максимум 50 МБ).");

        var hello = ControlMessage.CreateDataHello(DataPurpose.MusicUpload, LocalPeerId, _sessionToken, fileName: info.Name, fileSize: info.Length);
        var (tcp, stream, _) = await OpenDataConnectionAsync(hello, ct).ConfigureAwait(false);
        using var _tcpScope = tcp;
        await using var _streamScope = stream;

        long total = Math.Max(1, info.Length);
        var byteProgress = progress == null ? null : new Progress<long>(done => progress.Report((double)done / total));
        await using (var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true))
        {
            await RoomServer.CopyExactAsync(src, stream, info.Length, byteProgress, ct, DataIdleTimeout).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);

        using var replyTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        replyTimeout.CancelAfter(TimeSpan.FromSeconds(30));
        var reply = await ControlFraming.ReadAsync(stream, replyTimeout.Token).ConfigureAwait(false);
        if (reply?.Type == ControlMessageType.DataRejected)
            throw new InvalidOperationException(reply.Reason ?? "Хост отклонил аудиофайл.");
        if (reply?.Type != ControlMessageType.UploadComplete)
            throw new IOException("Хост не подтвердил загрузку трека.");
        progress?.Report(1);
    }

    /// <summary>Pre-join check: asks a host PC for its latest available LanVoice release version without joining the room.</summary>
    public static async Task<(string Version, long FileSize, string? Sha256)?> ProbeHostUpdateAsync(
        IPAddress bindAddress, IPAddress hostAddress, int port, string? password, CancellationToken ct)
    {
        using var tcp = BindTcpClient(bindAddress);
        tcp.NoDelay = true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));

        await tcp.ConnectAsync(hostAddress, port, timeout.Token).ConfigureAwait(false);
        await using var rawStream = tcp.GetStream();
        await using var secureStream = await SecureTransport.HandshakeClientAsync(rawStream, password, timeout.Token).ConfigureAwait(false);

        var hello = ControlMessage.CreateDataHello(DataPurpose.AppUpdateCheck, peerId: 0, sessionToken: 0);
        await ControlFraming.WriteAsync(secureStream, hello, timeout.Token).ConfigureAwait(false);
        var reply = await ControlFraming.ReadAsync(secureStream, timeout.Token).ConfigureAwait(false);
        if (reply?.Type == ControlMessageType.DataAccepted && !string.IsNullOrWhiteSpace(reply.AppVersion) && reply.FileSize is long sz && sz > 0)
            return (reply.AppVersion, sz, reply.AppUpdateSha256);
        return null;
    }

    /// <summary>Pre-join download: downloads LanVoice.exe directly from a host PC using the room password.</summary>
    public static async Task<string?> DownloadHostUpdateDirectAsync(
        IPAddress bindAddress, IPAddress hostAddress, int port, string? password,
        string destinationPath, IProgress<double>? progress, CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string partPath = destinationPath + ".part";
        try
        {
            using var tcp = BindTcpClient(bindAddress);
            tcp.NoDelay = true;
            RoomServer.ConfigureTcpKeepAlive(tcp);
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectTimeout.CancelAfter(DataConnectTimeout);

            await tcp.ConnectAsync(hostAddress, port, connectTimeout.Token).ConfigureAwait(false);
            await using var rawStream = tcp.GetStream();
            await using var secureStream = await SecureTransport.HandshakeClientAsync(rawStream, password, connectTimeout.Token).ConfigureAwait(false);

            var hello = ControlMessage.CreateDataHello(DataPurpose.AppUpdate, peerId: 0, sessionToken: 0);
            await ControlFraming.WriteAsync(secureStream, hello, connectTimeout.Token).ConfigureAwait(false);
            var accepted = await ControlFraming.ReadAsync(secureStream, connectTimeout.Token).ConfigureAwait(false);
            if (accepted == null)
                throw new IOException("Хост закрыл соединение.");
            if (accepted.Type == ControlMessageType.DataRejected)
                throw new InvalidOperationException(accepted.Reason ?? "Хост отклонил загрузку обновления.");
            if (accepted.Type != ControlMessageType.DataAccepted || accepted.FileSize is not long size || size <= 0)
                throw new InvalidDataException("Хост не сообщил размер файла обновления.");

            var byteProgress = progress == null ? null : new Progress<long>(done => progress.Report((double)done / Math.Max(1, size)));
            await using (var dst = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await RoomServer.CopyExactAsync(secureStream, dst, size, byteProgress, ct, DataIdleTimeout).ConfigureAwait(false);
            }

            File.Move(partPath, destinationPath, overwrite: true);
            progress?.Report(1);
            return accepted.AppVersion;
        }
        catch
        {
            try { File.Delete(partPath); } catch { }
            throw;
        }
    }

    // ---------------- Screen sharing ----------------

    public async Task<IScreenShareSession> StartScreenShareAsync(CancellationToken ct)
    {
        if (_localBridge is { } bridge)
            return new LocalScreenShare(bridge.StartLocalStream());

        var hello = ControlMessage.CreateDataHello(DataPurpose.StreamPublish, LocalPeerId, _sessionToken);
        var (tcp, stream, _) = await OpenDataConnectionAsync(hello, ct).ConfigureAwait(false);
        return new RemoteScreenShare(tcp, stream);
    }

    /// <summary>
    /// Receives another participant's stream until it ends or <paramref name="ct"/> is cancelled.
    /// <paramref name="onVideo"/> gets JPEG pictures, <paramref name="onAudio"/> gets Opus packets (48 kHz stereo).
    /// Callbacks run on a background thread.
    /// </summary>
    public Task WatchStreamAsync(ushort publisherPeerId, Action<byte[]> onVideo, Action<byte[]>? onAudio, CancellationToken ct) =>
        WatchStreamAsync(publisherPeerId, onVideo, onAudio, onH264: null, ct);

    public async Task WatchStreamAsync(
        ushort publisherPeerId,
        Action<byte[]> onVideo,
        Action<byte[]>? onAudio,
        Action<bool, byte[]>? onH264,
        CancellationToken ct)
    {
        void Dispatch(byte[] frame)
        {
            if (!MediaFrame.TryGetKind(frame, out var kind))
                return;
            if (kind == MediaFrameKind.Video)
            {
                onVideo(frame.AsSpan(1).ToArray());
            }
            else if (kind == MediaFrameKind.VideoH264)
            {
                if (MediaFrame.TryUnwrapH264Payload(frame.AsSpan(1), out bool isKey, out var au))
                    onH264?.Invoke(isKey, au.ToArray());
            }
            else
            {
                onAudio?.Invoke(frame.AsSpan(1).ToArray());
            }
        }

        if (_localBridge is { } bridge)
        {
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = bridge.SubscribeLocalStream(publisherPeerId, Dispatch, () => ended.TrySetResult());
            using var reg = ct.Register(() => ended.TrySetCanceled(ct));
            await ended.Task.ConfigureAwait(false);
            return;
        }

        var hello = ControlMessage.CreateDataHello(DataPurpose.StreamSubscribe, LocalPeerId, _sessionToken, targetPeerId: publisherPeerId);
        var (tcp, stream, _) = await OpenDataConnectionAsync(hello, ct).ConfigureAwait(false);
        using var _tcpScope = tcp;
        await using var _streamScope = stream;
        using var reg2 = ct.Register(() => { try { tcp.Dispose(); } catch { } });

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await BinaryFraming.ReadFrameAsync(stream, ct).ConfigureAwait(false);
                if (frame == null)
                    break;
                Dispatch(frame);
            }
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is IOException or ObjectDisposedException or SocketException)
        {
            throw new OperationCanceledException(ct);
        }
        catch (IOException)
        {
            // Connection dropped: treat as end of stream.
        }

        ct.ThrowIfCancellationRequested();
    }

    private async Task<(TcpClient Tcp, EncryptedRecordStream Stream, ControlMessage Accepted)> OpenDataConnectionAsync(ControlMessage hello, CancellationToken ct)
    {
        if (!_isConnected || _dataBindAddress == null || _dataHostAddress == null)
            throw new InvalidOperationException("Нет подключения к комнате.");

        var tcp = BindTcpClient(_dataBindAddress);
        tcp.NoDelay = true;
        RoomServer.ConfigureTcpKeepAlive(tcp);
        EncryptedRecordStream? secureStream = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(DataConnectTimeout);

            await tcp.ConnectAsync(_dataHostAddress, _dataPort, timeout.Token).ConfigureAwait(false);
            var rawStream = tcp.GetStream();
            secureStream = await SecureTransport.HandshakeClientAsync(rawStream, _roomPassword, timeout.Token).ConfigureAwait(false);

            await ControlFraming.WriteAsync(secureStream, hello, timeout.Token).ConfigureAwait(false);
            var reply = await ControlFraming.ReadAsync(secureStream, timeout.Token).ConfigureAwait(false);

            if (reply == null)
                throw new IOException("Хост закрыл соединение.");
            if (reply.Type == ControlMessageType.DataRejected || reply.Type == ControlMessageType.JoinRejected)
                throw new InvalidOperationException(reply.Reason ?? "Хост отклонил запрос.");
            if (reply.Type != ControlMessageType.DataAccepted)
                throw new InvalidDataException("Некорректный ответ хоста.");

            return (tcp, secureStream, reply);
        }
        catch
        {
            secureStream?.Dispose();
            tcp.Dispose();
            throw;
        }
    }

    private sealed class LocalScreenShare : IScreenShareSession
    {
        private readonly ILocalStreamPublisher _publisher;
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LocalScreenShare(ILocalStreamPublisher publisher) => _publisher = publisher;

        public bool IsActive => _publisher.IsActive;
        public bool IsReadyForVideo => _publisher.IsActive;
        public Task Completion => _completion.Task;

        public bool TrySendVideo(byte[] jpeg) => Publish(MediaFrameKind.Video, jpeg);
        public bool TrySendH264(bool isKeyframe, ReadOnlySpan<byte> annexBAu)
        {
            if (!_publisher.IsActive)
            {
                _completion.TrySetResult();
                return false;
            }
            if (annexBAu.IsEmpty)
                return false;
            _publisher.PublishFrame(MediaFrame.WrapH264(isKeyframe, annexBAu));
            return true;
        }
        public bool TrySendAudio(byte[] opusPacket) => Publish(MediaFrameKind.Audio, opusPacket);

        private bool Publish(MediaFrameKind kind, byte[] payload)
        {
            if (!_publisher.IsActive)
            {
                _completion.TrySetResult();
                return false;
            }
            if (payload.Length == 0)
                return false;
            _publisher.PublishFrame(MediaFrame.Wrap(kind, payload));
            return true;
        }

        public ValueTask DisposeAsync()
        {
            _publisher.Dispose();
            _completion.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RemoteScreenShare : IScreenShareSession
    {
        private readonly TcpClient _tcp;
        private readonly Stream _stream;
        private readonly CancellationTokenSource _cts = new();
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly MediaQueue _queue = new(maxAudioPackets: 50);

        public RemoteScreenShare(TcpClient tcp, Stream stream)
        {
            _tcp = tcp;
            _stream = stream;

            // The host never sends anything after DataAccepted: a completed read means it closed the share.
            _ = Task.Run(async () =>
            {
                try { await _stream.ReadAsync(new byte[1], _cts.Token).ConfigureAwait(false); }
                catch { }
                End();
            });

            _ = Task.Run(WriterLoopAsync);
        }

        public bool IsActive => !_completion.Task.IsCompleted;
        public bool IsReadyForVideo => IsActive && !_queue.HasPendingVideo;
        public Task Completion => _completion.Task;

        public bool TrySendVideo(byte[] jpeg) => IsActive && jpeg.Length > 0 && _queue.Push(MediaFrame.Wrap(MediaFrameKind.Video, jpeg));
        public bool TrySendH264(bool isKeyframe, ReadOnlySpan<byte> annexBAu) =>
            IsActive && !annexBAu.IsEmpty && _queue.Push(MediaFrame.WrapH264(isKeyframe, annexBAu));
        public bool TrySendAudio(byte[] opusPacket) => IsActive && opusPacket.Length > 0 && _queue.Push(MediaFrame.Wrap(MediaFrameKind.Audio, opusPacket));

        private async Task WriterLoopAsync()
        {
            try
            {
                await foreach (var frame in _queue.ReadAllAsync(_cts.Token).ConfigureAwait(false))
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(20));
                    await BinaryFraming.WriteFrameAsync(_stream, frame, timeout.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                // Network failure or cancellation: the share is over.
            }
            finally
            {
                End();
                _queue.Dispose();
                try { _cts.Dispose(); } catch { }
            }
        }

        private void End()
        {
            if (_completion.TrySetResult())
            {
                _queue.Complete();
                try { _cts.Cancel(); } catch (ObjectDisposedException) { }
                try { _stream.Dispose(); } catch { }
                try { _tcp.Dispose(); } catch { }
            }
        }

        public ValueTask DisposeAsync()
        {
            End();
            return ValueTask.CompletedTask;
        }
    }
}
