using System.Collections.Concurrent;
using System.Net;
using LanVoice.Core.Audio;
using LanVoice.Core.Protocol;
using LanVoice.Core.Session;

namespace LanVoice.Tests.Session;

public class ChatStoreTests
{
    [Fact]
    public void Post_Edit_React_Delete_FollowOwnershipRules()
    {
        var store = new ChatStore(capacity: 10);
        var a = store.Post(2, "Аня", "привет", null)!;
        var b = store.Post(3, "Боря", "ответ", null, replyToId: a.MessageId)!;
        Assert.Equal(a.MessageId, b.ReplyToId);
        Assert.Null(store.Post(3, "Боря", "x", null, replyToId: 999)!.ReplyToId);

        Assert.Null(store.Edit(3, a.MessageId, "чужое"));          // not the author
        var edited = store.Edit(2, a.MessageId, "привет всем")!;
        Assert.True(edited.IsEdited);
        Assert.Equal("привет всем", store.Get(a.MessageId)!.Text);
        Assert.Null(store.Edit(2, a.MessageId, "   "));              // empty text on a text message

        var r1 = store.ToggleReaction(3, a.MessageId, "👍")!;
        Assert.Equal([(ushort)3], r1.Reactions!.Single().PeerIds);
        var r2 = store.ToggleReaction(2, a.MessageId, "👍")!;
        Assert.Equal(2, r2.Reactions!.Single().PeerIds.Count);
        Assert.Single(r1.Reactions!.Single().PeerIds);               // returned snapshots are immutable copies
        store.ToggleReaction(3, a.MessageId, "👍");
        var r4 = store.ToggleReaction(2, a.MessageId, "👍")!;
        Assert.Null(r4.Reactions);
        Assert.Null(store.ToggleReaction(2, a.MessageId, "abc"));    // not an emoji
        Assert.Null(store.ToggleReaction(2, a.MessageId, ""));

        Assert.Null(store.Delete(3, isHost: false, a.MessageId));    // not the author
        var tomb = store.Delete(3, isHost: true, a.MessageId)!;      // host moderates
        Assert.True(tomb.IsDeleted);
        Assert.Equal("", tomb.Text);
        Assert.Null(store.Get(a.MessageId));
        Assert.DoesNotContain(store.Snapshot(), m => m.MessageId == a.MessageId);
    }

    [Fact]
    public void Capacity_DropsOldestMessages()
    {
        var store = new ChatStore(capacity: 3);
        for (int i = 0; i < 5; i++)
            store.Post(2, "x", $"m{i}", null);
        Assert.Equal(["m2", "m3", "m4"], store.Snapshot().Select(m => m.Text));
    }

    [Fact]
    public void Reactions_AreCapped()
    {
        var store = new ChatStore();
        var m = store.Post(2, "x", "hi", null)!;
        string[] emoji = ["😀", "😁", "😂", "🤣", "😃", "😄", "😅", "😆", "😉", "😊", "😋", "😎", "😍", "😘", "🥰", "😗", "😙", "😚", "🙂", "🤗"];
        foreach (var e in emoji)
            Assert.NotNull(store.ToggleReaction(2, m.MessageId, e));
        Assert.Null(store.ToggleReaction(2, m.MessageId, "🤩"));
    }
}

public class MediaQueueTests
{
    private static byte[] Audio(byte n) => MediaFrame.Wrap(MediaFrameKind.Audio, [n]);
    private static byte[] Video(byte n) => MediaFrame.Wrap(MediaFrameKind.Video, [n]);

    [Fact]
    public async Task AudioGoesFirst_VideoKeepsOnlyLatest()
    {
        var q = new MediaQueue(maxAudioPackets: 10);
        q.Push(Video(1));
        q.Push(Audio(1));
        q.Push(Video(2));
        q.Push(Audio(2));
        Assert.False(q.Push([9, 9])); // unknown kind
        q.Complete();

        var got = new List<byte[]>();
        await foreach (var f in q.ReadAllAsync())
            got.Add(f);

        Assert.Equal([Audio(1), Audio(2), Video(2)], got);
    }

    [Fact]
    public async Task AudioBacklog_IsBounded()
    {
        var q = new MediaQueue(maxAudioPackets: 3);
        for (byte i = 0; i < 10; i++)
            q.Push(Audio(i));
        q.Complete();

        var got = new List<byte>();
        await foreach (var f in q.ReadAllAsync())
            got.Add(f[1]);
        Assert.Equal([7, 8, 9], got);
        Assert.Equal(7, q.DroppedAudioPackets);
    }
}

