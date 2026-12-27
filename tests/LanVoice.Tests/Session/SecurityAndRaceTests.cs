using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using LanVoice.Core.Audio;
using LanVoice.Core.Protocol;
using LanVoice.Core.Session;

namespace LanVoice.Tests.Session;

public class SecurityAndRaceTests
{
    private static float[] Tone()
    {
        float[] tone = new float[AudioConstants.FrameSamples];
        for (int i = 0; i < tone.Length; i++)
            tone[i] = 0.45f * MathF.Sin(2f * MathF.PI * 440f * i / AudioConstants.SampleRate);
        return tone;
    }

    private static async Task<(TcpClient Tcp, UdpClient Udp, ushort PeerId, uint Token, System.Security.Cryptography.AesGcm VoiceGcm)> JoinRawAsync(RoomServer server, string nick)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, server.BoundPort);
        var stream = await SecureTransport.HandshakeClientAsync(tcp.GetStream(), server.Password, default);
        await ControlFraming.WriteAsync(stream, ControlMessage.CreateJoinRequest(nick), default);
        var accepted = await ControlFraming.ReadAsync(stream, default);
        Assert.Equal(ControlMessageType.JoinAccepted, accepted!.Type);
        var voiceGcm = new System.Security.Cryptography.AesGcm(Convert.FromBase64String(accepted.VoiceKey!), AudioConstants.EncryptedVoiceTagBytes);
        _ = Task.Run(async () =>
        {
            try { while (await ControlFraming.ReadAsync(stream, default) != null) { } }
            catch { }
        });

        var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        byte[] keepalive = new byte[AudioConstants.EncryptedVoiceOverheadBytes];
        VoicePacketCodec.WriteEncrypted(keepalive, voiceGcm, isServerToClient: false, accepted.PeerId!.Value, accepted.SessionToken!.Value, 0, 0, 1, ReadOnlySpan<byte>.Empty);
        await udp.SendAsync(keepalive, new IPEndPoint(IPAddress.Loopback, server.BoundPort));
        return (tcp, udp, accepted.PeerId.Value, accepted.SessionToken.Value, voiceGcm);
    }

    private static async Task<int> DrainAsync(UdpClient udp, int settleMs = 150)
    {
        await Task.Delay(settleMs);
        int count = 0;
        while (udp.Available > 0)
        {
            await udp.ReceiveAsync();
            count++;
        }
        return count;
    }

    [Fact]
    public async Task ForwardedVoice_DoesNotLeakSenderToken_AndRouteCannotBeHijacked()
    {
        await using var server = new RoomServer(IPAddress.Loopback, port: 0);
        await server.StartAsync();
        var serverEp = new IPEndPoint(IPAddress.Loopback, server.BoundPort);

        await using var victim = new VoiceClient();
        await victim.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "Victim");
        victim.VadThresholdPercent = 5;

        var (tcp, udp, _, attackerToken, attackerGcm) = await JoinRawAsync(server, "Attacker");
        using var _tcp = tcp;
        using var _udp = udp;
        using var _gcm = attackerGcm;
        await Task.Delay(100);

        var tone = Tone();
        for (int i = 0; i < 5; i++) { victim.SubmitCaptureFrame(tone); await Task.Delay(10); }

        using var rcvCts = new CancellationTokenSource(2000);
        var got = await udp.ReceiveAsync(rcvCts.Token);
        Assert.True(VoicePacketCodec.TryDecrypt(got.Buffer, attackerGcm, isServerToClient: true, out var forwarded));
        Assert.Equal(victim.LocalPeerId, forwarded.PeerId);
        // Forwarded packet carries attacker's own SessionToken (never victim's token).
        Assert.Equal(attackerToken, forwarded.SessionToken);

        // Spoofing the victim with attacker's key/token must be rejected by server AES-GCM verification.
        byte[] spoof = new byte[AudioConstants.EncryptedVoiceOverheadBytes];
        VoicePacketCodec.WriteEncrypted(spoof, attackerGcm, isServerToClient: false, victim.LocalPeerId, attackerToken, 0, 0, 2, ReadOnlySpan<byte>.Empty);
        await udp.SendAsync(spoof, serverEp);

        await using var speaker = new VoiceClient();
        await speaker.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "Speaker");
        speaker.VadThresholdPercent = 5;
        await DrainAsync(udp);

        for (int i = 0; i < 5; i++) { speaker.SubmitCaptureFrame(tone); await Task.Delay(10); }
        int received = await DrainAsync(udp, 250);

        // Attacker gets only its own copy of each frame, not the victim's.
        Assert.InRange(received, 1, 5);
    }

    [Fact]
    public async Task RemoteClient_IgnoresVoiceFromSourcesOtherThanHost()
    {
        await using var server = new RoomServer(IPAddress.Loopback, port: 0);
        await server.StartAsync();
        await using var host = new VoiceClient();
        await host.ConnectLocalAsync(server, "Host");

        await using var victim = new VoiceClient();
        await victim.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "Victim");

        var udpField = typeof(VoiceClient).GetField("_udp", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var victimEp = (IPEndPoint)((UdpClient)udpField.GetValue(victim)!).Client.LocalEndPoint!;

        using var codec = new OpusCodec();
        using var outsider = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var tone = Tone();
        byte[] opus = new byte[AudioConstants.MaxOpusPayloadBytes];
        for (uint s = 0; s < 6; s++)
        {
            int n = codec.Encode(tone, opus);
            byte[] dg = new byte[AudioConstants.VoiceHeaderBytes + n];
            VoicePacketCodec.Write(dg, 1, 0, s, s * (uint)AudioConstants.FrameSamples, opus.AsSpan(0, n));
            await outsider.SendAsync(dg, victimEp);
        }
        await Task.Delay(150);

        float[] output = new float[AudioConstants.FrameSamples];
        for (int i = 0; i < 6; i++)
        {
            victim.ReadMixedOutputFrame(output);
            Assert.All(output, x => Assert.Equal(0f, x));
        }
    }

    [Fact]
    public async Task ConcurrentJoins_WhileHostTogglesMute_AllSucceed()
    {
        await using var server = new RoomServer(IPAddress.Loopback, port: 0);
        await server.StartAsync();
        await using var host = new VoiceClient();
        await host.ConnectLocalAsync(server, "Host");

        using var stop = new CancellationTokenSource();
        var toggler = Task.Run(async () =>
        {
            bool muted = false;
            while (!stop.IsCancellationRequested)
            {
                muted = !muted;
                await host.SetMutedAsync(muted);
            }
        });

        var errors = new List<string>();
        try
        {
            for (int round = 0; round < 4; round++)
            {
                var clients = Enumerable.Range(0, RoomServer.MaxPeers - 1).Select(_ => new VoiceClient()).ToList();
                await Task.WhenAll(clients.Select(async (c, i) =>
                {
                    try { await c.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, $"C{round}-{i}"); }
                    catch (Exception ex) { lock (errors) errors.Add(ex.Message); }
                }));
                foreach (var c in clients)
                    await c.DisposeAsync();

                // Wait until the server has released every slot before the next round.
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (host.GetParticipants().Count > 1 && DateTime.UtcNow < deadline)
                    await Task.Delay(20);
            }
        }
        finally
        {
            stop.Cancel();
            await toggler;
        }

        Assert.Empty(errors);
    }

    [Fact]
    public async Task Join_IsRejectedWhenRoomIsFull()
    {
        await using var server = new RoomServer(IPAddress.Loopback, port: 0);
        await server.StartAsync();
        await using var host = new VoiceClient();
        await host.ConnectLocalAsync(server, "Host");

        var clients = new List<VoiceClient>();
        try
        {
            for (int i = 0; i < RoomServer.MaxPeers - 1; i++)
            {
                var c = new VoiceClient();
                clients.Add(c);
                await c.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, $"C{i}");
            }

            await using var extra = new VoiceClient();
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                extra.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "Extra"));
            Assert.Contains("заполнена", ex.Message);
        }
        finally
        {
            foreach (var c in clients)
                await c.DisposeAsync();
        }
    }

    [Fact]
    public async Task Undeafen_DoesNotPlayBackFramesQueuedWhileDeafened()
    {
        await using var server = new RoomServer(IPAddress.Loopback, port: 0);
        await server.StartAsync();
        await using var host = new VoiceClient();
        await host.ConnectLocalAsync(server, "Host");
        host.VadThresholdPercent = 5;

        await using var listener = new VoiceClient();
        await listener.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "Listener");
        await Task.Delay(150);

        listener.SetDeafened(true);
        var tone = Tone();
        for (int i = 0; i < 10; i++) { host.SubmitCaptureFrame(tone); await Task.Delay(5); }
        await Task.Delay(150);
        listener.SetDeafened(false);

        float[] output = new float[AudioConstants.FrameSamples];
        listener.ReadMixedOutputFrame(output);
        Assert.All(output, x => Assert.Equal(0f, x));
    }

    [Theory]
    [InlineData(null, "Гость")]
    [InlineData("   ", "Гость")]
    [InlineData("  Даня  ", "Даня")]
    [InlineData("a\u0000b\r\nc", "abc")]
    public void NormalizeNickname_TrimsAndStripsControlChars(string? input, string expected)
    {
        Assert.Equal(expected, RoomServer.NormalizeNickname(input, "Гость"));
    }

    [Fact]
    public void NormalizeNickname_TruncatesLongNames()
    {
        string result = RoomServer.NormalizeNickname(new string('x', 500), "Гость");
        Assert.Equal(RoomServer.MaxNicknameLength, result.Length);
    }

    [Fact]
    public async Task SlowPeer_DoesNotBlockBroadcastToOtherPeers_OrGetKickedDuringHandshake()
    {
        await using var server = new RoomServer(IPAddress.Loopback, port: 0);
        await server.StartAsync();
        await using var host = new VoiceClient();
        await host.ConnectLocalAsync(server, "Host");

        // Seed some chat history so JoinAccepted + history has multiple frames to drain
        for (int i = 0; i < 10; i++)
            await host.SendChatAsync($"msg {i}");

        await using var fastClient = new VoiceClient();
        await fastClient.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "Fast");

        // Slow peer connects and sends JoinRequest, then delays reading from its TCP socket for 2.5s
        // (longer than the old 2s ControlWriteTimeout lock wait!)
        using var slowTcp = new TcpClient();
        await slowTcp.ConnectAsync(IPAddress.Loopback, server.BoundPort);
        await using var slowStream = await SecureTransport.HandshakeClientAsync(slowTcp.GetStream(), server.Password, default);
        await ControlFraming.WriteAsync(slowStream, ControlMessage.CreateJoinRequest("Slow"), default);

        // Concurrently broadcast chat messages while slow peer hasn't drained yet
        var receivedByFast = new System.Collections.Concurrent.ConcurrentQueue<string>();
        fastClient.ChatMessageReceived += m => { if (m.Text != null) receivedByFast.Enqueue(m.Text); };
        await Task.Delay(100);
        await host.SendChatAsync("fast-check");

        // Fast peer must receive "fast-check" immediately without waiting for slow peer
        var deadline = DateTime.UtcNow.AddSeconds(1);
        while (DateTime.UtcNow < deadline && !receivedByFast.Contains("fast-check"))
            await Task.Delay(20);
        Assert.Contains("fast-check", receivedByFast);

        // Slow peer must still receive JoinAccepted cleanly (not kicked!)
        var firstReply = await ControlFraming.ReadAsync(slowStream, default);
        Assert.NotNull(firstReply);
        Assert.Equal(ControlMessageType.JoinAccepted, firstReply!.Type);
    }

    [Fact]
    public async Task StreamRelay_ConcurrentSubscribePublishEnd_AlwaysCompletesSubscribers()
    {
        await using var server = new RoomServer(IPAddress.Loopback, port: 0);
        await server.StartAsync();
        await using var host = new VoiceClient();
        await host.ConnectLocalAsync(server, "Host");

        byte[] fakeKey = MediaFrame.WrapH264(true, [0x00, 0x00, 0x00, 0x01, 0x65, 0x88]);
        for (int round = 0; round < 30; round++)
        {
            var publisher = server.StartLocalStream();
            var endedSignals = new System.Collections.Concurrent.ConcurrentBag<Task>();
            var subs = new System.Collections.Concurrent.ConcurrentBag<IDisposable>();
            using var startGate = new ManualResetEventSlim(false);

            var pubTask = Task.Run(() =>
            {
                startGate.Wait();
                for (int i = 0; i < 20; i++)
                    publisher.PublishFrame(fakeKey);
                publisher.Dispose();
            });

            var subTasks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                startGate.Wait();
                try
                {
                    var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var sub = server.SubscribeLocalStream(1, _ => { }, () => tcs.TrySetResult());
                    subs.Add(sub);
                    endedSignals.Add(tcs.Task);
                }
                catch (InvalidOperationException)
                {
                    // Stream already ended before SubscribeLocalStream looked it up.
                }
            })).ToArray();

            startGate.Set();
            await Task.WhenAll(subTasks.Append(pubTask));

            try
            {
                await Task.WhenAll(endedSignals).WaitAsync(TimeSpan.FromSeconds(2));
            }
            finally
            {
                foreach (var s in subs)
                    s.Dispose();
            }
        }
    }

    [Fact]
    public async Task PeerWriteLoop_WriteFailure_DisconnectsBrokenPeer()
    {
        await using var server = new RoomServer(IPAddress.Loopback, port: 0);
        await server.StartAsync();
        await using var host = new VoiceClient();
        await host.ConnectLocalAsync(server, "Host");

        using var brokenTcp = new TcpClient();
        await brokenTcp.ConnectAsync(IPAddress.Loopback, server.BoundPort);
        await using var stream = await SecureTransport.HandshakeClientAsync(brokenTcp.GetStream(), server.Password, default);
        await ControlFraming.WriteAsync(stream, ControlMessage.CreateJoinRequest("Broken"), default);
        var accepted = await ControlFraming.ReadAsync(stream, default);
        Assert.NotNull(accepted);
        Assert.Equal(ControlMessageType.JoinAccepted, accepted!.Type);

        // Stop reading on the client without closing the send half (FIN): ReadAsync on server stays idle
        // until PeerWriteLoopAsync hits RST/IOException on outbound writes and disposes peer.Tcp in finally.
        brokenTcp.Client.Shutdown(SocketShutdown.Receive);

        for (int i = 0; i < 5; i++)
        {
            await host.SendChatAsync($"probe-{i}");
            await Task.Delay(50);
        }

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline && host.GetParticipants().Count > 1)
            await Task.Delay(25);

        Assert.Single(host.GetParticipants());
    }

    [Fact]
    public async Task StreamPublish_UpdatesPeerLastSeen_SoActiveStreamerIsNotKicked()
    {
        await using var server = new RoomServer(IPAddress.Loopback, port: 0);
        await server.StartAsync();
        await using var host = new VoiceClient();
        await host.ConnectLocalAsync(server, "Host");

        await using var streamer = new VoiceClient();
        await streamer.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "Streamer");

        // Inspect server's internal ConnectedPeer.LastSeenMs via reflection to verify Touch() on stream frame.
        var peersField = typeof(RoomServer).GetField("_peers", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var peersDict = peersField.GetValue(server)!;
        var tryGet = peersDict.GetType().GetMethod("TryGetValue")!;
        object?[] args = [streamer.LocalPeerId, null];
        Assert.True((bool)tryGet.Invoke(peersDict, args)!);
        var connectedPeer = args[1]!;
        var lastSeenField = connectedPeer.GetType().GetField("_lastSeenMs", BindingFlags.NonPublic | BindingFlags.Instance)!;

        // Backdate _lastSeenMs by 12s, then send a stream frame and verify _lastSeenMs is refreshed.
        long staleMs = Environment.TickCount64 - 12_000;
        lastSeenField.SetValue(connectedPeer, staleMs);

        await using var share = await streamer.StartScreenShareAsync(CancellationToken.None);
        Assert.True(share.TrySendH264(true, [0x00, 0x00, 0x00, 0x01, 0x65, 0x88]));

        var deadline = DateTime.UtcNow.AddSeconds(2);
        long refreshed = staleMs;
        while (DateTime.UtcNow < deadline)
        {
            refreshed = (long)lastSeenField.GetValue(connectedPeer)!;
            if (refreshed > staleMs + 5_000)
                break;
            await Task.Delay(25);
        }

        Assert.True(refreshed > staleMs + 5_000, "Stream publish frame did not refresh peer LastSeenMs.");
    }

    [Fact]
    public async Task Avatar_AndEndpointIp_SyncAcrossPeersOnJoinAndLiveUpdate()
    {
        await using var server = new RoomServer(IPAddress.Loopback, port: 0);
        await server.StartAsync();
        await using var host = new VoiceClient();
        await host.SetLocalAvatarAsync("aG9zdA==");
        await host.ConnectLocalAsync(server, "Host");

        await using var guest = new VoiceClient();
        await guest.SetLocalAvatarAsync("Z3Vlc3Q=");
        await guest.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "Guest");

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline &&
               (!host.GetParticipants().Any(p => p.Nickname == "Guest" && p.AvatarBase64 == "Z3Vlc3Q=") ||
                !guest.GetParticipants().Any(p => p.Nickname == "Host" && p.AvatarBase64 == "aG9zdA==")))
            await Task.Delay(25);

        var guestSeenByHost = host.GetParticipants().Single(p => p.Nickname == "Guest");
        Assert.Equal("Z3Vlc3Q=", guestSeenByHost.AvatarBase64);
        Assert.Equal("127.0.0.1", guestSeenByHost.EndpointIp);

        var hostSeenByGuest = guest.GetParticipants().Single(p => p.Nickname == "Host");
        Assert.Equal("aG9zdA==", hostSeenByGuest.AvatarBase64);

        // Live avatar update while connected
        await guest.SetLocalAvatarAsync("bmV3X2F2YXRhcg==");
        deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline &&
               host.GetParticipants().Single(p => p.Nickname == "Guest").AvatarBase64 != "bmV3X2F2YXRhcg==")
            await Task.Delay(25);

        Assert.Equal("bmV3X2F2YXRhcg==", host.GetParticipants().Single(p => p.Nickname == "Guest").AvatarBase64);
    }

    [Fact]
    public async Task VoiceReplayWindow_ServerDropsReplayedUdpPackets()
    {
        await using var server = new RoomServer(IPAddress.Loopback, port: 0);
        await server.StartAsync();
        var serverEp = new IPEndPoint(IPAddress.Loopback, server.BoundPort);

        var (sTcp, sUdp, senderId, senderToken, senderGcm) = await JoinRawAsync(server, "Sender");
        var (rTcp, rUdp, _, _, receiverGcm) = await JoinRawAsync(server, "Receiver");
        using var _1 = sTcp;
        using var _2 = sUdp;
        using var _3 = senderGcm;
        using var _4 = rTcp;
        using var _5 = rUdp;
        using var _6 = receiverGcm;

        await DrainAsync(rUdp, 100);

        byte[] payload = [0xAA, 0xBB, 0xCC, 0xDD];
        byte[] packet = new byte[AudioConstants.EncryptedVoiceOverheadBytes + payload.Length];
        VoicePacketCodec.WriteEncrypted(packet, senderGcm, isServerToClient: false, senderId, senderToken, sequence: 10, timestampSamples: 9600, packetNonce: 10, payload);

        // Send the exact same encrypted UDP datagram twice.
        await sUdp.SendAsync(packet, serverEp);
        await Task.Delay(30);
        await sUdp.SendAsync(packet, serverEp);

        int forwarded = await DrainAsync(rUdp, 200);
        Assert.Equal(1, forwarded);
    }

    [Fact]
    public async Task RoomServer_FreesStoredBytes_OnDeleteAndMusicRelease_AndDeduplicatesNicknames()
    {
        string work = Path.Combine(Path.GetTempPath(), "lv-quota-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            await using var server = new RoomServer(IPAddress.Loopback, port: 0);
            var uploadedMusicPathTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.MusicFileUploaded += (_, _, _, savedPath) => uploadedMusicPathTcs.TrySetResult(savedPath);
            await server.StartAsync();

            await using var host = new VoiceClient();
            var chatMsgTcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.ChatMessageReceived += m => { if (m.Attachment != null) chatMsgTcs.TrySetResult(m.MessageId); };
            await host.ConnectLocalAsync(server, "Алекс");

            // Duplicate nickname deduplication.
            await using var guest1 = new VoiceClient();
            await guest1.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "Алекс");
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < deadline && !host.GetParticipants().Any(p => p.Nickname == "Алекс (2)"))
                await Task.Delay(25);
            Assert.Contains(host.GetParticipants(), p => p.Nickname == "Алекс (2)");

            // Chat file upload -> delete frees StoredBytes.
            string sampleFile = Path.Combine(work, "note.txt");
            await File.WriteAllBytesAsync(sampleFile, new byte[4096]);
            await guest1.UploadFileAsync(sampleFile, "file", null, CancellationToken.None);
            long msgId = await chatMsgTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(4096, server.StoredBytes);

            await host.DeleteChatAsync(msgId);
            deadline = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < deadline && server.StoredBytes > 0)
                await Task.Delay(25);
            Assert.Equal(0, server.StoredBytes);

            // Music upload -> ReleaseUploadedMusicFile deletes file and frees StoredBytes.
            string sampleMusic = Path.Combine(work, "track.mp3");
            await File.WriteAllBytesAsync(sampleMusic, new byte[8192]);
            await guest1.UploadMusicFileAsync(sampleMusic, null, CancellationToken.None);
            string savedMusicPath = await uploadedMusicPathTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(File.Exists(savedMusicPath));
            Assert.Equal(8192, server.StoredBytes);

            server.ReleaseUploadedMusicFile(savedMusicPath);
            Assert.Equal(0, server.StoredBytes);
            Assert.False(File.Exists(savedMusicPath));
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }
}
