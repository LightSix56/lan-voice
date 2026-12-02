using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using LanVoice.App.ViewModels;
using LanVoice.Core.Network;
using LanVoice.Core.Session;

namespace LanVoice.App.Tests;

public class ReconnectAndDiscoveryTests
{
    private static async Task WaitUntil(Func<bool> condition, string what, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Timed out waiting for: {what}");
            await Task.Delay(50);
        }
    }

    private static int FreePort(IPAddress address)
    {
        var l = new TcpListener(address, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>
    /// A real adapter address (like a Radmin/LAN IP): its beacons are broadcasts that reach every listener.
    /// Loopback is the fallback on machines without a network adapter.
    /// </summary>
    private static IPAddress RoomAddress() =>
        InterfaceSelector.DiscoverSystemInterfaces().Options
            .Where(o => !o.IsTunnelWarning && !IPAddress.IsLoopback(o.Address) && RoomBeacon.GetDirectedBroadcast(o.Address) != null)
            .Select(o => o.Address)
            .FirstOrDefault()
        ?? IPAddress.Loopback;

    [Fact]
    public void JoinFromRoomList_RememberedVolume_AndAutoReconnect()
    {
        string work = Path.Combine(Path.GetTempPath(), "LanVoiceUiTests", "reconnect-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        Environment.SetEnvironmentVariable("LANVOICE_SETTINGS_PATH", Path.Combine(work, "settings.json"));

        MainWindowEndToEndTests.RunSta(async () =>
        {
            MainWindowEndToEndTests.EnsureApp();
            var window = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, ShowActivated = false };
            window.Show();
            var vm = (MainViewModel)window.DataContext;
            vm.SoundsEnabled = false;
            vm.Nickname = "Гость";

            var address = RoomAddress();
            int port = FreePort(address);
            var server = new RoomServer(address, port);
            await server.StartAsync();
            var host = new VoiceClient();
            await host.ConnectLocalAsync(server, "Хозяин");

            // ---- the room shows up in "Комнаты в сети" (beacon -> listener on the standard port) ----
            await using (var beacon = new RoomBeacon(address, RoomBeacon.DefaultTargets(address), port,
                             () => ("Хозяин", 1), TimeSpan.FromMilliseconds(200)))
            {
                beacon.Start();
                await WaitUntil(() => vm.DiscoveredRooms.Any(r => r.Port == port), "room discovered");
                var room = vm.DiscoveredRooms.First(r => r.Port == port);
                Assert.Equal("Хозяин", room.HostNickname);
                await vm.JoinDiscoveredRoomAsync(room);
            }
            Assert.True(vm.IsInRoom, vm.StatusMessage);
            await WaitUntil(() => vm.Participants.Count == 2, "participants");

            // ---- per-user volume is remembered ----
            var hostItem = vm.Participants.Single(p => p.Nickname == "Хозяин");
            hostItem.VolumePercent = 50;
            vm.StopTimersAndFlushSettings();
            Assert.Contains("\"хозяин\": 50", File.ReadAllText(Path.Combine(work, "settings.json")));

            await host.SendChatAsync("сообщение до обрыва");
            await WaitUntil(() => vm.Chat.Messages.Count == 1, "chat before drop");

            // ---- host disappears, then comes back on the same address: client reconnects by itself ----
            await host.DisposeAsync();
            await server.DisposeAsync();
            await WaitUntil(() => vm.IsReconnecting, "reconnect started");
            Assert.False(vm.IsInRoom);

            await Task.Delay(1500);
            var server2 = new RoomServer(address, port);
            await server2.StartAsync();
            var host2 = new VoiceClient();
            await host2.ConnectLocalAsync(server2, "Хозяин");

            await WaitUntil(() => vm.IsInRoom, "reconnected", 15000);
            Assert.False(vm.IsReconnecting);
            await WaitUntil(() => vm.Participants.Count == 2, "participants after reconnect");
            Assert.Equal(50, vm.Participants.Single(p => p.Nickname == "Хозяин").VolumePercent, 1);
            Assert.Contains(vm.Chat.Messages, m => m.Text == "сообщение до обрыва"); // history kept across the drop

            await host2.SendChatAsync("после переподключения");
            await WaitUntil(() => vm.Chat.Messages.Any(m => m.Text == "после переподключения"), "chat after reconnect");

            // ---- leaving on purpose does not trigger reconnect ----
            await vm.LeaveRoomAsync();
            await Task.Delay(500);
            Assert.False(vm.IsReconnecting);

            await host2.DisposeAsync();
            await server2.DisposeAsync();
            window.Close();
        }, TimeSpan.FromSeconds(90));
    }

    [Fact]
    public void ParticipantViewItem_AllowsVolumeUpTo1000Percent()
    {
        float reported = 0f;
        var item = new ParticipantViewItem(
            new ParticipantSnapshot(2, "Friend", IsHost: false, IsMuted: false, IsSpeaking: false, Volume: 1.0f),
            isLocal: false,
            (_, vol) => reported = vol);

        item.VolumePercent = 1000f;
        Assert.Equal(1000f, item.VolumePercent);
        Assert.Equal(10.0f, reported);
        Assert.Equal("1000%", item.VolumeLabel);

        item.VolumePercent = 1500f;
        Assert.Equal(1000f, item.VolumePercent);
    }
}