public class StreamAudioCodecTests
{
    [Fact]
    public void Stereo_RoundTrip_KeepsChannelsApart()
    {
        using var enc = new StreamAudioEncoder();
        using var dec = new StreamAudioDecoder();
        var frame = new float[StreamAudioEncoder.FrameFloats];
        var output = new float[StreamAudioEncoder.FrameFloats];

        double leftEnergy = 0, rightEnergy = 0;
        for (int f = 0; f < 10; f++)
        {
            for (int i = 0; i < StreamAudioEncoder.FrameSamplesPerChannel; i++)
            {
                int n = f * StreamAudioEncoder.FrameSamplesPerChannel + i;
                frame[2 * i] = 0.5f * MathF.Sin(2 * MathF.PI * 440 * n / 48000f); // left: tone
                frame[2 * i + 1] = 0f;                                             // right: silence
            }
            byte[] packet = enc.Encode(frame);
            Assert.InRange(packet.Length, 1, StreamAudioEncoder.MaxPacketBytes);
            Assert.Equal(StreamAudioEncoder.FrameFloats, dec.Decode(packet, output));
            if (f >= 3)
            {
                for (int i = 0; i < StreamAudioEncoder.FrameSamplesPerChannel; i++)
                {
                    leftEnergy += output[2 * i] * output[2 * i];
                    rightEnergy += output[2 * i + 1] * output[2 * i + 1];
                }
            }
        }

        Assert.True(leftEnergy > 100 * Math.Max(rightEnergy, 1e-6), $"L={leftEnergy} R={rightEnergy}");
    }
}

