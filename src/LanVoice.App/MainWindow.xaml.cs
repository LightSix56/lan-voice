using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using LanVoice.App.Sharing;
using LanVoice.App.Stickers;
using LanVoice.App.ViewModels;
using Microsoft.Win32;

namespace LanVoice.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly System.Windows.Threading.DispatcherTimer _gifSearchDebounce;
    private bool _chatAutoScroll = true;
    private ChatMessageItem? _reactionTarget;
    private bool _gifsPrimed;
    private bool _sidebarCollapsed;
    private GridLength _savedStageHeight = new(280);

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel(Dispatcher)
        {
            IsWindowActive = () => IsActive && WindowState != WindowState.Minimized,
            FlashWindow = FlashTaskbar
        };
        DataContext = _vm;

        ChatScroll.ScrollChanged += ChatScroll_ScrollChanged;
        _vm.Chat.MessageAdded += OnChatMessageAdded;
        _vm.Chat.ScrollToRequested += item =>
        {
            if (MessageList.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement container)
                container.BringIntoView();
        };
        _vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.IsInRoom))
                UpdateStageVisibility();
        };
        UpdateStageVisibility();
        ReactionChoices.ItemsSource = ChatViewModel.QuickReactions.Concat(ChatViewModel.EmojiPalette.Take(36)).Distinct().ToList();
        _gifSearchDebounce = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(450)
        };
        _gifSearchDebounce.Tick += (_, _) =>
        {
            _gifSearchDebounce.Stop();
            _ = _vm.Gifs.SearchAsync(GifSearchBox.Text);
        };
    }

    // ---------------- Room / voice ----------------

    private void RefreshInterfaces_Click(object sender, RoutedEventArgs e) => _vm.RefreshInterfaces();

    private void ToggleSidebar_Click(object sender, RoutedEventArgs e)
    {
        _sidebarCollapsed = !_sidebarCollapsed;
        SidebarColumn.Width = _sidebarCollapsed ? new GridLength(0) : new GridLength(335);
        SidebarPanel.Visibility = _sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        var expandVis = _sidebarCollapsed ? Visibility.Visible : Visibility.Collapsed;
        ExpandSidebarStageBtn.Visibility = expandVis;
        ExpandSidebarChatBtn.Visibility = expandVis;
    }

    private void UpdateStageVisibility()
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(UpdateStageVisibility);
            return;
        }

        if (_vm.IsInRoom)
        {
            StageRow.MinHeight = 130;
            StageRow.Height = _savedStageHeight.Value > 0 ? _savedStageHeight : new GridLength(280);
            SplitterRow.Height = new GridLength(10);
        }
        else
        {
            if (StageRow.Height.IsAbsolute && StageRow.Height.Value >= 130)
                _savedStageHeight = StageRow.Height;
            StageRow.MinHeight = 0;
            StageRow.Height = new GridLength(0);
            SplitterRow.Height = new GridLength(0);
        }
    }
    private async void CreateRoom_Click(object sender, RoutedEventArgs e) => await _vm.CreateRoomAsync();
    private async void JoinRoom_Click(object sender, RoutedEventArgs e) => await _vm.JoinRoomAsync();
    private async void QuickConnect_Click(object sender, RoutedEventArgs e) => await _vm.QuickConnectAsync();
    private async void LeaveRoom_Click(object sender, RoutedEventArgs e) => await _vm.LeaveRoomAsync();
    private void CopyAddress_Click(object sender, RoutedEventArgs e) => _vm.CopyHostAddress();
    private void GeneratePassword_Click(object sender, RoutedEventArgs e) => _vm.GenerateRoomPassword();
    private void CopyPassword_Click(object sender, RoutedEventArgs e) => _vm.CopyRoomPassword();
    private void TogglePasswordVisibility_Click(object sender, RoutedEventArgs e) => _vm.ToggleActivePasswordVisibility();
    private async void ToggleMute_Click(object sender, RoutedEventArgs e) => await _vm.ToggleMuteAsync();
    private void ToggleDeafen_Click(object sender, RoutedEventArgs e) => _vm.ToggleDeafen();
    private async void ToggleShare_Click(object sender, RoutedEventArgs e) => await _vm.ToggleShareAsync();
    private void PttKey_Click(object sender, RoutedEventArgs e) => _vm.BeginPushToTalkKeyCapture();
    private void CancelReconnect_Click(object sender, RoutedEventArgs e) => _vm.CancelReconnect();

    private async void PickAvatar_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите аватар",
            Filter = "Изображения|*.png;*.jpg;*.jpeg;*.bmp;*.webp;*.gif",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
            await _vm.SetLocalAvatarFromFileAsync(dialog.FileName);
    }

    private async void ClearAvatar_Click(object sender, RoutedEventArgs e) => await _vm.ClearLocalAvatarAsync();

    private async void JoinDiscovered_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LanVoice.Core.Network.RoomAnnouncement room)
            await _vm.JoinDiscoveredRoomAsync(room);
    }

    // Windows and monitors come and go: refresh the list every time it is opened.
    private void CaptureTargets_DropDownOpened(object? sender, EventArgs e) => _vm.RefreshCaptureTargets();

    private void WatchStream_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ParticipantViewItem participant)
            _vm.WatchInlineStream(participant);
    }

    private void InlineStreamTile_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is InlineStreamViewItem stream)
        {
            _vm.ToggleFocusStream(stream);
            e.Handled = true;
        }
    }

    private void FocusedStream_Click(object sender, MouseButtonEventArgs e)
    {
        _vm.ToggleFocusStream(null);
        e.Handled = true;
    }

    private void CollapseFocusedStream_Click(object sender, RoutedEventArgs e) => _vm.ToggleFocusStream(null);

    private void InlineStreamMute_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is InlineStreamViewItem stream)
        {
            stream.ToggleMute();
            e.Handled = true;
        }
    }

    private void InlineStreamClose_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is InlineStreamViewItem stream)
        {
            _vm.CloseInlineStream(stream);
            e.Handled = true;
        }
    }

    private void ParticipantLocalMute_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ParticipantViewItem participant)
            participant.ToggleLocalMute();
    }

    // ---------------- Chat input ----------------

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

        if (e.Key == Key.Escape && _vm.Chat.CancelReplyOrEdit())
        {
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Up && ChatInput.Text.Length == 0 && _vm.Chat.BeginEditLast())
        {
            e.Handled = true;
            ChatInput.CaretIndex = ChatInput.Text.Length;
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
                var dropList = Clipboard.GetFileDropList();
                var files = dropList?.Cast<string>().Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
                if (files is { Count: > 0 })
                    await _vm.Chat.SendFilesAsync(files);
            }
            else if (TryExtractClipboardImageBytes(out byte[]? rawImageBytes, out string? rawExt))
            {
                e.Handled = true;
                await _vm.Chat.SendImageBytesAsync(rawImageBytes!, rawExt!);
            }
            else if (Clipboard.ContainsImage() && ShouldPreferClipboardImageOverText())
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
        catch (Exception ex)
        {
            _vm.Chat.SendErrorStatus($"Не удалось вставить из буфера обмена: {ex.Message}");
        }
    }

    private static bool TryExtractClipboardImageBytes(out byte[]? bytes, out string? ext)
    {
        bytes = null;
        ext = null;
        (string Format, string Ext)[] formats = [("PNG", ".png"), ("image/png", ".png"), ("GIF", ".gif"), ("image/gif", ".gif"), ("JFIF", ".jpg"), ("image/jpeg", ".jpg")];
        foreach (var (fmt, extension) in formats)
        {
            if (!Clipboard.ContainsData(fmt))
                continue;
            object? data = Clipboard.GetData(fmt);
            if (data is MemoryStream ms && ms.Length > 0)
            {
                bytes = ms.ToArray();
                ext = extension;
                return true;
            }
            if (data is byte[] arr && arr.Length > 0)
            {
                bytes = arr;
                ext = extension;
                return true;
            }
        }
        return false;
    }

    private static bool ShouldPreferClipboardImageOverText()
    {
        if (!Clipboard.ContainsText())
            return true;
        string text = Clipboard.GetText().Trim();
        if (text.Length == 0)
            return true;
        // Browsers often put the image URL in text alongside the copied bitmap.
        if (!text.Contains(' ') && !text.Contains('\n') &&
            (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
             text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    private async void AttachFile_Click(object sender, RoutedEventArgs e)
    {
        try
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
        catch (Exception ex)
        {
            _vm.Chat.SendErrorStatus($"Не удалось прикрепить файлы: {ex.Message}");
        }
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
        try
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
            {
                e.Handled = true;
                await _vm.Chat.SendFilesAsync(paths.Where(File.Exists).Concat(paths.Where(Directory.Exists)).ToList());
            }
        }
        catch (Exception ex)
        {
            _vm.Chat.SendErrorStatus($"Не удалось отправить перетащенные файлы: {ex.Message}");
        }
    }

    // ---------------- Emoji, stickers, reactions ----------------

    private void Picker_Click(object sender, RoutedEventArgs e)
    {
        _vm.Stickers.EnsureBuiltInPack();
        if (PickerTabs.SelectedItem == GifTab)
            PickerTabs.SelectedIndex = 1; // Stickers
        PickerPopup.IsOpen = !PickerPopup.IsOpen;
    }

    private void GifPicker_Click(object sender, RoutedEventArgs e)
    {
        PickerTabs.SelectedItem = GifTab;
        PickerPopup.IsOpen = true;
        if (!_gifsPrimed)
        {
            _gifsPrimed = true;
            _ = _vm.Gifs.SearchAsync(GifSearchBox.Text);
        }
        Dispatcher.BeginInvoke(() => GifSearchBox.Focus());
    }

    private void PickerTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PickerPopup.IsOpen && PickerTabs.SelectedItem == GifTab && !_gifsPrimed)
        {
            _gifsPrimed = true;
            _ = _vm.Gifs.SearchAsync(GifSearchBox.Text);
        }
    }

    private void GifSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _gifSearchDebounce.Stop();
        _gifSearchDebounce.Start();
    }

    private void GifSearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _gifSearchDebounce.Stop();
            _ = _vm.Gifs.SearchAsync(GifSearchBox.Text);
        }
    }

    private async void GifResult_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not GifSearchItem gif)
            return;
        PickerPopup.IsOpen = false;
        try
        {
            string localGif = await _vm.Gifs.DownloadForSendAsync(gif);
            await _vm.Chat.SendFilesAsync([localGif], deleteAfterUpload: true);
        }
        catch (Exception ex)
        {
            _vm.Chat.SendErrorStatus($"Не удалось отправить GIF: {ex.Message}");
        }
        ChatInput.Focus();
    }

    private void Emoji_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not string emoji)
            return;
        _vm.Chat.InsertEmoji(emoji, ChatInput.CaretIndex, out int caret);
        ChatInput.Focus();
        ChatInput.CaretIndex = caret;
    }

    private async void Sticker_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not StickerItem sticker)
            return;
        PickerPopup.IsOpen = false;
        await _vm.Chat.SendStickerAsync(sticker);
        ChatInput.Focus();
    }

    private void RemoveSticker_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is StickerItem sticker)
            _vm.Stickers.Remove(sticker);
    }

    private void AddSticker_Click(object sender, RoutedEventArgs e)
    {
        PickerPopup.IsOpen = false;
        var dialog = new OpenFileDialog
        {
            Title = "Добавить стикер",
            Filter = "Картинки|*.png;*.gif;*.jpg;*.jpeg;*.webp;*.bmp",
            Multiselect = true
        };
        if (dialog.ShowDialog(this) != true)
            return;

        foreach (var file in dialog.FileNames)
        {
            try { _vm.Stickers.Add(file); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Стикер не добавлен", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
        PickerPopup.IsOpen = true;
    }

    private void ReactionPicker_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ChatMessageItem item } button)
            return;
        _reactionTarget = item;
        ReactionPopup.PlacementTarget = button;
        ReactionPopup.IsOpen = true;
    }

    private void ReactionChoice_Click(object sender, RoutedEventArgs e)
    {
        ReactionPopup.IsOpen = false;
        if ((sender as FrameworkElement)?.DataContext is string emoji && _reactionTarget != null)
            _ = _vm.Chat.ToggleReactionAsync(_reactionTarget, emoji);
        _reactionTarget = null;
    }

    // ---------------- Scrolling & notifications ----------------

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
    }

    private void FlashTaskbar()
    {
        if (IsActive)
            return;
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
        Task.Run(() => _vm.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(1.5));
    }
}
