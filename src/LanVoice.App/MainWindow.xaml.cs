using System.ComponentModel;
using System.Windows;
using LanVoice.App.ViewModels;

namespace LanVoice.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel(Dispatcher);
        DataContext = _vm;
    }

    private void RefreshInterfaces_Click(object sender, RoutedEventArgs e) => _vm.RefreshInterfaces();
    private async void CreateRoom_Click(object sender, RoutedEventArgs e) => await _vm.CreateRoomAsync();
    private async void JoinRoom_Click(object sender, RoutedEventArgs e) => await _vm.JoinRoomAsync();
    private async void LeaveRoom_Click(object sender, RoutedEventArgs e) => await _vm.LeaveRoomAsync();
    private void CopyAddress_Click(object sender, RoutedEventArgs e) => _vm.CopyHostAddress();
    private async void ToggleMute_Click(object sender, RoutedEventArgs e) => await _vm.ToggleMuteAsync();
    private void ToggleDeafen_Click(object sender, RoutedEventArgs e) => _vm.ToggleDeafen();

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        DataContext = null;
        _vm.StopTimersAndFlushSettings();
        Task.Run(() => _vm.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(1));
    }
}
