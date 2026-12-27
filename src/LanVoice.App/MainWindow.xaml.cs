using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using LanVoice.App.Audio;
using LanVoice.App.Controls;
using LanVoice.App.Sharing;
using LanVoice.App.Stickers;
using LanVoice.App.ViewModels;
using LanVoice.App.Views;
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
    private const double MinStageHeight = 140;
    private const double MinChatHeight = 170;
    private const double SplitterHeight = 10;
    private GridLength _savedStageHeight = new(280);
    private readonly ToastNotificationManager _toasts = new();
    private SystemTrayIcon? _trayIcon;
    private GameOverlayWindow? _overlayWindow;
    private bool _forceExit;
    private Point _dragStartPoint;
    private ParticipantViewItem? _dragCandidate;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel(Dispatcher)
        {
            IsWindowActive = () => IsVisible && IsActive && WindowState != WindowState.Minimized,
            FlashWindow = FlashTaskbar
        };
        DataContext = _vm;

        PreviewKeyDown += MainWindow_PreviewKeyDown;
        _vm.Chat.IncomingNotification += OnIncomingToastNotification;
        _vm.OverlayToggled += UpdateOverlayVisibility;
        bool isTestRun = Environment.GetEnvironmentVariable("LANVOICE_DISABLE_TRAY") == "1" ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LANVOICE_SETTINGS_PATH"));
        if (!isTestRun)
        {
            try
            {
                _trayIcon = new SystemTrayIcon(
                    "LanVoice",
                    RestoreFromTray,
                    () => Dispatcher.BeginInvoke(async () => await _vm.ToggleMuteAsync()),
                    () => Dispatcher.BeginInvoke(_vm.ToggleDeafen),
                    () => Dispatcher.BeginInvoke(() => _vm.DoNotDisturb = !_vm.DoNotDisturb),
                    () => Dispatcher.BeginInvoke(ForceCloseFromTray),
                    () => (_vm.IsMuted, _vm.IsDeafened, _vm.DoNotDisturb));
            }
            catch { }
        }
        Loaded += (_, _) => UpdateOverlayVisibility(_vm.OverlayEnabled);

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
            {
                UpdateStageVisibility();
                UpdateOverlayVisibility(_vm.OverlayEnabled);
            }
            else if (args.PropertyName == nameof(MainViewModel.FocusedStream))
            {
                FocusedAnnotationCanvas.Clear();
            }
            else if (args.PropertyName is nameof(MainViewModel.AnnotationColorHex) or nameof(MainViewModel.IsDrawModeActive))
            {
                SyncFocusedDrawUi();
            }
        };
        FocusedAnnotationCanvas.StrokeSegmentProduced += (pts, colorHex) =>
        {
            if (_vm.FocusedStream is { } focused)
                _vm.SendStreamAnnotation(focused.PeerId, colorHex, pts);
        };
        FocusedAnnotationCanvas.VideoClicked += () => _vm.ToggleFocusStream(null);
        _vm.StreamAnnotationReceived += pkt =>
        {
            if (_vm.FocusedStream is { } focused && focused.PeerId == pkt.StreamPeerId)
                FocusedAnnotationCanvas.AddRemoteStroke(pkt.Points, pkt.ColorHex, pkt.FromNickname);
        };
        SyncFocusedDrawUi();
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
            StageRow.MinHeight = MinStageHeight;
            StageRow.Height = _savedStageHeight.Value > 0 ? _savedStageHeight : new GridLength(280);
            SplitterRow.Height = new GridLength(SplitterHeight);
            ClampStageRowHeight();
        }
        else
        {
            if (StageRow.Height.IsAbsolute && StageRow.Height.Value >= MinStageHeight)
                _savedStageHeight = StageRow.Height;
            StageRow.MaxHeight = double.PositiveInfinity;
            StageRow.MinHeight = 0;
            StageRow.Height = new GridLength(0);
            SplitterRow.Height = new GridLength(0);
        }
    }

    internal void ClampStageRowHeight()
    {
        if (!_vm.IsInRoom)
            return;

        double available = RightContentGrid.ActualHeight;
        if (available <= 0)
            return;

        double maxStage = Math.Max(MinStageHeight, available - SplitterHeight - MinChatHeight);
        StageRow.MaxHeight = maxStage;

        if (StageRow.Height.IsAbsolute)
        {
            double clamped = Math.Clamp(StageRow.Height.Value, MinStageHeight, maxStage);
            if (Math.Abs(StageRow.Height.Value - clamped) > 0.5)
                StageRow.Height = new GridLength(clamped);
            _savedStageHeight = StageRow.Height;
        }
    }

    private void RightContentGrid_SizeChanged(object sender, SizeChangedEventArgs e) => ClampStageRowHeight();

    private void StageChatSplitter_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e) =>
        ClampStageRowHeight();

    private void StageChatSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) =>
        ClampStageRowHeight();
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
    private void MuteHotkey_Click(object sender, RoutedEventArgs e) => _vm.BeginMuteHotkeyCapture();
    private void DeafenHotkey_Click(object sender, RoutedEventArgs e) => _vm.BeginDeafenHotkeyCapture();
    private void ToggleMicTest_Click(object sender, RoutedEventArgs e) => _vm.ToggleMicTest();
    private void CancelReconnect_Click(object sender, RoutedEventArgs e) => _vm.CancelReconnect();

    // ---------------- Music & Soundboard ----------------

    private async void MusicPlayPause_Click(object sender, RoutedEventArgs e) => await _vm.ToggleMusicPlayPauseAsync();
    private async void MusicSkip_Click(object sender, RoutedEventArgs e) => await _vm.SkipMusicAsync();
    private async void MusicStop_Click(object sender, RoutedEventArgs e) => await _vm.StopMusicAsync();
    private async void MusicWave_Click(object sender, RoutedEventArgs e) => await _vm.ToggleMusicWaveAsync();
    private void MusicMute_Click(object sender, RoutedEventArgs e) => _vm.ToggleMusicMute();
    private async void MusicAddUrl_Click(object sender, RoutedEventArgs e) => await _vm.AddMusicUrlAsync();

    private async void MusicRemoveTrack_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LanVoice.Core.Protocol.MusicTrackInfo track)
            await _vm.RemoveMusicTrackAsync(track.TrackId);
    }

    private void MusicFromWindow_Click(object sender, RoutedEventArgs e)
    {
        var windows = _vm.GetOpenWindowTargets();
        var menu = new ContextMenu();
        if (windows.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "Нет открытых окон", IsEnabled = false });
        }
        else
        {
            foreach (var win in windows)
            {
                var item = new MenuItem { Header = win.DisplayName };
                item.Click += async (_, _) => await _vm.StartWindowMusicCaptureAsync(win);
                menu.Items.Add(item);
            }
        }
        menu.PlacementTarget = MusicWindowBtn;
        menu.IsOpen = true;
    }

    private async void MusicUrlBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await _vm.AddMusicUrlAsync();
        }
    }

    private async void MusicAddFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Добавить музыку в очередь комнаты",
            Filter = "Аудио|*.mp3;*.wav;*.flac;*.ogg;*.m4a;*.wma",
            Multiselect = true,
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
        {
            foreach (string file in dialog.FileNames)
                await _vm.AddMusicFileAsync(file);
        }
    }

    private void Soundboard_Click(object sender, RoutedEventArgs e) => SoundboardPopup.IsOpen = !SoundboardPopup.IsOpen;
    private void SoundboardMute_Click(object sender, RoutedEventArgs e) => _vm.ToggleSoundboardMute();

    private async void SoundboardClip_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SoundboardClip clip)
            await _vm.PlaySoundboardClipAsync(clip);
    }

    private void AddSoundboardClip_Click(object sender, RoutedEventArgs e)
    {
        SoundboardPopup.IsOpen = false;
        var dialog = new OpenFileDialog
        {
            Title = "Добавить звук в саундборд (до 240 КБ)",
            Filter = "Аудио|*.mp3;*.wav;*.ogg;*.m4a",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
        {
            try { _vm.Soundboard.AddClip(dialog.FileName); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Саундборд", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
        SoundboardPopup.IsOpen = true;
    }

    private void RemoveSoundboardClip_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SoundboardClip clip)
            _vm.Soundboard.RemoveClip(clip);
    }

    // ---------------- Search, Pinned, Toast, Tray & Overlay ----------------

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            e.Handled = true;
            _vm.Chat.OpenSearch();
            Dispatcher.BeginInvoke(() => ChatSearchBox.Focus());
        }
    }

    private void ToggleChatSearch_Click(object sender, RoutedEventArgs e)
    {
        _vm.Chat.IsSearchOpen = !_vm.Chat.IsSearchOpen;
        if (_vm.Chat.IsSearchOpen)
            Dispatcher.BeginInvoke(() => ChatSearchBox.Focus());
    }

    private void ChatSearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                _vm.Chat.SearchPrev();
            else
                _vm.Chat.SearchNext();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _vm.Chat.CloseSearch();
            ChatInput.Focus();
        }
    }

    private void ChatSearchNext_Click(object sender, RoutedEventArgs e) => _vm.Chat.SearchNext();
    private void ChatSearchPrev_Click(object sender, RoutedEventArgs e) => _vm.Chat.SearchPrev();
    private void ChatSearchClose_Click(object sender, RoutedEventArgs e) => _vm.Chat.CloseSearch();
    private void PinnedBanner_Click(object sender, MouseButtonEventArgs e) => _vm.Chat.JumpToNextPinned();

    private void OnIncomingToastNotification(ChatMessageItem item, bool isMention)
    {
        if (!_vm.ShouldShowToast(isMention))
            return;
        string body = !string.IsNullOrWhiteSpace(item.Text)
            ? item.Text
            : item.IsSticker ? "Стикер" : item.IsImage ? $"📷 {item.FileName}" : $"📄 {item.FileName}";
        _toasts.Show(item.Nickname, item.Initials, item.NickBrush, item.AvatarImage, body, RestoreFromTray);
    }

    private void UpdateOverlayVisibility(bool enabled)
    {
        bool show = enabled && _vm.IsInRoom;
        if (show)
        {
            if (_overlayWindow == null)
                _overlayWindow = new GameOverlayWindow(_vm);
            if (!_overlayWindow.IsVisible)
                _overlayWindow.Show();
        }
        else if (_overlayWindow != null)
        {
            try { _overlayWindow.Close(); } catch { }
            _overlayWindow = null;
        }
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void ForceCloseFromTray()
    {
        _forceExit = true;
        Close();
    }
    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await _vm.CheckForUpdatesAsync(silent: false);
    private async void InstallUpdate_Click(object sender, RoutedEventArgs e) => await _vm.DownloadAndInstallUpdateAsync();
    private void DismissUpdate_Click(object sender, RoutedEventArgs e) => _vm.DismissUpdateBanner();

    private void PickReleasesFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Выберите папку с релизами LanVoice (например, dist)"
        };
        if (dialog.ShowDialog(this) == true)
            _vm.SetLocalReleasesFolder(dialog.FolderName);
    }

    private void ResetReleasesFolder_Click(object sender, RoutedEventArgs e) => _vm.SetLocalReleasesFolder(null);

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

    private void CollapseFocusedStream_Click(object sender, RoutedEventArgs e) => _vm.ToggleFocusStream(null);

    private void FocusedDrawMode_Click(object sender, RoutedEventArgs e)
    {
        _vm.IsDrawModeActive = !_vm.IsDrawModeActive;
        SyncFocusedDrawUi();
    }

    private void FocusedDrawColor_Click(object sender, RoutedEventArgs e)
    {
        _vm.CycleAnnotationColor();
        SyncFocusedDrawUi();
    }

    private void SyncFocusedDrawUi()
    {
        FocusedDrawModeButton.Background = _vm.IsDrawModeActive
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3B, 0x82, 0xF6))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x26, 0x30, 0x44));
        try
        {
            if (System.Windows.Media.ColorConverter.ConvertFromString(_vm.AnnotationColorHex) is System.Windows.Media.Color c)
                FocusedDrawColorDot.Fill = new System.Windows.Media.SolidColorBrush(c);
        }
        catch { }
    }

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

    private void InlineStreamPopOut_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is InlineStreamViewItem stream)
        {
            _vm.PopOutInlineStream(stream);
            e.Handled = true;
        }
    }

    private void ParticipantLocalMute_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ParticipantViewItem participant)
            participant.ToggleLocalMute();
    }

    // ---------------- Voice Channels & Drag-and-Drop ----------------

    private async void CreateChannel_Click(object sender, RoutedEventArgs e) => await _vm.CreateChannelAsync();

    private async void NewChannelBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await _vm.CreateChannelAsync();
        }
    }

    private async void ChannelHeader_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is VoiceChannelViewItem ch)
        {
            e.Handled = true;
            await _vm.JoinChannelAsync(ch.ChannelId);
        }
    }

    private async void ChannelJoinMenu_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is VoiceChannelViewItem ch)
            await _vm.JoinChannelAsync(ch.ChannelId);
    }

    private async void ChannelRename_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not VoiceChannelViewItem ch)
            return;

        string? newName = PromptTextDialog("Переименовать канал", "Новое название канала:", ch.Name);
        if (!string.IsNullOrWhiteSpace(newName))
            await _vm.RenameChannelAsync(ch.ChannelId, newName);
    }

    private async void ChannelDelete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is VoiceChannelViewItem ch)
            await _vm.DeleteChannelAsync(ch.ChannelId);
    }

    private void ParticipantDrag_MouseDown(object sender, MouseButtonEventArgs e)
    {
        // Do not hijack drags on sliders or buttons inside the participant tile.
        if (e.OriginalSource is DependencyObject dep && IsInsideInteractiveControl(dep))
        {
            _dragCandidate = null;
            return;
        }
        if ((sender as FrameworkElement)?.DataContext is ParticipantViewItem p && _vm.CanDragParticipant(p))
        {
            _dragStartPoint = e.GetPosition(null);
            _dragCandidate = p;
        }
        else
        {
            _dragCandidate = null;
        }
    }

    private void ParticipantDrag_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragCandidate == null)
            return;

        var pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var participant = _dragCandidate;
        _dragCandidate = null;
        try
        {
            var data = new DataObject("LanVoiceParticipant", participant);
            DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Move);
        }
        catch { }
    }

    private static bool IsInsideInteractiveControl(DependencyObject dep)
    {
        var cur = dep;
        while (cur != null)
        {
            if (cur is System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.Thumb or Slider or TextBox)
                return true;
            cur = System.Windows.Media.VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void Channel_DragEnter(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent("LanVoiceParticipant") && (sender as FrameworkElement)?.DataContext is VoiceChannelViewItem ch)
            ch.IsDropTarget = true;
    }

    private void Channel_DragLeave(object sender, DragEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is VoiceChannelViewItem ch)
            ch.IsDropTarget = false;
    }

    private void Channel_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent("LanVoiceParticipant"))
        {
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
        }
    }

    private async void Channel_Drop(object sender, DragEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not VoiceChannelViewItem ch)
            return;
        ch.IsDropTarget = false;
        if (e.Data.GetData("LanVoiceParticipant") is ParticipantViewItem participant)
        {
            e.Handled = true;
            await _vm.MovePeerToChannelAsync(participant.PeerId, ch.ChannelId);
        }
    }

    private void ParticipantContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu || menu.DataContext is not ParticipantViewItem participant)
            return;

        var moveRoot = menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Name == "MoveToChannelMenu");
        if (moveRoot == null)
            return;

        moveRoot.Items.Clear();
        bool canMove = _vm.CanDragParticipant(participant) && _vm.VoiceChannels.Count > 1;
        moveRoot.Visibility = canMove ? Visibility.Visible : Visibility.Collapsed;
        if (!canMove)
            return;

        foreach (var ch in _vm.VoiceChannels)
        {
            if (ch.ChannelId == participant.ChannelId)
                continue;
            var item = new MenuItem { Header = $"🔊 {ch.Name}", Tag = ch.ChannelId };
            int targetChId = ch.ChannelId;
            ushort targetPeerId = participant.PeerId;
            item.Click += async (_, _) => await _vm.MovePeerToChannelAsync(targetPeerId, targetChId);
            moveRoot.Items.Add(item);
        }
        if (moveRoot.Items.Count == 0)
            moveRoot.Visibility = Visibility.Collapsed;
    }

    private string? PromptTextDialog(string title, string label, string initialValue)
    {
        var dlg = new Window
        {
            Title = title,
            Width = 340,
            Height = 148,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x16, 0x1B, 0x24)),
            Foreground = System.Windows.Media.Brushes.White
        };

        var box = new TextBox { Text = initialValue, Margin = new Thickness(0, 6, 0, 10), MaxLength = 28 };
        string? result = null;
        var okBtn = new Button { Content = "Сохранить", IsDefault = true, Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 0, 6, 0) };
        var cancelBtn = new Button { Content = "Отмена", IsCancel = true, Padding = new Thickness(12, 5, 12, 5) };
        okBtn.Click += (_, _) => { result = box.Text.Trim(); dlg.DialogResult = true; };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(okBtn);
        buttons.Children.Add(cancelBtn);

        var root = new StackPanel { Margin = new Thickness(14) };
        root.Children.Add(new TextBlock { Text = label, Foreground = System.Windows.Media.Brushes.LightGray, FontSize = 12 });
        root.Children.Add(box);
        root.Children.Add(buttons);
        dlg.Content = root;
        dlg.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };

        return dlg.ShowDialog() == true ? result : null;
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
        if (!_forceExit && _trayIcon != null && _vm.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
        _toasts.CloseAll();
        if (_overlayWindow != null)
        {
            try { _overlayWindow.Close(); } catch { }
            _overlayWindow = null;
        }
        _trayIcon?.Dispose();
        _trayIcon = null;
        DataContext = null;
        _vm.StopTimersAndFlushSettings();
        Task.Run(() => _vm.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(5));
    }
}
