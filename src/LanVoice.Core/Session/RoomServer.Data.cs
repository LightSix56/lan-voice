using System.Collections.Concurrent;
using System.Net.Sockets;
using LanVoice.Core.Protocol;

namespace LanVoice.Core.Session;

public sealed partial class RoomServer
{
    public const long MaxFileBytes = 2L * 1024 * 1024 * 1024;
    public const long MaxRoomStorageBytes = 8L * 1024 * 1024 * 1024;
    public const long MaxStickerBytes = 4L * 1024 * 1024;
    public const int MaxDataConnectionsPerPeer = 8;
    private static readonly TimeSpan DataIdleTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StreamWriteTimeout = TimeSpan.FromSeconds(20);

    private static readonly string[] ImageExtensions =
        [".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".ico"];

    private sealed record StoredFile(string FileId, string Path, string FileName, long Size);

    private sealed class StreamRelay
    {
        private readonly ConcurrentDictionary<long, MediaQueue> _subscribers = new();
        private readonly Action<int> _onViewersChanged;
        private readonly object _videoCacheSync = new();
        private readonly List<byte[]> _h264Gop = new();
        private long _nextSubscriberId;
        private byte[]? _lastVideo;
        private volatile bool _ended;

        public StreamRelay(Action<int> onViewersChanged) => _onViewersChanged = onViewersChanged;

        public bool IsEnded => _ended;
        public int ViewerCount => _subscribers.Count;

        /// <summary>Serializes viewer-count broadcasts so a stale count never overtakes a newer one.</summary>
        public SemaphoreSlim BroadcastLock { get; } = new(1, 1);

        public void Publish(byte[] frame)
        {
            if (!MediaFrame.TryGetKind(frame, out var kind))
                return;

            lock (_videoCacheSync)
            {
                if (_ended)
                    return;

                if (kind == MediaFrameKind.Video)
                {
                    _lastVideo = frame;
                    _h264Gop.Clear();
                }
                else if (kind == MediaFrameKind.VideoH264)
                {
                    _lastVideo = null;
                    if (MediaFrame.IsH264Keyframe(frame))
                    {
                        _h264Gop.Clear();
                        _h264Gop.Add(frame);
                    }
                    else if (_h264Gop.Count > 0 && _h264Gop.Count < 60)
                    {
                        _h264Gop.Add(frame);
                    }
                }

                foreach (var q in _subscribers.Values)
                    q.Push(frame);
            }
        }

        public (long Id, MediaQueue Queue) Subscribe()
        {
            var queue = new MediaQueue();
            long id = Interlocked.Increment(ref _nextSubscriberId);
            int viewerCount;
            bool ended;

            // Register subscriber and replay cached GOP atomically with Publish() so live frames cannot interleave.
            lock (_videoCacheSync)
            {
                ended = _ended;
                if (!ended)
                    _subscribers[id] = queue;

                if (_h264Gop.Count > 0)
                {
                    foreach (var f in _h264Gop)
                        queue.Push(f);
                }
                else if (_lastVideo is { } last)
                {
                    queue.Push(last);
                }

                viewerCount = _subscribers.Count;
            }

            if (ended)
                queue.Complete();
            else
                _onViewersChanged(viewerCount);
            return (id, queue);
        }

        public void Unsubscribe(long id)
        {
            if (_subscribers.TryRemove(id, out var queue))
            {
                queue.Complete();
                if (!_ended)
                    _onViewersChanged(_subscribers.Count);
            }
        }

        public void End()
        {
            List<MediaQueue> queues;
            lock (_videoCacheSync)
            {
                if (_ended)
                    return;

                _ended = true;
                queues = new List<MediaQueue>(_subscribers.Count);
                foreach (var id in _subscribers.Keys)
                {
                    if (_subscribers.TryRemove(id, out var queue))
                        queues.Add(queue);
                }
            }

            foreach (var queue in queues)
                queue.Complete();
        }
    }

    private sealed class LocalStreamPublisher : ILocalStreamPublisher
    {
        private readonly RoomServer _server;
        private readonly StreamRelay _relay;
        private int _disposed;

        public LocalStreamPublisher(RoomServer server, StreamRelay relay)
        {
            _server = server;
            _relay = relay;
        }

        public bool IsActive => Volatile.Read(ref _disposed) == 0 && !_relay.IsEnded;

        public void PublishFrame(byte[] mediaFrame)
        {
            if (IsActive && mediaFrame.Length > 1 && mediaFrame.Length <= BinaryFraming.MaxFrameBytes)
                _relay.Publish(mediaFrame);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _server.StopStreamRelay(1, _relay);
        }
    }

    private sealed class LocalSubscription : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();

        public LocalSubscription(StreamRelay relay, Action<byte[]> onFrame, Action onEnded)
        {
            var (id, queue) = relay.Subscribe();
            var token = _cts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await foreach (var frame in queue.ReadAllAsync(token).ConfigureAwait(false))
                    {
                        try { onFrame(frame); }
                        catch { /* Viewer errors must not kill the relay */ }
                    }
                }
                catch (OperationCanceledException) { }
                finally
                {
                    relay.Unsubscribe(id);
                    if (!token.IsCancellationRequested)
                    {
                        try { onEnded(); } catch { }
                    }
                }
            }, CancellationToken.None);
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private readonly string _storageDirectory;
    private readonly ConcurrentDictionary<string, StoredFile> _files = new();
    private readonly ConcurrentDictionary<ushort, StreamRelay> _streams = new();
    private long _storedBytes;

    // ---------------- Local (host) bridge ----------------

    public async Task<ChatAttachment> UploadLocalFileAsync(
        string sourcePath, string? text, IProgress<long>? progress, CancellationToken ct,
        bool isSticker = false, long? replyToId = null)
    {
        if (!_peers.TryGetValue(1, out var host))
            throw new InvalidOperationException("Хост не в комнате.");

        var info = new FileInfo(sourcePath);
        if (!info.Exists)
            throw new FileNotFoundException("Файл не найден.", sourcePath);

        var stored = ReserveFile(info.Name, info.Length);
        try
        {
            await using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true))
            await using (var dst = new FileStream(stored.Path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 81920, useAsync: true))
            {
                await CopyExactAsync(src, dst, info.Length, progress, ct, idleTimeout: null).ConfigureAwait(false);
            }

            var attachment = CommitFile(stored, isSticker);
            await PostChatAsync(host, text, attachment, replyToId).ConfigureAwait(false);
            return attachment;
        }
        catch
        {
            AbortFile(stored);
            throw;
        }
    }

    public Stream OpenLocalFile(string fileId, out long size)
    {
        if (!_files.TryGetValue(fileId, out var file))
            throw new FileNotFoundException("Файл больше недоступен (комната закрыта или файл удалён).");

        size = file.Size;
        return new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
    }

    public ILocalStreamPublisher StartLocalStream()
    {
        if (!_peers.TryGetValue(1, out _))
            throw new InvalidOperationException("Хост не в комнате.");

        var relay = BeginStreamRelay(1) ?? throw new InvalidOperationException("Трансляция уже идёт.");
        return new LocalStreamPublisher(this, relay);
    }

    public IDisposable SubscribeLocalStream(ushort publisherPeerId, Action<byte[]> onFrame, Action onEnded)
    {
        if (!_streams.TryGetValue(publisherPeerId, out var relay) || relay.IsEnded)
            throw new InvalidOperationException("Участник сейчас не ведёт трансляцию.");

        return new LocalSubscription(relay, onFrame, onEnded);
    }

    // ---------------- Remote data connections ----------------

    private async Task HandleDataConnectionAsync(ControlMessage hello, TcpClient tcp, Stream stream, CancellationToken ct)
    {
        if (hello.PeerId is not ushort peerId ||
            !_peers.TryGetValue(peerId, out var peer) ||
            peer.IsHost ||
            hello.SessionToken != peer.SessionToken)
        {
            await TrySendDataRejected(stream, "Нет доступа: подключитесь к комнате заново.", ct);
            return;
        }

        if (peer.DataConnections.Count >= MaxDataConnectionsPerPeer || !peer.DataConnections.TryAdd(tcp, 0))
        {
            await TrySendDataRejected(stream, "Слишком много одновременных передач.", ct);
            return;
        }

        try
        {
            switch (hello.Purpose)
            {
                case DataPurpose.Upload:
                    await HandleUploadAsync(peer, hello, stream, ct).ConfigureAwait(false);
                    break;
                case DataPurpose.Download:
                    await HandleDownloadAsync(hello, stream, ct).ConfigureAwait(false);
                    break;
                case DataPurpose.StreamPublish:
                    await HandleStreamPublishAsync(peer, stream, ct).ConfigureAwait(false);
                    break;
                case DataPurpose.StreamSubscribe:
                    await HandleStreamSubscribeAsync(hello, stream, ct).ConfigureAwait(false);
                    break;
                default:
                    await TrySendDataRejected(stream, "Неизвестный тип передачи.", ct);
                    break;
            }
        }
        finally
        {
            peer.DataConnections.TryRemove(tcp, out _);
        }
    }

    private async Task HandleUploadAsync(ConnectedPeer peer, ControlMessage hello, Stream stream, CancellationToken ct)
    {
        long size = hello.FileSize ?? -1;
        StoredFile stored;
        try
        {
            stored = ReserveFile(hello.FileName, size);
        }
        catch (InvalidOperationException ex)
        {
            await TrySendDataRejected(stream, ex.Message, ct);
            return;
        }

        bool committed = false;
        try
        {
            await ControlFraming.WriteAsync(stream, ControlMessage.CreateDataAccepted(stored.FileId, size), ct).ConfigureAwait(false);

            await using (var dst = new FileStream(stored.Path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 81920, useAsync: true))
            {
                var touchProgress = new Progress<long>(_ => peer.Touch());
                await CopyExactAsync(stream, dst, size, touchProgress, ct, DataIdleTimeout).ConfigureAwait(false);
            }

            var attachment = CommitFile(stored, hello.IsSticker == true);
            committed = true;

            using (var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                writeTimeout.CancelAfter(ControlWriteTimeout);
                await ControlFraming.WriteAsync(stream, ControlMessage.CreateUploadComplete(stored.FileId), writeTimeout.Token).ConfigureAwait(false);
            }

            await PostChatAsync(peer, hello.Text, attachment, hello.ReplyToId).ConfigureAwait(false);
        }
        finally
        {
            if (!committed)
                AbortFile(stored);
        }
    }

    private async Task HandleDownloadAsync(ControlMessage hello, Stream stream, CancellationToken ct)
    {
        if (hello.FileId == null || !_files.TryGetValue(hello.FileId, out var file))
        {
            await TrySendDataRejected(stream, "Файл больше недоступен (комната закрыта или файл удалён).", ct);
            return;
        }

        await using var src = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        await ControlFraming.WriteAsync(stream, ControlMessage.CreateDataAccepted(file.FileId, file.Size), ct).ConfigureAwait(false);
        await CopyExactAsync(src, stream, file.Size, progress: null, ct, DataIdleTimeout).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        // Let the client close first so the last bytes are not cut off by an RST.
        using var linger = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linger.CancelAfter(DataIdleTimeout);
        try { await stream.ReadAsync(new byte[1], linger.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    private async Task HandleStreamPublishAsync(ConnectedPeer peer, Stream stream, CancellationToken ct)
    {
        var relay = BeginStreamRelay(peer.PeerId);
        if (relay == null)
        {
            await TrySendDataRejected(stream, "Трансляция уже идёт.", ct);
            return;
        }

        try
        {
            await ControlFraming.WriteAsync(stream, ControlMessage.CreateDataAccepted(), ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested && !relay.IsEnded)
            {
                // No idle timeout: a static, silent screen legitimately sends nothing for a long time.
                var frame = await BinaryFraming.ReadFrameAsync(stream, ct).ConfigureAwait(false);
                if (frame == null)
                    break;
                peer.Touch();
                relay.Publish(frame); // unknown kinds are ignored by the relay
            }
        }
        finally
        {
            StopStreamRelay(peer.PeerId, relay);
        }
    }

    private async Task HandleStreamSubscribeAsync(ControlMessage hello, Stream stream, CancellationToken ct)
    {
        if (hello.TargetPeerId is not ushort target || !_streams.TryGetValue(target, out var relay) || relay.IsEnded)
        {
            await TrySendDataRejected(stream, "Участник сейчас не ведёт трансляцию.", ct);
            return;
        }

        await ControlFraming.WriteAsync(stream, ControlMessage.CreateDataAccepted(), ct).ConfigureAwait(false);

        var (id, queue) = relay.Subscribe();
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // The viewer never sends anything: a completed read means it closed the window/connection.
        _ = stream.ReadAsync(new byte[1], session.Token).AsTask().ContinueWith(
            _ => { try { session.Cancel(); } catch (ObjectDisposedException) { } },
            TaskScheduler.Default);

        try
        {
            await foreach (var frame in queue.ReadAllAsync(session.Token).ConfigureAwait(false))
            {
                using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                writeTimeout.CancelAfter(StreamWriteTimeout);
                await BinaryFraming.WriteFrameAsync(stream, frame, writeTimeout.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            relay.Unsubscribe(id);
        }
    }

    // ---------------- Stream relay bookkeeping ----------------

    private StreamRelay? BeginStreamRelay(ushort publisherId)
    {
        if (!_peers.TryGetValue(publisherId, out var peer))
            return null;

        StreamRelay? relay = null;
        relay = new StreamRelay(_count => { if (relay != null) _ = BroadcastViewerCountAsync(publisherId, peer, relay); });

        if (!_streams.TryAdd(publisherId, relay))
            return null;

        peer.StreamViewers = 0;
        peer.IsStreaming = true;
        _ = BroadcastControlAsync(ControlMessage.CreatePeerStreamChanged(publisherId, true), excludePeerId: 0);
        return relay;
    }

    private async Task BroadcastViewerCountAsync(ushort publisherId, ConnectedPeer peer, StreamRelay relay)
    {
        await relay.BroadcastLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (relay.IsEnded || !_streams.TryGetValue(publisherId, out var current) || !ReferenceEquals(current, relay))
                return;

            // Read the count now, not when the change happened: the last broadcast always carries the latest value.
            int viewers = relay.ViewerCount;
            if (viewers == peer.StreamViewers)
                return;
            peer.StreamViewers = viewers;
            await BroadcastControlAsync(ControlMessage.CreatePeerStreamChanged(publisherId, true, viewers), excludePeerId: 0).ConfigureAwait(false);
        }
        finally
        {
            relay.BroadcastLock.Release();
        }
    }

    private void StopStreamRelay(ushort publisherId, StreamRelay relay)
    {
        relay.End();
        if (!((ICollection<KeyValuePair<ushort, StreamRelay>>)_streams).Remove(new(publisherId, relay)))
            return;

        if (_peers.TryGetValue(publisherId, out var peer))
        {
            peer.IsStreaming = false;
            peer.StreamViewers = 0;
            _ = BroadcastControlAsync(ControlMessage.CreatePeerStreamChanged(publisherId, false), excludePeerId: 0);
        }
    }

    private void EndStreamRelay(ushort publisherId)
    {
        if (_streams.TryRemove(publisherId, out var relay))
            relay.End();
    }

    // ---------------- File storage ----------------

    private StoredFile ReserveFile(string? requestedName, long size)
    {
        if (size < 0 || size > MaxFileBytes)
            throw new InvalidOperationException($"Файл слишком большой (максимум {MaxFileBytes / (1024 * 1024 * 1024)} ГБ).");

        if (Interlocked.Add(ref _storedBytes, size) > MaxRoomStorageBytes)
        {
            Interlocked.Add(ref _storedBytes, -size);
            throw new InvalidOperationException("Хранилище комнаты заполнено. Пересоздайте комнату.");
        }

        Directory.CreateDirectory(_storageDirectory);
        string fileId = Guid.NewGuid().ToString("N");
        return new StoredFile(fileId, Path.Combine(_storageDirectory, fileId), SanitizeFileName(requestedName), size);
    }

    private ChatAttachment CommitFile(StoredFile stored, bool requestedSticker = false)
    {
        _files[stored.FileId] = stored;
        bool isImage = IsImageFileName(stored.FileName);
        // Only small images can be stickers; anything else silently becomes a regular attachment.
        bool isSticker = requestedSticker && isImage && stored.Size <= MaxStickerBytes;
        return new ChatAttachment(stored.FileId, stored.FileName, stored.Size, isImage, isSticker);
    }

    private void AbortFile(StoredFile stored)
    {
        Interlocked.Add(ref _storedBytes, -stored.Size);
        try { File.Delete(stored.Path); } catch { /* best effort */ }
    }

    private void DeleteStorage()
    {
        _files.Clear();
        Interlocked.Exchange(ref _storedBytes, 0);
        try
        {
            if (Directory.Exists(_storageDirectory))
                Directory.Delete(_storageDirectory, recursive: true);
        }
        catch { /* Files may still be open by a reader; temp folder is cleaned by the OS later */ }
    }

    public static bool IsImageFileName(string fileName) =>
        ImageExtensions.Contains(Path.GetExtension(fileName), StringComparer.OrdinalIgnoreCase);

    public static string SanitizeFileName(string? name)
    {
        string baseName = Path.GetFileName((name ?? "").Replace('\\', '/').Split('/').LastOrDefault() ?? "");
        var invalid = Path.GetInvalidFileNameChars();
        string cleaned = new string(baseName.Where(c => !invalid.Contains(c) && !char.IsControl(c)).ToArray()).Trim().TrimEnd('.');
        if (cleaned.Length == 0)
            cleaned = "file";
        if (cleaned.Length > 120)
        {
            string ext = Path.GetExtension(cleaned);
            if (ext.Length > 20) ext = "";
            cleaned = cleaned[..(120 - ext.Length)] + ext;
        }
        return cleaned;
    }

    internal static async Task CopyExactAsync(Stream src, Stream dst, long count, IProgress<long>? progress, CancellationToken ct, TimeSpan? idleTimeout)
    {
        byte[] buffer = new byte[81920];
        long remaining = count;
        long done = 0;
        long lastReport = 0;
        while (remaining > 0)
        {
            int want = (int)Math.Min(buffer.Length, remaining);
            int n;
            if (idleTimeout is TimeSpan idle)
            {
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readTimeout.CancelAfter(idle);
                n = await src.ReadAsync(buffer.AsMemory(0, want), readTimeout.Token).ConfigureAwait(false);
            }
            else
            {
                n = await src.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
            }

            if (n == 0)
                throw new EndOfStreamException("Передача прервана.");

            if (idleTimeout is TimeSpan writeIdle)
            {
                using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                writeTimeout.CancelAfter(writeIdle);
                await dst.WriteAsync(buffer.AsMemory(0, n), writeTimeout.Token).ConfigureAwait(false);
            }
            else
            {
                await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            }

            remaining -= n;
            done += n;
            if (progress != null && (done - lastReport >= 256 * 1024 || remaining == 0))
            {
                lastReport = done;
                progress.Report(done);
            }
        }

        if (count == 0)
            progress?.Report(0);
    }

    private static async Task TrySendDataRejected(Stream stream, string reason, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ControlWriteTimeout);
            await ControlFraming.WriteAsync(stream, ControlMessage.CreateDataRejected(reason), timeout.Token).ConfigureAwait(false);
        }
        catch { /* Ignore */ }
    }
}
