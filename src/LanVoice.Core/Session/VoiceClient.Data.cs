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
            End();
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
