using System.Collections.Concurrent;
using System.Net;
using LanVoice.Core.Protocol;
using LanVoice.Core.Session;

namespace LanVoice.Tests.Session;

public sealed class StreamAnnotationTests : IAsyncLifetime
{
    private string _tempDir = "";
    private RoomServer _server = null!;
    private VoiceClient _host = null!;
    private readonly List<VoiceClient> _clients = [];

    public async Task InitializeAsync()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LanVoiceAnnTest_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _server = new RoomServer(IPAddress.Loopback, port: 0, storageDirectory: Path.Combine(_tempDir, "files"));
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
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    private async Task<VoiceClient> JoinAsync(string nick)
    {
        var c = new VoiceClient();
        await c.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, _server.BoundPort, nick);
        _clients.Add(c);
        return c;
    }

    private static async Task WaitUntil(Func<bool> predicate, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate() && Environment.TickCount64 < deadline)
            await Task.Delay(25);
        Assert.True(predicate(), "Timed out waiting for condition.");
    }

    [Fact]
    public async Task StreamAnnotation_RelaysToStreamerAndOtherViewers_NotSender()
    {
        var streamer = await JoinAsync("Стример");
        var viewer1 = await JoinAsync("Аня");
        var viewer2 = await JoinAsync("Боря");

        await using var share = await streamer.StartScreenShareAsync(CancellationToken.None);
        await WaitUntil(() => viewer1.GetParticipants().Single(p => p.PeerId == streamer.LocalPeerId).IsStreaming);

        var streamerInbox = new ConcurrentQueue<StreamAnnotationPacket>();
        var viewer1Inbox = new ConcurrentQueue<StreamAnnotationPacket>();
        var viewer2Inbox = new ConcurrentQueue<StreamAnnotationPacket>();
        var hostInbox = new ConcurrentQueue<StreamAnnotationPacket>();

        streamer.StreamAnnotationReceived += streamerInbox.Enqueue;
        viewer1.StreamAnnotationReceived += viewer1Inbox.Enqueue;
        viewer2.StreamAnnotationReceived += viewer2Inbox.Enqueue;
        _host.StreamAnnotationReceived += hostInbox.Enqueue;

        await viewer1.SendStreamAnnotationAsync(
            streamer.LocalPeerId,
            "#22C55E",
            [-0.5f, 0.251234f, 1.5f, 0.75f]);

        await WaitUntil(() => !streamerInbox.IsEmpty && !viewer2Inbox.IsEmpty && !hostInbox.IsEmpty);
        await Task.Delay(120);

        Assert.Empty(viewer1Inbox);

        var pkt = streamerInbox.Single();
        Assert.Equal(streamer.LocalPeerId, pkt.StreamPeerId);
        Assert.Equal(viewer1.LocalPeerId, pkt.FromPeerId);
        Assert.Equal("Аня", pkt.FromNickname);
        Assert.Equal("#22C55E", pkt.ColorHex);
        Assert.Equal([0f, 0.2512f, 1f, 0.75f], pkt.Points);

        Assert.Single(viewer2Inbox);
        Assert.Single(hostInbox);
    }

    [Fact]
    public async Task StreamAnnotation_DropsWhenTargetNotStreaming_OrInvalidPayload()
    {
        var viewer = await JoinAsync("Аня");
        var hostInbox = new ConcurrentQueue<StreamAnnotationPacket>();
        _host.StreamAnnotationReceived += hostInbox.Enqueue;

        // Nobody is streaming yet -> dropped
        await viewer.SendStreamAnnotationAsync(_host.LocalPeerId, "#FF3B30", [0.1f, 0.2f, 0.3f, 0.4f]);
        await Task.Delay(150);
        Assert.Empty(hostInbox);

        // Start host stream, then send invalid payloads + one valid with bad color
        await using var share = await _host.StartScreenShareAsync(CancellationToken.None);
        await WaitUntil(() => viewer.GetParticipants().Single(p => p.PeerId == _host.LocalPeerId).IsStreaming);

        // Odd number of coords -> dropped
        await viewer.SendStreamAnnotationAsync(_host.LocalPeerId, "#FF3B30", [0.1f, 0.2f, 0.3f]);
        // Too many coords (> 128) -> dropped
        await viewer.SendStreamAnnotationAsync(_host.LocalPeerId, "#FF3B30", new float[130]);
        // Invalid color hex -> falls back to #FF3B30
        await viewer.SendStreamAnnotationAsync(_host.LocalPeerId, "not-a-color", [0.2f, 0.4f, 0.6f, 0.8f]);

        await WaitUntil(() => !hostInbox.IsEmpty);
        await Task.Delay(120);

        var received = hostInbox.Single();
        Assert.Equal("#FF3B30", received.ColorHex);
        Assert.Equal([0.2f, 0.4f, 0.6f, 0.8f], received.Points);
    }
}
