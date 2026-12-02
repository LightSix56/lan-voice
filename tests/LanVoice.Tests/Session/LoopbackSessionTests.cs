using System.Net;
using LanVoice.Core.Audio;
using LanVoice.Core.Session;

namespace LanVoice.Tests.Session;

public class LoopbackSessionTests
{
    [Fact]
    public async Task HostAndRemoteClient_ExchangeRealOpusAudioAndControlStateOverLoopback()
    {
        await using var server = new RoomServer(IPAddress.Loopback, port: 0);
        await server.StartAsync();

        await using var hostClient = new VoiceClient();
        await hostClient.ConnectLocalAsync(server, "HostUser");

        await using var remoteClient = new VoiceClient();
        await remoteClient.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "FriendUser");

        // Wait until both see 2 participants
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline &&
               (hostClient.GetParticipants().Count < 2 || remoteClient.GetParticipants().Count < 2))
        {
            await Task.Delay(25);
        }

        Assert.Equal(2, hostClient.GetParticipants().Count);
        Assert.Equal(2, remoteClient.GetParticipants().Count);

        // Configure low threshold so synthetic 440Hz sine activates VAD
        hostClient.VadThresholdPercent = 10;
        remoteClient.VadThresholdPercent = 10;

        float[] tone = new float[AudioConstants.FrameSamples];
        for (int i = 0; i < tone.Length; i++)
            tone[i] = 0.45f * MathF.Sin(2f * MathF.PI * 440f * i / AudioConstants.SampleRate);

        // Host speaks 10 frames (200 ms) -> Remote should receive and decode non-silent audio
        for (int f = 0; f < 10; f++)
        {
            hostClient.SubmitCaptureFrame(tone);
            await Task.Delay(15);
        }

        float[] output = new float[AudioConstants.FrameSamples];
        double maxRms = 0;
        for (int poll = 0; poll < 20; poll++)
        {
            remoteClient.ReadMixedOutputFrame(output);
            double rms = Math.Sqrt(output.Average(s => (double)s * s));
            if (rms > maxRms) maxRms = rms;
            if (maxRms > 0.05) break;
            await Task.Delay(20);
        }

        Assert.True(maxRms > 0.05, $"Expected remote client to receive Opus audio from host, maxRms={maxRms}");

        // Verify Mute state propagates
        await remoteClient.SetMutedAsync(true);
        deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline && !hostClient.GetParticipants().Single(p => p.PeerId == remoteClient.LocalPeerId).IsMuted)
            await Task.Delay(20);

        Assert.True(hostClient.GetParticipants().Single(p => p.PeerId == remoteClient.LocalPeerId).IsMuted);

        // Verify Deafen silences ReadMixedOutputFrame
        remoteClient.SetDeafened(true);
        for (int f = 0; f < 5; f++)
            hostClient.SubmitCaptureFrame(tone);
        await Task.Delay(60);
        remoteClient.ReadMixedOutputFrame(output);
        Assert.All(output, s => Assert.Equal(0f, s));
    }

    [Fact]
    public async Task RemoteClient_LeavesCleanlyAndNotifiesHost()
    {
        await using var server = new RoomServer(IPAddress.Loopback, port: 0);
        await server.StartAsync();

        await using var hostClient = new VoiceClient();
        await hostClient.ConnectLocalAsync(server, "HostUser");

        var remoteClient = new VoiceClient();
        await remoteClient.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "LeavingFriend");

        await Task.Delay(150);
        Assert.Equal(2, hostClient.GetParticipants().Count);

        await remoteClient.DisposeAsync();

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline && hostClient.GetParticipants().Count > 1)
            await Task.Delay(20);

        Assert.Single(hostClient.GetParticipants());
    }

    [Fact]
    public async Task RemoteClient_FiresDisconnectedWhenServerStops()
    {
        await using var server = new RoomServer(IPAddress.Loopback, port: 0);
        await server.StartAsync();

        await using var remoteClient = new VoiceClient();
        var disconnectedReason = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        remoteClient.Disconnected += reason => disconnectedReason.TrySetResult(reason);

        await remoteClient.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "StoppingServerFriend");
        Assert.True(remoteClient.IsConnected);

        await server.StopAsync();

        var reason = await disconnectedReason.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(string.IsNullOrWhiteSpace(reason));
        Assert.False(remoteClient.IsConnected);
    }

    [Fact]
    public async Task NewlyJoinedSilentPeer_ReportsIsSpeakingFalseImmediately()
    {
        await using var server = new RoomServer(IPAddress.Loopback, port: 0);
        await server.StartAsync();

        await using var hostClient = new VoiceClient();
        await hostClient.ConnectLocalAsync(server, "HostUser");

        await using var remoteClient = new VoiceClient();
        await remoteClient.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "SilentFriend");

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline &&
               (hostClient.GetParticipants().Count < 2 || remoteClient.GetParticipants().Count < 2))
        {
            await Task.Delay(5);
        }

        var remoteSeenByHost = hostClient.GetParticipants().Single(p => p.PeerId == remoteClient.LocalPeerId);
        var hostSeenByRemote = remoteClient.GetParticipants().Single(p => p.PeerId == hostClient.LocalPeerId);

        Assert.False(remoteSeenByHost.IsSpeaking);
        Assert.False(hostSeenByRemote.IsSpeaking);
    }

    [Fact]
    public async Task CancellingStartAndConnectTokensAfterHandshake_DoesNotDisconnectSession()
    {
        using var serverStartCts = new CancellationTokenSource();
        await using var server = new RoomServer(IPAddress.Loopback, port: 0);
        await server.StartAsync(serverStartCts.Token);

        await using var hostClient = new VoiceClient();
        await hostClient.ConnectLocalAsync(server, "HostUser");

        using var clientConnectCts = new CancellationTokenSource();
        await using var remoteClient = new VoiceClient();
        bool disconnected = false;
        remoteClient.Disconnected += _ => disconnected = true;

        await remoteClient.ConnectRemoteAsync(
            IPAddress.Loopback,
            IPAddress.Loopback,
            server.BoundPort,
            "TokenFriend",
            clientConnectCts.Token);

        serverStartCts.Cancel();
        clientConnectCts.Cancel();

        await Task.Delay(150);

        Assert.True(remoteClient.IsConnected);
        Assert.False(disconnected);

        await remoteClient.SetMutedAsync(true);
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline &&
               !hostClient.GetParticipants().Single(p => p.PeerId == remoteClient.LocalPeerId).IsMuted)
        {
            await Task.Delay(20);
        }

        Assert.True(hostClient.GetParticipants().Single(p => p.PeerId == remoteClient.LocalPeerId).IsMuted);
    }

    [Fact]
    public async Task ConcurrentServerStopAndClientDispose_CompletesCleanlyWithoutHangOrException()
    {
        for (int i = 0; i < 5; i++)
        {
            var server = new RoomServer(IPAddress.Loopback, port: 0);
            await server.StartAsync();

            var remoteClient = new VoiceClient();
            await remoteClient.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, $"RaceFriend{i}");

            var stopTask = Task.Run(() => server.StopAsync());
            var disposeTask = Task.Run(() => remoteClient.DisposeAsync().AsTask());

            await Task.WhenAll(stopTask, disposeTask).WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task ConcurrentAudioCallbacksAndDispose_CompletesCleanlyWithoutObjectDisposedException()
    {
        float[] tone = new float[AudioConstants.FrameSamples];
        for (int i = 0; i < tone.Length; i++)
            tone[i] = 0.45f * MathF.Sin(2f * MathF.PI * 440f * i / AudioConstants.SampleRate);

        for (int i = 0; i < 10; i++)
        {
            await using var server = new RoomServer(IPAddress.Loopback, port: 0);
            await server.StartAsync();

            await using var hostClient = new VoiceClient();
            hostClient.VadThresholdPercent = 10;
            await hostClient.ConnectLocalAsync(server, $"Host{i}");

            var remoteClient = new VoiceClient();
            remoteClient.VadThresholdPercent = 10;
            await remoteClient.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, $"AudioRace{i}");

            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < deadline && remoteClient.GetParticipants().Count < 2)
                await Task.Delay(10);

            // Seed jitter buffer with real Opus frames from host
            for (int f = 0; f < 4; f++)
                hostClient.SubmitCaptureFrame(tone);

            using var stopAudioCts = new CancellationTokenSource();
            var captureTask = Task.Run(() =>
            {
                while (!stopAudioCts.IsCancellationRequested)
                    remoteClient.SubmitCaptureFrame(tone);
            });
            var playbackTask = Task.Run(() =>
            {
                float[] output = new float[AudioConstants.FrameSamples];
                while (!stopAudioCts.IsCancellationRequested)
                    remoteClient.ReadMixedOutputFrame(output);
            });

            await Task.Delay(15);
            var disposeTask = remoteClient.DisposeAsync().AsTask();
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(3));

            stopAudioCts.Cancel();
            await Task.WhenAll(captureTask, playbackTask).WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    private static int FindFreeTcpUdpPort()
    {
        for (int p = 31000; p < 48000; p++)
        {
            try
            {
                using var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, p);
                l.Start();
                using var u = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, p));
                return p;
            }
            catch (System.Net.Sockets.SocketException) { }
        }
        return 0;
    }

    [Fact]
    public async Task SetPeerVolume_AllowsUpTo10xGain()
    {
        await using var server = new RoomServer(IPAddress.Loopback, port: FindFreeTcpUdpPort());
        await server.StartAsync();

        await using var hostClient = new VoiceClient();
        await hostClient.ConnectLocalAsync(server, "HostUser");

        await using var remoteClient = new VoiceClient();
        await remoteClient.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "FriendUser");

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline && hostClient.GetParticipants().Count < 2)
            await Task.Delay(20);

        ushort friendId = hostClient.GetParticipants().Single(p => p.Nickname == "FriendUser").PeerId;
        hostClient.SetPeerVolume(friendId, 10.0f);
        Assert.Equal(10.0f, hostClient.GetParticipants().Single(p => p.PeerId == friendId).Volume);

        hostClient.SetPeerVolume(friendId, 15.0f);
        Assert.Equal(10.0f, hostClient.GetParticipants().Single(p => p.PeerId == friendId).Volume);
    }

    [Fact]
    public async Task VadPreRoll_TransmitsQuietFramesImmediatelyBeforeSpeechOnset()
    {
        await using var server = new RoomServer(IPAddress.Loopback, port: FindFreeTcpUdpPort());
        await server.StartAsync();

        await using var hostClient = new VoiceClient { VadThresholdPercent = 50 };
        await hostClient.ConnectLocalAsync(server, "HostUser");

        await using var remoteClient = new VoiceClient { VadThresholdPercent = 50 };
        await remoteClient.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "FriendUser");

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline && remoteClient.GetParticipants().Count < 2)
            await Task.Delay(20);

        // Two quiet frames below VAD threshold (~20% < 50%), followed by one loud frame above threshold.
        // With 2-frame pre-roll, 3 packets are transmitted (reaching remote's 3-frame prebuffer).
        // Without pre-roll, only 1 packet is transmitted so remote stays in Buffering (all silence).
        float[] quietLeadIn = new float[AudioConstants.FrameSamples];
        float[] loudOnset = new float[AudioConstants.FrameSamples];
        for (int i = 0; i < AudioConstants.FrameSamples; i++)
        {
            quietLeadIn[i] = 0.02f * MathF.Sin(2f * MathF.PI * 440f * i / AudioConstants.SampleRate);
            loudOnset[i] = 0.45f * MathF.Sin(2f * MathF.PI * 440f * i / AudioConstants.SampleRate);
        }

        hostClient.SubmitCaptureFrame(quietLeadIn);
        hostClient.SubmitCaptureFrame(quietLeadIn);
        hostClient.SubmitCaptureFrame(loudOnset);

        await Task.Delay(120);

        double maxRms = 0;
        float[] output = new float[AudioConstants.FrameSamples];
        for (int i = 0; i < 6; i++)
        {
            remoteClient.ReadMixedOutputFrame(output);
            double rms = Math.Sqrt(output.Average(s => (double)s * s));
            if (rms > maxRms)
                maxRms = rms;
        }

        Assert.True(maxRms > 0.1, $"Expected pre-roll + onset to reach remote playback, maxRms={maxRms}");
    }
}
