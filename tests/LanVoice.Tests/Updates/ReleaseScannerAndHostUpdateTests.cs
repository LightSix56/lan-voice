using System.Net;
using LanVoice.Core.Session;
using LanVoice.Core.Updates;

namespace LanVoice.Tests.Updates;

public class ReleaseScannerAndHostUpdateTests
{
    [Theory]
    [InlineData("4.4.1", 4, 4, 1)]
    [InlineData("v4.4.1", 4, 4, 1)]
    [InlineData("LanVoice-v4", 4, 0, 0)]
    [InlineData("LanVoice-v4.5", 4, 5, 0)]
    [InlineData("LanVoice-v4.10.2", 4, 10, 2)]
    [InlineData("4.5.0+abc123", 4, 5, 0)]
    public void TryParseVersion_ParsesFolderNamesAndTags(string raw, int major, int minor, int patch)
    {
        Assert.True(ReleaseScanner.TryParseVersion(raw, out var version));
        Assert.Equal(new Version(major, minor, patch), version);
    }

    [Fact]
    public void IsNewer_ComparesSemanticallyNotLexicographically()
    {
        Assert.True(ReleaseScanner.IsNewer("LanVoice-v4.10.0", "4.9.9"));
        Assert.True(ReleaseScanner.IsNewer("v4.5", "4.4.1"));
        Assert.False(ReleaseScanner.IsNewer("v4.4.1", "4.4.1"));
        Assert.False(ReleaseScanner.IsNewer("LanVoice-v4", "4.4.1"));
        Assert.True(ReleaseScanner.IsNewer("5.2.0", "5.2.0-beta.1"));
        Assert.False(ReleaseScanner.IsNewer("5.2.0-beta.1", "5.2.0"));
    }

    [Theory]
    [InlineData("x64-LanVoice-v5.2.0", 5, 2, 0)]
    [InlineData("win10-x64-LanVoice-v5.2.0", 5, 2, 0)]
    [InlineData("LanVoice-5.2.0-beta.1", 5, 2, 0)]
    public void TryParseVersion_IgnoresArchAndOsTokens(string raw, int major, int minor, int patch)
    {
        Assert.True(ReleaseScanner.TryParseVersion(raw, out var version));
        Assert.Equal(new Version(major, minor, patch), version);
    }

