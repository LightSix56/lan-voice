using System.Net;
using System.Net.Sockets;
using LanVoice.Core.Protocol;

namespace LanVoice.Core.Session;

/// <summary>An active screen-sharing session of the local participant.</summary>
public interface IScreenShareSession : IAsyncDisposable
{
    bool IsActive { get; }

    /// <summary>True when a frame can be sent right now (lets the capturer skip encoding while the network is busy).</summary>
    bool IsReadyForFrame { get; }

    /// <summary>Completes when the share ends (stopped locally, by the host, or on disconnect).</summary>
    Task Completion { get; }

    /// <summary>Sends a JPEG frame. Returns false if the frame was dropped because the previous one is still in flight.</summary>
    bool TrySendFrame(byte[] jpegFrame);
}

public sealed partial class VoiceClient
{
    private static readonly TimeSpan DataConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DataIdleTimeout = TimeSpan.FromSeconds(30);

    public Task SendChatAsync(string text)
    {
        if (!_isConnected)
            throw new InvalidOperationException("Нет подключения к комнате.");
        if (string.IsNullOrWhiteSpace(text))
            return Task.CompletedTask;

        return SendControlAsync(ControlMessage.CreateChatSend(text), CancellationToken.None);
    }

    public async Task UploadFileAsync(string path, string? text, IProgress<double>? progress, CancellationToken ct)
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
            await bridge.UploadLocalFileAsync(path, text, byteProgress, ct).ConfigureAwait(false);
            progress?.Report(1);
            return;
        }

        var hello = ControlMessage.CreateDataHello(
            DataPurpose.Upload, LocalPeerId, _sessionToken,
            fileName: info.Name, fileSize: info.Length, text: text);

        var (tcp, _) = await OpenDataConnectionAsync(hello, ct).ConfigureAwait(false);
        using var _tcpScope = tcp;
        var stream = tcp.GetStream();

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
                var (tcp, accepted) = await OpenDataConnectionAsync(hello, ct).ConfigureAwait(false);
                using var _tcpScope = tcp;
                if (accepted.FileSize is not long size || size < 0)
                    throw new InvalidDataException("Хост не сообщил размер файла.");

                var byteProgress = progress == null ? null : new Progress<long>(done => progress.Report((double)done / Math.Max(1, size)));
                var stream = tcp.GetStream();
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

    public async Task<IScreenShareSession> StartScreenShareAsync(CancellationToken ct)
    {
        if (_localBridge is { } bridge)
            return new LocalScreenShare(bridge.StartLocalStream());

        var hello = ControlMessage.CreateDataHello(DataPurpose.StreamPublish, LocalPeerId, _sessionToken);
        var (tcp, _) = await OpenDataConnectionAsync(hello, ct).ConfigureAwait(false);
        return new RemoteScreenShare(tcp);
    }

    /// <summary>Receives frames of another participant's stream until it ends or <paramref name="ct"/> is cancelled.</summary>
    public async Task WatchStreamAsync(ushort publisherPeerId, Action<byte[]> onFrame, CancellationToken ct)
    {
        if (_localBridge is { } bridge)
        {
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = bridge.SubscribeLocalStream(publisherPeerId, onFrame, () => ended.TrySetResult());
            using var reg = ct.Register(() => ended.TrySetCanceled(ct));
            await ended.Task.ConfigureAwait(false);
            return;
        }

        var hello = ControlMessage.CreateDataHello(DataPurpose.StreamSubscribe, LocalPeerId, _sessionToken, targetPeerId: publisherPeerId);
        var (tcp, _) = await OpenDataConnectionAsync(hello, ct).ConfigureAwait(false);
        using var _tcpScope = tcp;
        var stream = tcp.GetStream();
        using var reg2 = ct.Register(() => { try { tcp.Dispose(); } catch { } });

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await BinaryFraming.ReadFrameAsync(stream, ct).ConfigureAwait(false);
                if (frame == null)
                    break;
                onFrame(frame);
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

    private async Task<(TcpClient Tcp, ControlMessage Accepted)> OpenDataConnectionAsync(ControlMessage hello, CancellationToken ct)
    {
        if (!_isConnected || _dataBindAddress == null || _dataHostAddress == null)
            throw new InvalidOperationException("Нет подключения к комнате.");

        var tcp = new TcpClient(new IPEndPoint(_dataBindAddress, 0)) { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(DataConnectTimeout);

            await tcp.ConnectAsync(_dataHostAddress, _dataPort, timeout.Token).ConfigureAwait(false);
            var stream = tcp.GetStream();
            await ControlFraming.WriteAsync(stream, hello, timeout.Token).ConfigureAwait(false);
            var reply = await ControlFraming.ReadAsync(stream, timeout.Token).ConfigureAwait(false);

            if (reply == null)
                throw new IOException("Хост закрыл соединение.");
            if (reply.Type == ControlMessageType.DataRejected || reply.Type == ControlMessageType.JoinRejected)
                throw new InvalidOperationException(reply.Reason ?? "Хост отклонил запрос.");
            if (reply.Type != ControlMessageType.DataAccepted)
                throw new InvalidDataException("Некорректный ответ хоста.");

            return (tcp, reply);
        }
        catch
        {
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
        public bool IsReadyForFrame => _publisher.IsActive;
        public Task Completion => _completion.Task;

        public bool TrySendFrame(byte[] jpegFrame)
        {
            if (!_publisher.IsActive)
            {
                _completion.TrySetResult();
                return false;
            }
            _publisher.PublishFrame(jpegFrame);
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
        private readonly NetworkStream _stream;
        private readonly CancellationTokenSource _cts = new();
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _sending;

        public RemoteScreenShare(TcpClient tcp)
        {
            _tcp = tcp;
            _stream = tcp.GetStream();

            // The host never sends anything after DataAccepted: a completed read means it closed the share.
            _ = Task.Run(async () =>
            {
                try { await _stream.ReadAsync(new byte[1], _cts.Token).ConfigureAwait(false); }
                catch { }
                End();
            });
        }

        public bool IsActive => !_completion.Task.IsCompleted;
        public bool IsReadyForFrame => IsActive && Volatile.Read(ref _sending) == 0;
        public Task Completion => _completion.Task;

        public bool TrySendFrame(byte[] jpegFrame)
        {
            if (!IsActive || Interlocked.CompareExchange(ref _sending, 1, 0) != 0)
                return false;

            _ = Task.Run(async () =>
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    await BinaryFraming.WriteFrameAsync(_stream, jpegFrame, timeout.Token).ConfigureAwait(false);
                }
                catch
                {
                    End();
                }
                finally
                {
                    Volatile.Write(ref _sending, 0);
                }
            });
            return true;
        }

        private void End()
        {
            if (_completion.TrySetResult())
            {
                try { _cts.Cancel(); } catch (ObjectDisposedException) { }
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
