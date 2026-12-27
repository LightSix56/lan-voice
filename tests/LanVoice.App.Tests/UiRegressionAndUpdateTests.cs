using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LanVoice.App;
using LanVoice.App.Updates;
using LanVoice.App.ViewModels;
using LanVoice.Core.Session;

namespace LanVoice.App.Tests;

public class UiRegressionAndUpdateTests
{
    private static int FreePort() => MainWindowEndToEndTests.FreePort();

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed)
                yield return typed;
            foreach (var nested in FindVisualChildren<T>(child))
                yield return nested;
        }
    }

    [Fact]
    public void StreamingParticipant_KeepsVolumeSliderVisibleAlongsideWatchButton()
    {
        string work = Path.Combine(Path.GetTempPath(), "lv-ui-reg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        Environment.SetEnvironmentVariable("LANVOICE_SETTINGS_PATH", Path.Combine(work, "settings.json"));
        Environment.SetEnvironmentVariable("LANVOICE_DISABLE_AUTO_UPDATE", "1");

        MainWindowEndToEndTests.RunSta(async () =>
        {
            MainWindowEndToEndTests.EnsureApp();
            var window = new MainWindow
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -4000,
                Top = 0,
                ShowActivated = false
            };
            window.Show();
            var vm = (MainViewModel)window.DataContext;
            vm.SoundsEnabled = false;

            vm.SelectedInterface = vm.Interfaces.First(i => IPAddress.IsLoopback(i.Address));
            vm.Nickname = "Host";
            int port = FreePort();
            vm.PortInput = port.ToString();
            await vm.CreateRoomAsync();
            Assert.True(vm.IsInRoom, vm.StatusMessage);

            await using var guest = new VoiceClient();
            await guest.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, port, "Streamer", vm.HostPasswordInput);
            await using var share = await guest.StartScreenShareAsync(CancellationToken.None);

            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (!vm.Participants.Any(p => p.Nickname == "Streamer" && p.CanWatch))
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("Timed out waiting for Streamer to go live");
                await Task.Delay(50);
            }

            window.UpdateLayout();

            // Locate the participant card Border for "Streamer" in the visual tree.
            var streamerCard = FindVisualChildren<Border>(window)
                .FirstOrDefault(b => b.Name == "Card" && b.DataContext is ParticipantViewItem p && p.Nickname == "Streamer");
            Assert.NotNull(streamerCard);

            var slider = FindVisualChildren<Slider>(streamerCard!).FirstOrDefault();
            var watchBtn = FindVisualChildren<Button>(streamerCard!).FirstOrDefault(b => b.Content?.ToString()?.Contains("Смотреть") == true);

            Assert.NotNull(slider);
            Assert.NotNull(watchBtn);
            Assert.Equal(Visibility.Visible, slider!.Visibility);
            Assert.True(slider.IsVisible, "Volume slider must remain visible while the participant is streaming.");
            Assert.Equal(Visibility.Visible, watchBtn!.Visibility);
            Assert.True(watchBtn.IsVisible, "Watch stream button must also be visible.");

            await vm.LeaveRoomAsync();
            window.Close();
        }, TimeSpan.FromSeconds(45));
    }

    [Fact]
    public void StageChatSplitter_CannotPushChatOffScreenWhenDraggedOrResized()
    {
        string work = Path.Combine(Path.GetTempPath(), "lv-split-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        Environment.SetEnvironmentVariable("LANVOICE_SETTINGS_PATH", Path.Combine(work, "settings.json"));
        Environment.SetEnvironmentVariable("LANVOICE_DISABLE_AUTO_UPDATE", "1");

        MainWindowEndToEndTests.RunSta(async () =>
        {
            MainWindowEndToEndTests.EnsureApp();
            var window = new MainWindow
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -4000,
                Top = 0,
                Width = 1200,
                Height = 860,
                ShowActivated = false
            };
            window.Show();
            var vm = (MainViewModel)window.DataContext;
            vm.SoundsEnabled = false;

            vm.SelectedInterface = vm.Interfaces.First(i => IPAddress.IsLoopback(i.Address));
            int port = FreePort();
            vm.PortInput = port.ToString();
            await vm.CreateRoomAsync();
            Assert.True(vm.IsInRoom, vm.StatusMessage);
            window.UpdateLayout();

            // Simulate dragging the splitter way past the bottom of the window.
            window.StageRow.Height = new GridLength(5000);
            window.ClampStageRowHeight();
            window.UpdateLayout();

            Assert.True(window.ChatRow.ActualHeight >= 169, $"Chat collapsed: {window.ChatRow.ActualHeight}");
            Assert.True(window.StageRow.ActualHeight + window.SplitterRow.ActualHeight + window.ChatRow.ActualHeight <= window.RightContentGrid.ActualHeight + 2);

            // Simulate shrinking the window after dragging the splitter down.
            window.Height = 680;
            window.UpdateLayout();
            window.ClampStageRowHeight();
            window.UpdateLayout();

            Assert.True(window.ChatRow.ActualHeight >= 169, $"Chat collapsed after resize: {window.ChatRow.ActualHeight}");
            Assert.True(window.StageChatSplitter.IsVisible);

            await vm.LeaveRoomAsync();
            window.Close();
        }, TimeSpan.FromSeconds(45));
    }

    [Fact]
    public void AppUpdater_ParsesGitHubRelease_PicksBestSource_AndValidatesPeHeader()
    {
        const string sampleJson = """
            {
              "tag_name": "v4.6.0",
              "html_url": "https://github.com/LightSix56/lan-voice/releases/tag/v4.6.0",
              "assets": [
                {
                  "name": "LanVoice.exe",
                  "browser_download_url": "https://github.com/LightSix56/lan-voice/releases/download/v4.6.0/LanVoice.exe",
                  "size": 67000000
                }
              ]
            }
            """;

        var newer = AppUpdater.ParseGitHubReleaseJson(sampleJson, "4.5.0");
        Assert.NotNull(newer);
        Assert.Equal("4.6.0", newer!.Version);
        Assert.Equal(UpdateSource.GitHub, newer.Source);
        Assert.Equal(67000000, newer.FileSize);

        // Same or older version returns null.
        Assert.Null(AppUpdater.ParseGitHubReleaseJson(sampleJson, "4.6.0"));
        Assert.Null(AppUpdater.ParseGitHubReleaseJson(sampleJson, "4.7.0"));

        // Equal version without matching SHA-256 prefers GitHub as the authoritative source.
        var hostSameUnverified = new UpdateInfo("4.6.0", UpdateSource.HostPc, null, 67000000, null);
        Assert.Equal(UpdateSource.GitHub, AppUpdater.PickBestUpdate(hostSameUnverified, newer)!.Source);

        // Equal version with matching SHA-256 prefers Host PC for fast LAN transfer.
        string digest = new string('a', 64);
        var githubWithHash = newer with { Sha256 = digest };
        var hostSameVerified = new UpdateInfo("4.6.0", UpdateSource.HostPc, null, 67000000, null, digest);
        Assert.Equal(UpdateSource.HostPc, AppUpdater.PickBestUpdate(hostSameVerified, githubWithHash)!.Source);

        // Equal version with mismatched SHA-256 rejects Host PC in favor of GitHub.
        var hostTampered = new UpdateInfo("4.6.0", UpdateSource.HostPc, null, 67000000, null, new string('b', 64));
        Assert.Equal(UpdateSource.GitHub, AppUpdater.PickBestUpdate(hostTampered, githubWithHash)!.Source);

        // Newer GitHub beats older Host PC.
        var hostOlder = new UpdateInfo("4.5.1", UpdateSource.HostPc, null, 66000000, null);
        Assert.Equal(UpdateSource.GitHub, AppUpdater.PickBestUpdate(hostOlder, newer)!.Source);

        // PE header validation.
        string tmp = Path.Combine(Path.GetTempPath(), "lv-pe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            string validPe = Path.Combine(tmp, "ok.exe");
            byte[] peBytes = new byte[70000];
            peBytes[0] = (byte)'M';
            peBytes[1] = (byte)'Z';
            File.WriteAllBytes(validPe, peBytes);
            Assert.True(AppUpdater.VerifyPeExecutable(validPe));

            string htmlError = Path.Combine(tmp, "bad.exe");
            File.WriteAllText(htmlError, new string('<', 70000));
            Assert.False(AppUpdater.VerifyPeExecutable(htmlError));
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void V5UiFeatures_ToastOverlaySearchSoundboardAndMusicMute_WorkCleanly()
    {
        string work = Path.Combine(Path.GetTempPath(), "lv-v5-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        Environment.SetEnvironmentVariable("LANVOICE_SETTINGS_PATH", Path.Combine(work, "settings.json"));
        Environment.SetEnvironmentVariable("LANVOICE_DISABLE_AUTO_UPDATE", "1");

        MainWindowEndToEndTests.RunSta(async () =>
        {
            MainWindowEndToEndTests.EnsureApp();
            var window = new MainWindow
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -4000,
                Top = 0,
                ShowActivated = false
            };
            window.Show();
            var vm = (MainViewModel)window.DataContext;
            vm.SoundsEnabled = false;

            // Built-in soundboard clips generated automatically.
            Assert.True(vm.Soundboard.Clips.Count >= 4);

            // Personal music mute & volume toggle independently.
            vm.MusicVolumePercent = 80;
            Assert.Equal("80%", vm.MusicVolumeLabel);
            vm.ToggleMusicMute();
            Assert.True(vm.IsMusicMuted);
            Assert.Equal("🔇", vm.MusicMuteIcon);
            vm.ToggleMusicMute();
            Assert.False(vm.IsMusicMuted);

            // Toast notification window opens and closes cleanly.
            var toast = new Views.ToastNotificationWindow("Алекс", "А", Brushes.DodgerBlue, null, "Погнали в катку!", null);
            toast.Show();
            toast.Close();

            // Game overlay window opens and closes cleanly.
            var overlay = new Views.GameOverlayWindow(vm);
            overlay.Show();
            overlay.Close();

            // Chat search works.
            vm.SelectedInterface = vm.Interfaces.First(i => IPAddress.IsLoopback(i.Address));
            vm.PortInput = FreePort().ToString();
            await vm.CreateRoomAsync();
            Assert.True(vm.IsInRoom, vm.StatusMessage);

            vm.Chat.DraftText = "Секретный пароль от сервера майнкрафт";
            await vm.Chat.SendDraftAsync();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (vm.Chat.Messages.Count == 0 && DateTime.UtcNow < deadline)
                await Task.Delay(50);

            vm.Chat.OpenSearch();
            vm.Chat.SearchQuery = "майнкрафт";
            Assert.Equal("1 / 1", vm.Chat.SearchMatchesText);
            vm.Chat.CloseSearch();

            // Wave toggle works on live room host.
            Assert.False(vm.IsMusicWaveEnabled);
            await vm.ToggleMusicWaveAsync();
            var waveDeadline = DateTime.UtcNow.AddSeconds(5);
            while (!vm.IsMusicWaveEnabled && DateTime.UtcNow < waveDeadline)
                await Task.Delay(50);
            Assert.True(vm.IsMusicWaveEnabled);

            // Yandex Music link detection & title cleanup.
            Assert.True(Audio.RoomMusicHost.TryExtractYandexMusicLink("https://music.yandex.ru/album/12345/track/67890"));
            Assert.False(Audio.RoomMusicHost.TryExtractYandexMusicLink("https://www.youtube.com/watch?v=dQw4w9WgXcQ"));
            Assert.Equal("Кино — Группа крови", Audio.RoomMusicHost.CleanYandexTitle("Кино — Группа крови — Яндекс Музыка"));

            // Voice channels UI: create custom channel and drag/move peer into it.
            Assert.Single(vm.VoiceChannels);
            await using var guest = new VoiceClient();
            await guest.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, int.Parse(vm.PortInput), "Друг", vm.HostPasswordInput);
            var joinDeadline = DateTime.UtcNow.AddSeconds(5);
            while (vm.Participants.Count < 2 && DateTime.UtcNow < joinDeadline)
                await Task.Delay(50);

            await vm.CreateChannelAsync("Игровой");
            var chDeadline = DateTime.UtcNow.AddSeconds(5);
            while (vm.VoiceChannels.Count < 2 && DateTime.UtcNow < chDeadline)
                await Task.Delay(50);

            var gaming = vm.VoiceChannels.Single(c => c.Name == "Игровой");
            Assert.True(gaming.IsCurrentChannel);
            var guestItem = vm.Participants.Single(p => p.Nickname == "Друг");
            Assert.Equal(1, guestItem.ChannelId);

            await vm.MovePeerToChannelAsync(guestItem.PeerId, gaming.ChannelId);
            var moveDeadline = DateTime.UtcNow.AddSeconds(5);
            while (!gaming.Members.Any(m => m.PeerId == guestItem.PeerId) && DateTime.UtcNow < moveDeadline)
                await Task.Delay(50);
            Assert.Contains(gaming.Members, m => m.PeerId == guestItem.PeerId);

            await vm.LeaveRoomAsync();
            window.Close();
        }, TimeSpan.FromSeconds(45));
    }

    [Fact]
    public async Task GuestJoin_StartsMusicSubscriber_ChatDeleteRecalculatesHeaders_AndSecurityGuardsWork()
    {
        // AppUpdater rejects HostPc when SHA-256 disagrees with GitHub digest.
        var hostTampered = new UpdateInfo("5.2.0", UpdateSource.HostPc, null, 1000, null, new string('a', 64));
        var githubClean = new UpdateInfo("5.2.0", UpdateSource.GitHub, "https://example.com/LanVoice.exe", 1000, null, new string('b', 64));
        Assert.Equal(UpdateSource.GitHub, AppUpdater.PickBestUpdate(hostTampered, githubClean)!.Source);

        // RoomMusicHost SSRF filter blocks loopback, RFC1918 and Radmin VPN ranges.
        Assert.False(await Audio.RoomMusicHost.IsSafeExternalMediaUriAsync(new Uri("http://127.0.0.1/test.mp3"), CancellationToken.None));
        Assert.False(await Audio.RoomMusicHost.IsSafeExternalMediaUriAsync(new Uri("http://192.168.1.10/test.mp3"), CancellationToken.None));
        Assert.False(await Audio.RoomMusicHost.IsSafeExternalMediaUriAsync(new Uri("http://26.10.20.30/test.mp3"), CancellationToken.None));

        string work = Path.Combine(Path.GetTempPath(), "lv-reg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        Environment.SetEnvironmentVariable("LANVOICE_SETTINGS_PATH", Path.Combine(work, "settings.json"));
        Environment.SetEnvironmentVariable("LANVOICE_DISABLE_AUTO_UPDATE", "1");

        MainWindowEndToEndTests.RunSta(async () =>
        {
            MainWindowEndToEndTests.EnsureApp();
            await using var server = new RoomServer(IPAddress.Loopback, 0, password: "reg");
            await server.StartAsync();
            await using var host = new VoiceClient();
            await host.ConnectLocalAsync(server, "Host");

            var window = new MainWindow
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -4000,
                Top = 0,
                ShowActivated = false
            };
            window.Show();
            var vm = (MainViewModel)window.DataContext;
            vm.SoundsEnabled = false;
            vm.SelectedInterface = vm.Interfaces.First(i => IPAddress.IsLoopback(i.Address));
            vm.HostAddressInput = $"127.0.0.1:{server.BoundPort}";
            vm.JoinPasswordInput = "reg";
            vm.Nickname = "Guest";

            await vm.JoinRoomAsync();
            Assert.True(vm.IsInRoom, vm.StatusMessage);

            // L-01: Guest music subscriber must be active immediately after JoinRoomAsync.
            var musicSubField = typeof(MainViewModel).GetField("_musicSubCts", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            Assert.NotNull(musicSubField.GetValue(vm));

            // L-08a: Deleting the first message of a sender's group restores ShowHeader on the second message.
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var msg1 = new LanVoice.Core.Protocol.ChatMessageInfo(9001, 1, "Host", "First", nowMs);
            var msg2 = new LanVoice.Core.Protocol.ChatMessageInfo(9002, 1, "Host", "Second", nowMs + 1000);
            vm.Chat.OnMessage(msg1);
            vm.Chat.OnMessage(msg2);
            var item1 = vm.Chat.Messages.Single(m => m.MessageId == 9001);
            var item2 = vm.Chat.Messages.Single(m => m.MessageId == 9002);
            Assert.True(item1.ShowHeader);
            Assert.False(item2.ShowHeader);

            vm.Chat.OnMessageUpdated(msg1 with { IsDeleted = true });
            Assert.True(item2.ShowHeader);

            await vm.LeaveRoomAsync();
            window.Close();
        }, TimeSpan.FromSeconds(45));
    }
}