    [Fact]
    public void FindLatestInFolder_PicksHighestVersionContainingExe()
    {
        string root = Path.Combine(Path.GetTempPath(), "lv-rel-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "LanVoice-v4.2"));
            File.WriteAllBytes(Path.Combine(root, "LanVoice-v4.2", "LanVoice.exe"), [0x4D, 0x5A, 1, 2]);

            Directory.CreateDirectory(Path.Combine(root, "LanVoice-v4.10"));
            File.WriteAllBytes(Path.Combine(root, "LanVoice-v4.10", "LanVoice.exe"), [0x4D, 0x5A, 3, 4, 5]);

            // Newer folder name but missing LanVoice.exe -> must be ignored.
            Directory.CreateDirectory(Path.Combine(root, "LanVoice-v9.0"));

            var latest = ReleaseScanner.FindLatestInFolder(root);
            Assert.NotNull(latest);
            Assert.Equal("4.10.0", latest!.Version);
            Assert.Equal(5, latest.FileSize);
            Assert.EndsWith(Path.Combine("LanVoice-v4.10", "LanVoice.exe"), latest.FilePath);

            // Auto-detection when running from inside a sibling version folder.
            string runningExe = Path.Combine(root, "LanVoice-v4.2", "LanVoice.exe");
            string? detected = ReleaseScanner.DetectReleasesFolder(null, runningExe);
            Assert.Equal(root, detected);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task HostServesLatestReleaseOverEncryptedDataChannel()
    {
        string work = Path.Combine(Path.GetTempPath(), "lv-host-upd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            byte[] fakeExe = new byte[128 * 1024];
            fakeExe[0] = (byte)'M';
            fakeExe[1] = (byte)'Z';
            Random.Shared.NextBytes(fakeExe.AsSpan(2));
            string hostedExePath = Path.Combine(work, "LanVoice.exe");
            await File.WriteAllBytesAsync(hostedExePath, fakeExe);

            await using var server = new RoomServer(IPAddress.Loopback, 0, password: "update-pass")
            {
                ReleaseProvider = () => new LocalReleaseInfo("4.9.0", hostedExePath, fakeExe.Length)
            };
            await server.StartAsync();

            await using var client = new VoiceClient();
            await client.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "Tester", "update-pass");

            Assert.Equal("4.9.0", client.HostAppVersion);
            Assert.Equal(fakeExe.Length, client.HostAppUpdateSize);

            string downloadedPath = Path.Combine(work, "downloaded.exe");
            double lastProgress = 0;
            string? downloadedVersion = await client.DownloadAppUpdateAsync(
                downloadedPath,
                new Progress<double>(p => lastProgress = Math.Max(lastProgress, p)),
                CancellationToken.None);

            Assert.Equal("4.9.0", downloadedVersion);
            Assert.True(File.Exists(downloadedPath));
            Assert.Equal(fakeExe, await File.ReadAllBytesAsync(downloadedPath));
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PreJoinHostUpdate_ProbesAndDownloadsWithoutJoiningRoom()
    {
        string work = Path.Combine(Path.GetTempPath(), "lv-prejoin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            byte[] fakeExe = new byte[96 * 1024];
            fakeExe[0] = (byte)'M';
            fakeExe[1] = (byte)'Z';
            Random.Shared.NextBytes(fakeExe.AsSpan(2));
            string hostedExePath = Path.Combine(work, "LanVoice.exe");
            await File.WriteAllBytesAsync(hostedExePath, fakeExe);

            await using var server = new RoomServer(IPAddress.Loopback, 0, password: "secret-pass")
            {
                ReleaseProvider = () => new LocalReleaseInfo("5.1.0", hostedExePath, fakeExe.Length)
            };
            await server.StartAsync();

            var probed = await VoiceClient.ProbeHostUpdateAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "secret-pass", CancellationToken.None);
            Assert.NotNull(probed);
            Assert.Equal("5.1.0", probed!.Value.Version);
            Assert.Equal(fakeExe.Length, probed.Value.FileSize);

            string dst = Path.Combine(work, "prejoin-downloaded.exe");
            string? ver = await VoiceClient.DownloadHostUpdateDirectAsync(
                IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "secret-pass", dst, null, CancellationToken.None);
            Assert.Equal("5.1.0", ver);
            Assert.Equal(fakeExe, await File.ReadAllBytesAsync(dst));
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task V5Features_PinSoundboardAndMusicStream_WorkOverLoopback()
    {
        await using var server = new RoomServer(IPAddress.Loopback, 0, password: "v5");
        await server.StartAsync();

        var receivedCmd = new TaskCompletionSource<(string Action, string? Target)>();
        server.MusicCommandReceived += (_, _, action, target) => receivedCmd.TrySetResult((action, target));

        await using var host = new VoiceClient();
        await host.ConnectLocalAsync(server, "Host");

        await using var guest = new VoiceClient();
        var pinnedTcs = new TaskCompletionSource<bool>();
        var soundboardTcs = new TaskCompletionSource<string>();
        var musicStateTcs = new TaskCompletionSource<string>();
        guest.ChatMessageUpdated += msg => { if (msg.IsPinned) pinnedTcs.TrySetResult(true); };
        guest.SoundboardPlayed += clip => soundboardTcs.TrySetResult(clip.ClipName);
        guest.MusicStateReceived += st => { if (st.CurrentTrack != null) musicStateTcs.TrySetResult(st.CurrentTrack.Title); };

        var firstMsgTcs = new TaskCompletionSource<long>();
        guest.ChatMessageReceived += msg => firstMsgTcs.TrySetResult(msg.MessageId);

        await guest.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "Guest", "v5");

        // 1. Pinned message
        await host.SendChatAsync("Важный IP сервера: 1.2.3.4");
        long msgId = await firstMsgTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.TogglePinAsync(msgId);
        Assert.True(await pinnedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // 2. Soundboard broadcast
        await host.SendSoundboardClipAsync(new LanVoice.Core.Protocol.SoundboardClipPacket("Фанфары", "Host", 1, Convert.ToBase64String([1, 2, 3, 4]), "wav"));
        Assert.Equal("Фанфары", await soundboardTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // 3. Music command + state + Opus packet relay
        await guest.SendMusicCommandAsync("add_url", "https://example.com/song.mp3");
        var cmd = await receivedCmd.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("add_url", cmd.Action);
        Assert.Equal("https://example.com/song.mp3", cmd.Target);

        await server.BroadcastMusicStateAsync(new LanVoice.Core.Protocol.MusicStateInfo(
            true, false, new LanVoice.Core.Protocol.MusicTrackInfo("t1", "Epic Track", "Guest", 180), 5, []));
        Assert.Equal("Epic Track", await musicStateTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        var opusReceived = new TaskCompletionSource<byte[]>();
        using var subCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var subTask = guest.SubscribeMusicAsync(pkt => opusReceived.TrySetResult(pkt), subCts.Token);
        await Task.Delay(150);
        server.PublishMusicOpusPacket([0xAA, 0xBB, 0xCC]);
        byte[] pkt = await opusReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([0xAA, 0xBB, 0xCC], pkt);
        subCts.Cancel();
        try { await subTask; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task VoiceChannels_CreateJoinMoveRenameDelete_AndIsolateVoiceAudio()
    {
        await using var server = new RoomServer(IPAddress.Loopback, 0, password: "ch");
        await server.StartAsync();

        await using var host = new VoiceClient { VadThresholdPercent = 1 };
        await host.ConnectLocalAsync(server, "Host");

        await using var guest1 = new VoiceClient { VadThresholdPercent = 1 };
        await guest1.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "Guest1", "ch");

        await using var guest2 = new VoiceClient { VadThresholdPercent = 1 };
        await guest2.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "Guest2", "ch");

        Assert.Single(host.GetChannels());
        Assert.Equal("Основной", host.GetChannels()[0].Name);

        // Guest1 creates a new channel "CS2" and automatically enters it.
        await guest1.CreateChannelAsync("CS2");
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((host.GetChannels().Count < 2 || guest1.LocalChannelId == 1) && DateTime.UtcNow < deadline)
            await Task.Delay(30);

        var cs2 = host.GetChannels().Single(c => c.Name == "CS2");
        Assert.Equal(cs2.ChannelId, guest1.LocalChannelId);
        Assert.Equal(1, host.LocalChannelId);
        Assert.Equal(1, guest2.LocalChannelId);

        // Voice isolation: Host sends loud tone in Channel 1 -> Guest2 (Ch 1) hears it, Guest1 (Ch 2) hears silence.
        float[] tone = new float[LanVoice.Core.Audio.AudioConstants.FrameSamples];
        for (int i = 0; i < tone.Length; i++)
            tone[i] = 0.5f * MathF.Sin(2 * MathF.PI * 440 * i / 48000f);

        for (int f = 0; f < 12; f++)
        {
            host.SubmitCaptureFrame(tone);
            await Task.Delay(15);
        }
        await Task.Delay(120);

        float[] out1 = new float[LanVoice.Core.Audio.AudioConstants.FrameSamples];
        float[] out2 = new float[LanVoice.Core.Audio.AudioConstants.FrameSamples];
        double energy1 = 0, energy2 = 0;
        for (int f = 0; f < 10; f++)
        {
            guest1.ReadMixedOutputFrame(out1);
            guest2.ReadMixedOutputFrame(out2);
            energy1 += out1.Sum(x => (double)x * x);
            energy2 += out2.Sum(x => (double)x * x);
        }

        Assert.True(energy2 > 0.1, $"Guest2 in same channel should hear host, energy={energy2}");
        Assert.True(energy1 < 0.0001, $"Guest1 in another channel must NOT hear host, energy={energy1}");

        // Host drags/moves Guest2 into CS2.
        await host.MovePeerToChannelAsync(guest2.LocalPeerId, cs2.ChannelId);
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (guest2.LocalChannelId != cs2.ChannelId && DateTime.UtcNow < deadline)
            await Task.Delay(30);
        Assert.Equal(cs2.ChannelId, guest2.LocalChannelId);

        // Host renames CS2 -> "Рейд".
        await host.RenameChannelAsync(cs2.ChannelId, "Рейд");
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (!guest1.GetChannels().Any(c => c.Name == "Рейд") && DateTime.UtcNow < deadline)
            await Task.Delay(30);
        Assert.Contains(guest1.GetChannels(), c => c.ChannelId == cs2.ChannelId && c.Name == "Рейд");

        // Host deletes "Рейд" -> Guest1 & Guest2 automatically return to Channel 1.
        await host.DeleteChannelAsync(cs2.ChannelId);
        deadline = DateTime.UtcNow.AddSeconds(5);
        while ((guest1.LocalChannelId != 1 || guest2.LocalChannelId != 1) && DateTime.UtcNow < deadline)
            await Task.Delay(30);
        Assert.Equal(1, guest1.LocalChannelId);
        Assert.Equal(1, guest2.LocalChannelId);
        Assert.Single(host.GetChannels());
    }
}
