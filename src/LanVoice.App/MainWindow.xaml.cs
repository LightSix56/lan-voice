using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using LanVoice.App.Sharing;
using LanVoice.App.ViewModels;
using Microsoft.Win32;

namespace LanVoice.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private bool _chatAutoScroll = true;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel(Dispatcher);
        DataContext = _vm;

        ChatScroll.ScrollChanged += ChatScroll_ScrollChanged;
        _vm.Chat.MessageAdded += OnChatMessageAdded;
    }

    private void RefreshInterfaces_Click(object sender, RoutedEventArgs e) => _vm.RefreshInterfaces();
    private async void CreateRoom_Click(object sender, RoutedEventArgs e) => await _vm.CreateRoomAsync();
    private async void JoinRoom_Click(object sender, RoutedEventArgs e) => await _vm.JoinRoomAsync();
    private async void LeaveRoom_Click(object sender, RoutedEventArgs e) => await _vm.LeaveRoomAsync();
    private void CopyAddress_Click(object sender, RoutedEventArgs e) => _vm.CopyHostAddress();
    private async void ToggleMute_Click(object sender, RoutedEventArgs e) => await _vm.ToggleMuteAsync();
    private void ToggleDeafen_Click(object sender, RoutedEventArgs e) => _vm.ToggleDeafen();
    // Monitors may be plugged in/out at any time: refresh the list every time it is opened.
    private void Monitors_DropDownOpened(object? sender, EventArgs e) => _vm.RefreshMonitors();
    private async void ToggleShare_Click(object sender, RoutedEventArgs e) => await _vm.ToggleShareAsync();

    private void WatchStream_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ParticipantViewItem participant)
            _vm.WatchStream(participant);
    }

    // ---------------- Chat ----------------

    private async void SendChat_Click(object sender, RoutedEventArgs e)
    {
        await _vm.Chat.SendDraftAsync();
        ChatInput.Focus();
    }

    private async void ChatInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            await _vm.Chat.SendDraftAsync();
            return;
        }

        bool isPaste = (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) != 0) ||
                       (e.Key == Key.Insert && (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
        if (!isPaste)
            return;

        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                e.Handled = true;
                var files = Clipboard.GetFileDropList().Cast<string>().ToList();
                await _vm.Chat.SendFilesAsync(files);
            }
            else if (Clipboard.ContainsImage() && !Clipboard.ContainsText())
            {
                e.Handled = true;
                var image = Clipboard.GetImage();
                if (image != null)
                    await _vm.Chat.SendImageAsync(image);
            }
        }
        catch (ExternalException)
        {
            // Clipboard busy: fall back to the default text paste.
        }
    }

    private async void AttachFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Отправить файлы в чат",
            Multiselect = true,
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) == true)
            await _vm.Chat.SendFilesAsync(dialog.FileNames);
    }

    private void Chat_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = _vm.Chat.CanChat && e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Chat_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
        {
            e.Handled = true;
            await _vm.Chat.SendFilesAsync(paths.Where(File.Exists).Concat(paths.Where(Directory.Exists)).ToList());
        }
    }

    private void ChatScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // Stick to the bottom unless the user scrolled up to read history.
        if (e.ExtentHeightChange == 0)
            _chatAutoScroll = ChatScroll.VerticalOffset >= ChatScroll.ScrollableHeight - 40;
        else if (_chatAutoScroll)
            ChatScroll.ScrollToEnd();
    }

    private void OnChatMessageAdded(bool fromOther)
    {
        if (!fromOther)
            _chatAutoScroll = true;
        if (_chatAutoScroll)
            ChatScroll.ScrollToEnd();

        if (fromOther && !IsActive)
            FlashTaskbar();
    }

    private void FlashTaskbar()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var info = new NativeMethods.FLASHWINFO
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.FLASHWINFO>(),
            hwnd = hwnd,
            dwFlags = NativeMethods.FLASHW_ALL | NativeMethods.FLASHW_TIMERNOFG,
            uCount = 3,
            dwTimeout = 0
        };
        NativeMethods.FlashWindowEx(ref info);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        DataContext = null;
        _vm.StopTimersAndFlushSettings();
        Task.Run(() => _vm.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(1));
    }
}