public sealed class ChatV3SessionTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "LanVoiceTests", Guid.NewGuid().ToString("N"));
    private RoomServer _server = null!;
    private VoiceClient _host = null!;
    private readonly List<VoiceClient> _clients = [];

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        _server = new RoomServer(IPAddress.Loopback, port: 0, storageDirectory: Path.Combine(_tempDir, "store"));
        await _server.StartAsync();
        _host = new VoiceClient();
        await _host.ConnectLocalAsync(_server, "Хост");
    }

    public async Task DisposeAsync()
    {
        foreach (var c in _clients)
            await c.DisposeAsync();
        await _host.DisposeAsync();
        await _server.DisposeAsync();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private async Task<VoiceClient> JoinAsync(string nick)
    {
        var c = new VoiceClient();
        _clients.Add(c);
        await c.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, _server.BoundPort, nick);
        return c;
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition not met in time.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Reply_Edit_React_Delete_PropagateToEveryone()
    {
        var a = await JoinAsync("Аня");
        var hostNew = new ConcurrentQueue<ChatMessageInfo>();
        var hostUpd = new ConcurrentQueue<ChatMessageInfo>();
        var aUpd = new ConcurrentQueue<ChatMessageInfo>();
        _host.ChatMessageReceived += hostNew.Enqueue;
        _host.ChatMessageUpdated += hostUpd.Enqueue;
        a.ChatMessageUpdated += aUpd.Enqueue;

        await a.SendChatAsync("вопрос");
        await WaitUntil(() => hostNew.Count == 1);
        long q = hostNew.Single().MessageId;

        await _host.SendChatAsync("ответ", replyToId: q);
        await WaitUntil(() => hostNew.Count == 2);
        Assert.Equal(q, hostNew.Last().ReplyToId);

        await a.EditChatAsync(q, "вопрос (исправлено)");
        await WaitUntil(() => hostUpd.Count == 1 && aUpd.Count == 1);
        Assert.True(hostUpd.Single().IsEdited);
        Assert.Equal("вопрос (исправлено)", hostUpd.Single().Text);

        await _host.EditChatAsync(q, "хост не может править чужое");
        await a.ToggleReactionAsync(q, "🔥");
        await WaitUntil(() => hostUpd.Count == 2 && aUpd.Count == 2);
        await _host.ToggleReactionAsync(q, "🔥");
        await WaitUntil(() => hostUpd.Count == 3 && aUpd.Count == 3);
        Assert.Equal(2, hostUpd.Last().Reactions!.Single().PeerIds.Count);
        Assert.Equal("вопрос (исправлено)", hostUpd.Last().Text);

        await a.DeleteChatAsync(hostNew.Last().MessageId); // not author, not host: ignored
        await _host.DeleteChatAsync(q);                     // host may delete anything
        await WaitUntil(() => aUpd.Count == 4);
        Assert.True(aUpd.Last().IsDeleted);
        Assert.Equal(q, aUpd.Last().MessageId);

        // Late joiner sees current state: deleted message gone, reply still there.
        var late = new VoiceClient();
        _clients.Add(late);
        var lateNew = new ConcurrentQueue<ChatMessageInfo>();
        late.ChatMessageReceived += lateNew.Enqueue;
        await late.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, _server.BoundPort, "Поздний");
        await WaitUntil(() => lateNew.Count >= 1);
        await Task.Delay(100);
        Assert.Equal(["ответ"], lateNew.Select(m => m.Text));
    }

    [Fact]
    public async Task Typing_IsRelayedToOthersOnly_AndThrottled()
    {
        var a = await JoinAsync("Аня");
        var b = await JoinAsync("Боря");
        var hostTyping = new ConcurrentQueue<string>();
        var bTyping = new ConcurrentQueue<string>();
        var aTyping = new ConcurrentQueue<string>();
        _host.PeerTyping += (_, nick) => hostTyping.Enqueue(nick);
        b.PeerTyping += (_, nick) => bTyping.Enqueue(nick);
        a.PeerTyping += (_, nick) => aTyping.Enqueue(nick);

        for (int i = 0; i < 5; i++)
            await a.NotifyTypingAsync();

        await WaitUntil(() => hostTyping.Count == 1 && bTyping.Count == 1);
        await Task.Delay(200);
        Assert.Equal("Аня", hostTyping.Single());
        Assert.Single(bTyping);
        Assert.Empty(aTyping);
    }

    [Fact]
    public async Task Sticker_IsFlagged_OnlyForSmallImages()
    {
        var a = await JoinAsync("Аня");
        var inbox = new ConcurrentQueue<ChatMessageInfo>();
        _host.ChatMessageReceived += inbox.Enqueue;

        string png = Path.Combine(_tempDir, "gg.png");
        File.WriteAllBytes(png, new byte[2000]);
        string txt = Path.Combine(_tempDir, "not-image.txt");
        File.WriteAllBytes(txt, new byte[10]);

        await a.UploadFileAsync(png, null, null, CancellationToken.None, isSticker: true);
        await a.UploadFileAsync(txt, null, null, CancellationToken.None, isSticker: true);
        await _host.UploadFileAsync(png, null, null, CancellationToken.None, isSticker: true);

        await WaitUntil(() => inbox.Count == 3);
        var list = inbox.ToList();
        Assert.True(list[0].Attachment!.IsSticker);
        Assert.False(list[1].Attachment!.IsSticker);
        Assert.True(list[2].Attachment!.IsSticker);
    }

    [Fact]
    public async Task ScreenShareAudio_ReachesViewers_AndViewerCountIsBroadcast()
    {
        var streamer = await JoinAsync("Стример");
        var viewer = await JoinAsync("Зритель");

        await using var share = await streamer.StartScreenShareAsync(CancellationToken.None);
        await WaitUntil(() => viewer.GetParticipants().Single(p => p.PeerId == streamer.LocalPeerId).IsStreaming);

        var audio = new ConcurrentQueue<byte[]>();
        var video = new ConcurrentQueue<byte[]>();
        var hostAudio = new ConcurrentQueue<byte[]>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var w1 = viewer.WatchStreamAsync(streamer.LocalPeerId, video.Enqueue, audio.Enqueue, cts.Token);
        var w2 = _host.WatchStreamAsync(streamer.LocalPeerId, _ => { }, hostAudio.Enqueue, cts.Token);

        await WaitUntil(() =>
            _host.GetParticipants().Single(p => p.PeerId == streamer.LocalPeerId).StreamViewers == 2 &&
            streamer.GetParticipants().Single(p => p.PeerId == streamer.LocalPeerId).StreamViewers == 2);

        using var enc = new StreamAudioEncoder();
        var pcm = new float[StreamAudioEncoder.FrameFloats];
        for (int i = 0; i < pcm.Length; i++)
            pcm[i] = 0.3f * MathF.Sin(i * 0.05f);

        Assert.True(share.TrySendVideo([1, 2, 3]));
        for (int i = 0; i < 20; i++)
            Assert.True(share.TrySendAudio(enc.Encode(pcm)));

        await WaitUntil(() => audio.Count == 20 && hostAudio.Count == 20 && video.Any());
        using var dec = new StreamAudioDecoder();
        var outBuf = new float[StreamAudioEncoder.FrameFloats];
        Assert.Equal(StreamAudioEncoder.FrameFloats, dec.Decode(audio.First(), outBuf));
        Assert.Equal([1, 2, 3], video.Last());

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => w1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => w2);
        await WaitUntil(() => _host.GetParticipants().Single(p => p.PeerId == streamer.LocalPeerId).StreamViewers == 0);
    }

    [Fact]
    public async Task SeveralParticipants_CanStreamAtTheSameTime()
    {
        var s1 = await JoinAsync("Первый");
        var s2 = await JoinAsync("Второй");
        await using var sh1 = await s1.StartScreenShareAsync(CancellationToken.None);
        await using var sh2 = await s2.StartScreenShareAsync(CancellationToken.None);
        await using var sh3 = await _host.StartScreenShareAsync(CancellationToken.None);

        await WaitUntil(() => _host.GetParticipants().Count(p => p.IsStreaming) == 3);

        var got1 = new ConcurrentQueue<byte[]>();
        var got2 = new ConcurrentQueue<byte[]>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var w1 = _host.WatchStreamAsync(s1.LocalPeerId, got1.Enqueue, null, cts.Token);
        var w2 = s1.WatchStreamAsync(s2.LocalPeerId, got2.Enqueue, null, cts.Token);
        await Task.Delay(200);
        sh1.TrySendVideo([11]);
        sh2.TrySendVideo([22]);
        await WaitUntil(() => got1.Any(f => f[0] == 11) && got2.Any(f => f[0] == 22));
        Assert.DoesNotContain(got1, f => f[0] == 22);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => w1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => w2);
    }

    [Fact]
    public async Task ScreenShareH264_LateViewerReceivesKeyframeAndCurrentGopCleanly()
    {
        var streamer = await JoinAsync("Стример");
        var lateViewer = await JoinAsync("ПозднийЗритель");

        await using var share = await streamer.StartScreenShareAsync(CancellationToken.None);
        await WaitUntil(() => lateViewer.GetParticipants().Single(p => p.PeerId == streamer.LocalPeerId).IsStreaming);

        Assert.True(share.TrySendH264(true, [0x65, 0x01]));
        Assert.True(share.TrySendH264(false, [0x41, 0x02]));
        Assert.True(share.TrySendH264(false, [0x41, 0x03]));
        await Task.Delay(100);

        var received = new ConcurrentQueue<(bool IsKey, byte[] Au)>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var watch = lateViewer.WatchStreamAsync(
            streamer.LocalPeerId,
            _ => { },
            null,
            (isKey, au) => received.Enqueue((isKey, au)),
            cts.Token);

        await WaitUntil(() => received.Count >= 3);
        var list = received.ToArray();
        Assert.True(list[0].IsKey);
        Assert.Equal(new byte[] { 0x65, 0x01 }, list[0].Au);
        Assert.False(list[1].IsKey);
        Assert.Equal(new byte[] { 0x41, 0x03 }, list[2].Au);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch);
    }

    [Fact]
    public async Task ConnectLocalAsync_ReplaysChatHistoryAfterClientStateIsInitialized()
    {
        await _host.SendChatAsync("история до переподключения");
        await Task.Delay(50);

        await _host.DisposeAsync();

        await using var host2 = new VoiceClient();
        bool sawConnectedInHandler = false;
        ushort peerIdInHandler = 0;
        string roomIdInHandler = "";
        int historySeen = 0;

        host2.ChatMessageReceived += msg =>
        {
            historySeen++;
            sawConnectedInHandler = host2.IsConnected;
            peerIdInHandler = host2.LocalPeerId;
            roomIdInHandler = host2.RoomId;
        };

        await host2.ConnectLocalAsync(_server, "Хост2");
        Assert.Equal(1, historySeen);
        Assert.True(sawConnectedInHandler, "VoiceClient.IsConnected must already be true when chat history is replayed");
        Assert.Equal((ushort)1, peerIdInHandler);
        Assert.Equal(_server.RoomId, roomIdInHandler);
    }
}

public class RoomIdentityTests
{
    [Fact]
    public async Task RoomId_IsSharedByAllClientsOfOneServer_AndDiffersBetweenServers()
    {
        await using var s1 = new RoomServer(IPAddress.Loopback, port: 0);
        await s1.StartAsync();
        await using var host = new VoiceClient();
        await host.ConnectLocalAsync(s1, "Хост");
        await using var guest = new VoiceClient();
        await guest.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, s1.BoundPort, "Гость");

        Assert.Equal(s1.RoomId, host.RoomId);
        Assert.Equal(s1.RoomId, guest.RoomId);
        Assert.Equal(32, s1.RoomId.Length);

        await using var s2 = new RoomServer(IPAddress.Loopback, port: 0);
        Assert.NotEqual(s1.RoomId, s2.RoomId);
    }
}
