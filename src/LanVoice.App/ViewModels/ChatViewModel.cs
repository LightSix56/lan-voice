using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LanVoice.App.Audio;
using LanVoice.App.Controls;
using LanVoice.App.Sharing;
using LanVoice.App.Stickers;
using LanVoice.Core.Protocol;
using LanVoice.Core.Session;

namespace LanVoice.App.ViewModels;

public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;

    public RelayCommand(Action<object?> execute) => _execute = execute;

    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => _execute(parameter);
}

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}

public static class Palette
{
    private static readonly Brush[] NickBrushes =
    [
        Freeze(Color.FromRgb(0x60, 0xA5, 0xFA)),
        Freeze(Color.FromRgb(0xF4, 0x72, 0xB6)),
        Freeze(Color.FromRgb(0x34, 0xD3, 0x99)),
        Freeze(Color.FromRgb(0xFB, 0xBF, 0x24)),
        Freeze(Color.FromRgb(0xA7, 0x8B, 0xFA)),
        Freeze(Color.FromRgb(0xF8, 0x71, 0x71)),
        Freeze(Color.FromRgb(0x2D, 0xD4, 0xBF)),
        Freeze(Color.FromRgb(0xFD, 0xBA, 0x74))
    ];

    public static Brush ForPeer(ushort peerId) => NickBrushes[peerId % NickBrushes.Length];

    public static string Initials(string nickname)
    {
        var parts = nickname.Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
            return (char.ToUpperInvariant(parts[0][0]).ToString() + char.ToUpperInvariant(parts[1][0])).Trim();
        return nickname.Length == 0 ? "?" : char.ToUpperInvariant(nickname[0]).ToString();
    }

    private static Brush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}

public sealed class ReactionView : ObservableObject
{
    public ReactionView(string emoji, int count, bool isMine)
    {
        Emoji = emoji;
        Count = count;
        IsMine = isMine;
    }

    public string Emoji { get; }
    public int Count { get; }
    public bool IsMine { get; }
    public string Label => $"{Emoji} {Count}";
}

public sealed class ChatMessageItem : ObservableObject
{
    private readonly ChatViewModel _owner;
    private ChatMessageInfo _info;
    private string? _imagePath;
    private string? _localPath;
    private bool _isTransferring;
    private double _progress;
    private string _transferText = "";
    private bool _isHighlighted;
    private bool _showHeader;
    private ImageSource? _avatarImage;

    public ChatMessageItem(ChatViewModel owner, ChatMessageInfo info, bool isOwn, bool showHeader, bool isMention, string? replyAuthor, string? replyText, int epoch = 0, ImageSource? avatarImage = null)
    {
        _owner = owner;
        Epoch = epoch;
        _info = info;
        IsOwn = isOwn;
        _showHeader = showHeader;
        IsMention = isMention;
        ReplyAuthor = replyAuthor;
        ReplyText = replyText;
        _avatarImage = avatarImage;
        TimeText = DateTimeOffset.FromUnixTimeMilliseconds(info.TimestampUnixMs).ToLocalTime().ToString("HH:mm");
        NickBrush = Palette.ForPeer(info.FromPeerId);
        Initials = Palette.Initials(info.Nickname);
        RebuildReactions();

        ReplyCommand = new RelayCommand(_ => _owner.BeginReply(this));
        EditCommand = new RelayCommand(_ => _owner.BeginEdit(this));
        DeleteCommand = new RelayCommand(_ => _ = _owner.DeleteAsync(this));
        ReactCommand = new RelayCommand(p => { if (p is string e) _ = _owner.ToggleReactionAsync(this, e); });
        ToggleReactionCommand = new RelayCommand(p => { if (p is ReactionView r) _ = _owner.ToggleReactionAsync(this, r.Emoji); });
        CopyCommand = new RelayCommand(_ => _owner.CopyText(this));
        SaveStickerCommand = new RelayCommand(_ => _owner.SaveAsSticker(this));
        DownloadCommand = new RelayCommand(_ => _ = _owner.DownloadAsync(this));
        OpenCommand = new RelayCommand(_ => _owner.Open(this));
        ShowInFolderCommand = new RelayCommand(_ => _owner.ShowInFolder(this));
        JumpToReplyCommand = new RelayCommand(_ => _owner.JumpTo(_info.ReplyToId));
        PinCommand = new RelayCommand(_ => _ = _owner.TogglePinAsync(this));
    }

    public ChatMessageInfo Info => _info;
    public long MessageId => _info.MessageId;

    /// <summary>Room generation the message belongs to (ids restart when the host restarts the room).</summary>
    public int Epoch { get; }
    public ushort FromPeerId => _info.FromPeerId;
    public bool IsOwn { get; }
    public bool ShowHeader
    {
        get => _showHeader;
        set => Set(ref _showHeader, value);
    }
    public bool IsMention { get; }
    public string Nickname => _info.Nickname;
    public string Initials { get; }
    public ImageSource? AvatarImage
    {
        get => _avatarImage;
        set
        {
            if (Set(ref _avatarImage, value))
                OnPropertyChanged(nameof(HasAvatarImage));
        }
    }
    public bool HasAvatarImage => _avatarImage != null;
    public string Text => _info.Text;
    public bool HasText => !string.IsNullOrEmpty(_info.Text);
    public bool IsEdited => _info.IsEdited;
    public bool IsPinned => _info.IsPinned;
    public bool CanPin => IsOwn || _owner.IsHost;
    public string PinMenuText => IsPinned ? "📌 Открепить" : "📌 Закрепить";
    public string TimeText { get; }
    public Brush NickBrush { get; }
    public IEnumerable<string> MentionNames => _owner.MentionNames;

    public string? ReplyAuthor { get; }
    public string? ReplyText { get; }
    public bool HasReply => ReplyAuthor != null;

    public ObservableCollection<ReactionView> Reactions { get; } = [];
    public bool HasReactions => Reactions.Count > 0;

    public bool CanEdit => IsOwn;
    public bool CanDelete => IsOwn || _owner.IsHost;

    public ChatAttachment? Attachment => _info.Attachment;
    public bool HasAttachment => _info.Attachment != null;
    public bool IsSticker => _info.Attachment?.IsSticker == true;
    public bool IsImage => _info.Attachment?.IsImage == true;
    public string FileName => _info.Attachment?.FileName ?? "";
    public string SizeText => _info.Attachment == null ? "" : FormatSize(_info.Attachment.FileSize);

    /// <summary>Downloaded picture (cache) shown inline: animated if it is a GIF.</summary>
    public string? ImagePath
    {
        get => _imagePath;
        set
        {
            if (Set(ref _imagePath, value))
            {
                OnPropertyChanged(nameof(HasImagePreview));
                OnPropertyChanged(nameof(HasStickerPreview));
                OnPropertyChanged(nameof(ShowFileCard));
            }
        }
    }

    public bool HasImagePreview => _imagePath != null && !IsSticker;
    public bool HasStickerPreview => _imagePath != null && IsSticker;
    public bool ShowFileCard => HasAttachment && _imagePath == null && !(IsSticker && _isTransferring);

    public string? LocalPath
    {
        get => _localPath;
        set
        {
            if (Set(ref _localPath, value))
            {
                OnPropertyChanged(nameof(IsDownloaded));
                OnPropertyChanged(nameof(CanDownload));
            }
        }
    }

    public bool IsDownloaded => _localPath != null;
    public bool CanDownload => !IsDownloaded && !_isTransferring;

    public bool IsTransferring
    {
        get => _isTransferring;
        set
        {
            if (Set(ref _isTransferring, value))
            {
                OnPropertyChanged(nameof(CanDownload));
                OnPropertyChanged(nameof(ShowFileCard));
            }
        }
    }

    public double Progress
    {
        get => _progress;
        set => Set(ref _progress, value);
    }

    public string TransferText
    {
        get => _transferText;
        set => Set(ref _transferText, value);
    }

    /// <summary>Briefly set when the user jumps to this message from a reply.</summary>
    public bool IsHighlighted
    {
        get => _isHighlighted;
        set => Set(ref _isHighlighted, value);
    }

    public ICommand ReplyCommand { get; }
    public ICommand EditCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand ReactCommand { get; }
    public ICommand ToggleReactionCommand { get; }
    public ICommand CopyCommand { get; }
    public ICommand SaveStickerCommand { get; }
    public ICommand DownloadCommand { get; }
    public ICommand OpenCommand { get; }
    public ICommand ShowInFolderCommand { get; }
    public ICommand JumpToReplyCommand { get; }
    public ICommand PinCommand { get; }
    public IReadOnlyList<string> QuickReactions => ChatViewModel.QuickReactions;

    public void Update(ChatMessageInfo info)
    {
        _info = info;
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(HasText));
        OnPropertyChanged(nameof(IsEdited));
        OnPropertyChanged(nameof(IsPinned));
        OnPropertyChanged(nameof(PinMenuText));
        RebuildReactions();
    }

    private void RebuildReactions()
    {
        Reactions.Clear();
        foreach (var r in _info.Reactions ?? [])
            Reactions.Add(new ReactionView(r.Emoji, r.PeerIds.Count, r.PeerIds.Contains(_owner.LocalPeerId)));
        OnPropertyChanged(nameof(HasReactions));
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} Б",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} КБ",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} МБ",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} ГБ"
    };
}

public sealed class UploadItem : ObservableObject
{
    private double _progress;
    private string _statusText = "Ожидание…";
    private bool _isFailed;

    public UploadItem(string fileName, long size)
    {
        FileName = fileName;
        SizeText = ChatMessageItem.FormatSize(size);
    }

    public string FileName { get; }
    public string SizeText { get; }

    public double Progress
    {
        get => _progress;
        set => Set(ref _progress, value);
    }

    public string StatusText
    {
        get => _statusText;
        set => Set(ref _statusText, value);
    }

    public bool IsFailed
    {
        get => _isFailed;
        set => Set(ref _isFailed, value);
    }
}

public sealed class ChatViewModel : ObservableObject, IDisposable
{
    public const long AutoDownloadImageLimit = 25L * 1024 * 1024;
    public const int MaxMessagesInView = 200;
    private static readonly Guid DownloadsFolderId = new("374DE290-123F-4565-9164-39C4925E467B");

    public static readonly IReadOnlyList<string> QuickReactions =
        ["👍", "❤️", "😂", "😮", "😢", "🔥", "🎉", "👀", "💯", "✅", "❌", "🤝"];

    public static readonly IReadOnlyList<string> EmojiPalette =
    [
        "😀", "😁", "😂", "🤣", "😃", "😄", "😅", "😆", "😉", "😊", "😋", "😎", "😍", "😘", "🥰", "🙂",
        "🤗", "🤩", "🤔", "🤨", "😐", "😑", "😶", "🙄", "😏", "😣", "😥", "😮", "🤐", "😯", "😪", "😫",
        "🥱", "😴", "😌", "😛", "😜", "😝", "🤤", "😒", "😓", "😔", "😕", "🙃", "🤑", "😲", "🙁", "😖",
        "😞", "😟", "😤", "😢", "😭", "😦", "😧", "😨", "😩", "🤯", "😬", "😰", "😱", "🥵", "🥶", "😳",
        "🤪", "😵", "🥴", "😠", "😡", "🤬", "😷", "🤒", "🤕", "🤢", "🤮", "🤧", "😇", "🥳", "🥺", "🤠",
        "🤡", "🤥", "🤫", "🤭", "🧐", "🤓", "😈", "👿", "👹", "💀", "👻", "👽", "🤖", "💩", "😺", "🙈",
        "👍", "👎", "👌", "✌️", "🤞", "🤟", "🤘", "👋", "👏", "🙌", "🙏", "💪", "🤝", "👀", "🧠", "❤️",
        "🧡", "💛", "💚", "💙", "💜", "🖤", "💔", "💯", "💢", "💥", "💫", "💦", "🔥", "✨", "⭐", "🎉",
        "🎮", "🕹️", "🎧", "🎵", "🏆", "🥇", "⚽", "🍕", "🍔", "🍺", "☕", "🍿", "✅", "❌", "❓", "❗"
    ];

    private readonly VoiceClient _client;
    private readonly Dispatcher _dispatcher;
    private readonly Action<string> _setStatus;
    private readonly Action<SoundEffect> _playSound;
    private readonly Func<bool> _isWindowActive;
    private readonly Action _flash;
    private readonly SemaphoreSlim _uploadSlots = new(2, 2);
    private readonly string _cacheDir = Path.Combine(Path.GetTempPath(), "LanVoice", $"cache-{Environment.ProcessId}");
    private readonly string _outgoingDir = Path.Combine(Path.GetTempPath(), "LanVoice", "outgoing");
    private int _disposed;
    private readonly Dictionary<ushort, (string Nick, DateTime Until)> _typing = new();
    private readonly DispatcherTimer _typingTimer;
    private CancellationTokenSource _roomCts = new();
    private DateTime _quietUntilUtc = DateTime.MinValue;
    private string _draftText = "";
    private bool _canChat;
    private string _typingText = "";
    private ChatMessageItem? _replyTarget;
    private ChatMessageItem? _editTarget;
    private IReadOnlyList<string> _mentionNames = [];
    private readonly HashSet<long> _seenIds = [];
    private readonly Dictionary<ushort, ImageSource?> _peerAvatars = new();
    private string? _roomId;
    private int _epoch;

    public ChatViewModel(
        VoiceClient client,
        Dispatcher dispatcher,
        Action<string> setStatus,
        StickerLibrary stickers,
        Action<SoundEffect> playSound,
        Func<bool> isWindowActive,
        Action flash)
    {
        _client = client;
        _dispatcher = dispatcher;
        _setStatus = setStatus;
        Stickers = stickers;
        _playSound = playSound;
        _isWindowActive = isWindowActive;
        _flash = flash;

        _typingTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(700) };
        _typingTimer.Tick += (_, _) => RefreshTyping();

        CancelReplyOrEditCommand = new RelayCommand(_ => CancelReplyOrEdit());
        SendStickerCommand = new RelayCommand(p => { if (p is StickerItem s) _ = SendStickerAsync(s); });
        RemoveStickerCommand = new RelayCommand(p => { if (p is StickerItem s) Stickers.Remove(s); });
    }

    public ObservableCollection<ChatMessageItem> Messages { get; } = [];
    public ObservableCollection<UploadItem> Uploads { get; } = [];
    public StickerLibrary Stickers { get; }
    public IReadOnlyList<string> Emoji => EmojiPalette;

    public ICommand CancelReplyOrEditCommand { get; }
    public ICommand SendStickerCommand { get; }
    public ICommand RemoveStickerCommand { get; }

    /// <summary>Raised on the UI thread after a message is appended (bool = from someone else).</summary>
    public event Action<bool>? MessageAdded;

    /// <summary>Asks the view to scroll a message into view.</summary>
    public event Action<ChatMessageItem>? ScrollToRequested;

    /// <summary>Raised on the UI thread for incoming non-own messages (after quiet history window) for toast popups.</summary>
    public event Action<ChatMessageItem, bool>? IncomingNotification;

    // ---------------- Search & Pinned Messages ----------------

    private bool _isSearchOpen;
    private string _searchQuery = "";
    private List<ChatMessageItem> _searchMatches = [];
    private int _searchIndex = -1;
    private int _pinnedCycleIndex;

    public bool IsSearchOpen
    {
        get => _isSearchOpen;
        set
        {
            if (Set(ref _isSearchOpen, value) && !value)
                SearchQuery = "";
        }
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (Set(ref _searchQuery, value))
                RecomputeSearchMatches(jumpToLast: true);
        }
    }

    public string SearchMatchesText => string.IsNullOrWhiteSpace(_searchQuery)
        ? ""
        : _searchMatches.Count == 0
            ? "0 совпадений"
            : $"{_searchIndex + 1} / {_searchMatches.Count}";

    public void OpenSearch() => IsSearchOpen = true;

    public void CloseSearch() => IsSearchOpen = false;

    public void SearchNext()
    {
        if (_searchMatches.Count == 0) return;
        _searchIndex = (_searchIndex + 1) % _searchMatches.Count;
        OnPropertyChanged(nameof(SearchMatchesText));
        HighlightAndScroll(_searchMatches[_searchIndex]);
    }

    public void SearchPrev()
    {
        if (_searchMatches.Count == 0) return;
        _searchIndex = (_searchIndex - 1 + _searchMatches.Count) % _searchMatches.Count;
        OnPropertyChanged(nameof(SearchMatchesText));
        HighlightAndScroll(_searchMatches[_searchIndex]);
    }

    private void RecomputeSearchMatches(bool jumpToLast)
    {
        string q = _searchQuery.Trim();
        if (q.Length == 0)
        {
            _searchMatches = [];
            _searchIndex = -1;
            OnPropertyChanged(nameof(SearchMatchesText));
            return;
        }

        _searchMatches = Messages.Where(m =>
            m.Text.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            m.Nickname.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            m.FileName.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        _searchIndex = _searchMatches.Count > 0 ? (jumpToLast ? _searchMatches.Count - 1 : 0) : -1;
        OnPropertyChanged(nameof(SearchMatchesText));
        if (_searchIndex >= 0)
            HighlightAndScroll(_searchMatches[_searchIndex]);
    }

    private void HighlightAndScroll(ChatMessageItem target)
    {
        ScrollToRequested?.Invoke(target);
        target.IsHighlighted = true;
        _ = Task.Delay(1600).ContinueWith(_ => _dispatcher.BeginInvoke(() => target.IsHighlighted = false));
    }

    public List<ChatMessageItem> PinnedMessages => Messages.Where(m => m.IsPinned).ToList();
    public bool HasPinnedMessages => Messages.Any(m => m.IsPinned);

    public string PinnedBannerText
    {
        get
        {
            var pinned = PinnedMessages;
            if (pinned.Count == 0) return "";
            var shown = pinned[Math.Clamp(_pinnedCycleIndex, 0, pinned.Count - 1)];
            string countSuffix = pinned.Count > 1 ? $" ({_pinnedCycleIndex + 1}/{pinned.Count})" : "";
            return $"📌 {shown.Nickname}: {Preview(shown.Info)}{countSuffix}";
        }
    }

    public void JumpToNextPinned()
    {
        var pinned = PinnedMessages;
        if (pinned.Count == 0) return;
        if (_pinnedCycleIndex >= pinned.Count)
            _pinnedCycleIndex = 0;
        var target = pinned[_pinnedCycleIndex];
        HighlightAndScroll(target);
        _pinnedCycleIndex = (_pinnedCycleIndex + 1) % pinned.Count;
        RefreshPinnedBanner();
    }

    public async Task TogglePinAsync(ChatMessageItem item)
    {
        if (!_canChat || !item.CanPin) return;
        try { await _client.TogglePinAsync(item.MessageId); }
        catch (Exception ex) { _setStatus($"Не удалось закрепить сообщение: {ex.Message}"); }
    }

    private void RefreshPinnedBanner()
    {
        OnPropertyChanged(nameof(HasPinnedMessages));
        OnPropertyChanged(nameof(PinnedBannerText));
    }

    public ushort LocalPeerId => _client.LocalPeerId;
    public bool IsHost { get; set; }
    public string LocalNickname { get; set; } = "";

    public IReadOnlyList<string> MentionNames
    {
        get => _mentionNames;
        set => _mentionNames = value;
    }

    public string DraftText
    {
        get => _draftText;
        set
        {
            if (Set(ref _draftText, value) && !string.IsNullOrWhiteSpace(value) && _canChat && _editTarget == null)
                _ = _client.NotifyTypingAsync();
        }
    }

    public bool CanChat
    {
        get => _canChat;
        set
        {
            if (Set(ref _canChat, value))
            {
                OnPropertyChanged(nameof(ChatPlaceholder));
                if (!value)
                {
                    CancelReplyOrEdit();
                    _typing.Clear();
                    RefreshTyping();
                }
            }
        }
    }

    public string ChatPlaceholder => !_canChat
        ? "Чат доступен после входа в комнату"
        : _editTarget != null
            ? "Изменение сообщения… (Enter — сохранить, Esc — отмена)"
            : "Сообщение… (Enter — отправить, ↑ — изменить последнее, Ctrl+V — картинка)";

    public string TypingText
    {
        get => _typingText;
        private set
        {
            if (Set(ref _typingText, value))
                OnPropertyChanged(nameof(HasTyping));
        }
    }

    public bool HasTyping => _typingText.Length > 0;

    public ChatMessageItem? ReplyTarget
    {
        get => _replyTarget;
        private set
        {
            if (Set(ref _replyTarget, value))
            {
                OnPropertyChanged(nameof(HasComposerBanner));
                OnPropertyChanged(nameof(ComposerBannerText));
            }
        }
    }

    public ChatMessageItem? EditTarget
    {
        get => _editTarget;
        private set
        {
            if (Set(ref _editTarget, value))
            {
                OnPropertyChanged(nameof(HasComposerBanner));
                OnPropertyChanged(nameof(ComposerBannerText));
                OnPropertyChanged(nameof(ChatPlaceholder));
            }
        }
    }

    public bool HasComposerBanner => _replyTarget != null || _editTarget != null;

    public string ComposerBannerText => _editTarget != null
        ? "✏ Изменение сообщения"
        : _replyTarget != null
            ? $"↩ Ответ {_replyTarget.Nickname}: {Preview(_replyTarget.Info)}"
            : "";

    // ---------------- Incoming ----------------

    public void SyncPeerAvatars(IReadOnlyList<ParticipantSnapshot> snapshots)
    {
        foreach (var snap in snapshots)
        {
            var img = AvatarHelper.Decode(snap.AvatarBase64);
            if (_peerAvatars.TryGetValue(snap.PeerId, out var prev) && ReferenceEquals(prev, img))
                continue;
            _peerAvatars[snap.PeerId] = img;
            foreach (var msg in Messages)
            {
                if (msg.Epoch == _epoch && msg.FromPeerId == snap.PeerId)
                    msg.AvatarImage = img;
            }
        }
    }

    /// <summary>Must be called on the UI thread.</summary>
    public void OnMessage(ChatMessageInfo info)
    {
        if (!_seenIds.Add(info.MessageId))
            return;

        var prev = Messages.Count > 0 ? Messages[^1].Info : null;
        bool showHeader = prev == null ||
                          prev.FromPeerId != info.FromPeerId ||
                          info.TimestampUnixMs - prev.TimestampUnixMs > 5 * 60 * 1000 ||
                          info.ReplyToId != null;
        bool isOwn = info.FromPeerId == _client.LocalPeerId;
        bool isMention = !isOwn && ChatMarkup.Mentions(info.Text, LocalNickname);

        string? replyAuthor = null, replyText = null;
        if (info.ReplyToId is long replyId)
        {
            var original = Find(replyId);
            replyAuthor = original?.Nickname ?? "…";
            replyText = original != null ? Preview(original.Info) : "сообщение недоступно";
        }

        _peerAvatars.TryGetValue(info.FromPeerId, out var avatar);
        var item = new ChatMessageItem(this, info, isOwn, showHeader, isMention, replyAuthor, replyText, _epoch, avatar);
        Messages.Add(item);
        bool trimmed = false;
        while (Messages.Count > MaxMessagesInView)
        {
            Messages.RemoveAt(0);
            trimmed = true;
        }
        if (trimmed)
            RecalculateHeaders();

        if (_typing.Remove(info.FromPeerId))
            RefreshTyping();

        if (info.Attachment is { IsImage: true } att && att.FileSize <= AutoDownloadImageLimit)
            _ = LoadImagePreviewAsync(item, att, _roomCts.Token);

        if (!isOwn && DateTime.UtcNow > _quietUntilUtc)
        {
            if (isMention)
            {
                _playSound(SoundEffect.Mention);
                _flash();
            }
            else if (!_isWindowActive())
            {
                _playSound(SoundEffect.Message);
                _flash();
            }
            IncomingNotification?.Invoke(item, isMention);
        }

        if (info.IsPinned)
            RefreshPinnedBanner();

        MessageAdded?.Invoke(!isOwn);
    }

    /// <summary>Edit, reaction, pin or deletion. Must be called on the UI thread.</summary>
    public void OnMessageUpdated(ChatMessageInfo info)
    {
        var item = Find(info.MessageId);
        if (item == null)
            return;

        if (info.IsDeleted)
        {
            Messages.Remove(item);
            RecalculateHeaders();
            if (ReferenceEquals(_replyTarget, item) || ReferenceEquals(_editTarget, item))
                CancelReplyOrEdit();
            RefreshPinnedBanner();
            return;
        }

        item.Update(info);
        RefreshPinnedBanner();
    }

    public void OnPeerTyping(ushort peerId, string nickname)
    {
        _typing[peerId] = (nickname, DateTime.UtcNow.AddSeconds(6));
        RefreshTyping();
        if (!_typingTimer.IsEnabled)
            _typingTimer.Start();
    }

    private void RefreshTyping()
    {
        var now = DateTime.UtcNow;
        foreach (var id in _typing.Where(kv => kv.Value.Until < now).Select(kv => kv.Key).ToList())
            _typing.Remove(id);

        var names = _typing.Values.Select(v => v.Nick).ToList();
        TypingText = names.Count switch
        {
            0 => "",
            1 => $"{names[0]} печатает…",
            2 => $"{names[0]} и {names[1]} печатают…",
            _ => "Несколько человек печатают…"
        };
        if (names.Count == 0)
            _typingTimer.Stop();
    }

    private ChatMessageItem? Find(long messageId) =>
        Messages.FirstOrDefault(m => m.Epoch == _epoch && m.MessageId == messageId);

    /// <summary>
    /// Called after every successful connect. Same room (network drop): keep everything.
    /// Different room (host restarted it): keep old messages on screen but start a new id space.
    /// Returns true if the room changed.
    /// </summary>
    public bool EnterRoom(string roomId)
    {
        if (_roomId == null || _roomId == roomId)
        {
            _roomId = roomId;
            return false;
        }

        _roomId = roomId;
        _epoch++;
        _seenIds.Clear();
        CancelReplyOrEdit();
        _quietUntilUtc = DateTime.UtcNow.AddSeconds(2);
        return true;
    }

    public void ResetForNewRoom()
    {
        _roomId = null;
        _seenIds.Clear();
        _roomCts.Cancel();
        _roomCts.Dispose();
        _roomCts = new CancellationTokenSource();
        Messages.Clear();
        Uploads.Clear();
        _typing.Clear();
        RefreshTyping();
        CancelReplyOrEdit();
        CleanupCacheDirectory();
        // History replayed right after joining should not chime.
        _quietUntilUtc = DateTime.UtcNow.AddSeconds(2);
    }

    private void RecalculateHeaders()
    {
        for (int i = 0; i < Messages.Count; i++)
        {
            var cur = Messages[i];
            var prev = i > 0 ? Messages[i - 1] : null;
            cur.ShowHeader = prev == null ||
                             prev.Epoch != cur.Epoch ||
                             prev.FromPeerId != cur.FromPeerId ||
                             cur.Info.TimestampUnixMs - prev.Info.TimestampUnixMs > 5 * 60 * 1000 ||
                             cur.Info.ReplyToId != null;
        }
    }

    private void CleanupCacheDirectory()
    {
        try
        {
            if (Directory.Exists(_cacheDir))
                Directory.Delete(_cacheDir, recursive: true);
        }
        catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _typingTimer.Stop();
        try { _roomCts.Cancel(); } catch { }
        try { _roomCts.Dispose(); } catch { }
        _uploadSlots.Dispose();
        CleanupCacheDirectory();
    }

    // ---------------- Composer ----------------

    public void BeginReply(ChatMessageItem item)
    {
        EditTarget = null;
        ReplyTarget = item;
    }

    public void BeginEdit(ChatMessageItem item)
    {
        if (!item.IsOwn)
            return;
        ReplyTarget = null;
        EditTarget = item;
        DraftText = item.Text;
    }

    /// <summary>Discord's ↑ in an empty box: edit your last message.</summary>
    public bool BeginEditLast()
    {
        var last = Messages.LastOrDefault(m => m.IsOwn && (m.HasText || m.HasAttachment));
        if (last == null)
            return false;
        BeginEdit(last);
        return true;
    }

    public bool CancelReplyOrEdit()
    {
        bool had = _replyTarget != null || _editTarget != null;
        if (_editTarget != null)
            DraftText = "";
        ReplyTarget = null;
        EditTarget = null;
        return had;
    }

    public async Task SendDraftAsync()
    {
        string text = DraftText.Trim();
        if (!CanChat)
            return;

        if (text.Length > RoomServer.MaxChatTextLength)
        {
            _setStatus($"Сообщение слишком длинное (максимум {RoomServer.MaxChatTextLength} символов).");
            return;
        }

        if (_editTarget is { } edit)
        {
            var target = edit;
            EditTarget = null;
            DraftText = "";
            if (text != target.Text)
            {
                try
                {
                    if (text.Length == 0 && !target.HasAttachment)
                        await _client.DeleteChatAsync(target.MessageId);
                    else
                        await _client.EditChatAsync(target.MessageId, text);
                }
                catch (Exception ex) { _setStatus($"Не удалось изменить сообщение: {ex.Message}"); }
            }
            return;
        }

        if (text.Length == 0)
            return;

        long? replyTo = _replyTarget?.MessageId;
        DraftText = "";
        ReplyTarget = null;
        try
        {
            await _client.SendChatAsync(text, replyTo);
        }
        catch (Exception ex)
        {
            DraftText = text;
            _setStatus($"Сообщение не отправлено: {ex.Message}");
        }
    }

    public void InsertEmoji(string emoji, int caretIndex, out int newCaret)
    {
        caretIndex = Math.Clamp(caretIndex, 0, DraftText.Length);
        DraftText = DraftText.Insert(caretIndex, emoji);
        newCaret = caretIndex + emoji.Length;
    }

    // ---------------- Message actions ----------------

    public async Task DeleteAsync(ChatMessageItem item)
    {
        if (!item.CanDelete)
            return;
        var result = MessageBox.Show("Удалить сообщение? Это действие нельзя отменить.", "LanVoice",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (result != MessageBoxResult.Yes)
            return;
        try { await _client.DeleteChatAsync(item.MessageId); }
        catch (Exception ex) { _setStatus($"Не удалось удалить: {ex.Message}"); }
    }

    public async Task ToggleReactionAsync(ChatMessageItem item, string emoji)
    {
        try { await _client.ToggleReactionAsync(item.MessageId, emoji); }
        catch (Exception ex) { _setStatus($"Реакция не отправлена: {ex.Message}"); }
    }

    public void CopyText(ChatMessageItem item)
    {
        try
        {
            Clipboard.SetText(item.HasText ? item.Text : item.FileName);
            _setStatus("Скопировано.");
        }
        catch (ExternalException)
        {
            _setStatus("Буфер обмена занят, попробуйте ещё раз.");
        }
    }

    public void JumpTo(long? messageId)
    {
        var target = messageId is long id ? Find(id) : null;
        if (target == null)
        {
            _setStatus("Исходное сообщение уже не в истории.");
            return;
        }
        ScrollToRequested?.Invoke(target);
        target.IsHighlighted = true;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => { target.IsHighlighted = false; timer.Stop(); };
        timer.Start();
    }

    public void SaveAsSticker(ChatMessageItem item)
    {
        string? path = item.ImagePath ?? item.LocalPath;
        if (path == null || !File.Exists(path))
        {
            _setStatus("Картинка ещё загружается.");
            return;
        }
        try
        {
            if (Stickers.Contains(path))
            {
                _setStatus("Этот стикер уже есть в «Моих стикерах».");
                return;
            }
            var named = Path.Combine(Path.GetDirectoryName(path)!, RoomServer.SanitizeFileName(item.FileName));
            Stickers.Add(File.Exists(named) ? named : path);
            _setStatus("Стикер сохранён в «Мои стикеры».");
        }
        catch (Exception ex)
        {
            _setStatus($"Не удалось сохранить стикер: {ex.Message}");
        }
    }

    // ---------------- Files & stickers ----------------

    public async Task SendStickerAsync(StickerItem sticker)
    {
        if (!CanChat)
            return;
        long? replyTo = _replyTarget?.MessageId;
        ReplyTarget = null;
        try
        {
            await _client.UploadFileAsync(sticker.Path, null, null, _roomCts.Token, isSticker: true, replyToId: replyTo);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _setStatus($"Стикер не отправлен: {ex.Message}");
        }
    }

    public async Task SendFilesAsync(IReadOnlyList<string> paths, bool deleteAfterUpload = false)
    {
        if (!CanChat)
        {
            _setStatus("Сначала войдите в комнату.");
            return;
        }

        var files = paths.Where(File.Exists).ToList();
        if (files.Count == 0)
        {
            _setStatus("Папки отправлять нельзя — выберите файлы (или упакуйте папку в zip).");
            return;
        }

        // Text typed in the input box goes along with the first file, like in Discord.
        string? caption = string.IsNullOrWhiteSpace(DraftText) || _editTarget != null ? null : DraftText.Trim();
        if (caption != null)
            DraftText = "";
        long? replyTo = _replyTarget?.MessageId;
        ReplyTarget = null;

        var token = _roomCts.Token;
        var tasks = files.Select((path, i) => UploadOneAsync(path, i == 0 ? caption : null, i == 0 ? replyTo : null, deleteAfterUpload, token));
        await Task.WhenAll(tasks);
    }

    public void SendErrorStatus(string message) => _setStatus(message);

    public async Task SendImageBytesAsync(byte[] imageBytes, string extension = ".png")
    {
        if (!CanChat)
        {
            _setStatus("Сначала войдите в комнату.");
            return;
        }
        if (imageBytes.Length == 0)
            return;

        Directory.CreateDirectory(_outgoingDir);
        string ext = string.IsNullOrWhiteSpace(extension) ? ".png" : extension;
        string path = Path.Combine(_outgoingDir, $"Изображение_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_{Guid.NewGuid().ToString("N")[..6]}{ext}");
        await File.WriteAllBytesAsync(path, imageBytes);
        await SendFilesAsync([path], deleteAfterUpload: true);
    }

    public async Task SendImageAsync(BitmapSource image)
    {
        if (!CanChat)
        {
            _setStatus("Сначала войдите в комнату.");
            return;
        }

        Directory.CreateDirectory(_outgoingDir);
        string path = Path.Combine(_outgoingDir, $"Изображение_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_{Guid.NewGuid().ToString("N")[..6]}.png");

        // Clipboard.GetImage() returns an unfrozen UI-thread InteropBitmap and frequently sets all alpha
        // bytes to 0 for 32-bit CF_DIB bitmaps (browsers/screenshots). Fix zero-alpha before encoding.
        byte[] pngBytes;
        try
        {
            BitmapSource normalized = FixZeroAlphaClipboardBitmap(image);
            using var ms = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(normalized));
            encoder.Save(ms);
            pngBytes = ms.ToArray();
        }
        catch (Exception ex)
        {
            _setStatus($"Не удалось вставить изображение из буфера: {ex.Message}");
            return;
        }

        await File.WriteAllBytesAsync(path, pngBytes);
        await SendFilesAsync([path], deleteAfterUpload: true);
    }

    internal static BitmapSource FixZeroAlphaClipboardBitmap(BitmapSource source)
    {
        int w = source.PixelWidth;
        int h = source.PixelHeight;
        if (w <= 0 || h <= 0)
            return source;

        if (source.Format != PixelFormats.Bgra32 && source.Format != PixelFormats.Pbgra32)
            return source;

        int stride = w * 4;
        byte[] pixels = new byte[stride * h];
        source.CopyPixels(pixels, stride, 0);

        bool anyNonZeroAlpha = false;
        for (int i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 0)
            {
                anyNonZeroAlpha = true;
                break;
            }
        }

        if (anyNonZeroAlpha)
            return source;

        // Every alpha byte was 0 (classic WPF CF_DIB bug): treat pixels as opaque Bgr32.
        for (int i = 3; i < pixels.Length; i += 4)
            pixels[i] = 255;

        var fixedBmp = BitmapSource.Create(w, h, source.DpiX > 0 ? source.DpiX : 96, source.DpiY > 0 ? source.DpiY : 96,
            PixelFormats.Bgr32, null, pixels, stride);
        fixedBmp.Freeze();
        return fixedBmp;
    }

    private async Task UploadOneAsync(string path, string? caption, long? replyTo, bool deleteAfterUpload, CancellationToken ct)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(path);
        }
        catch (Exception ex)
        {
            _setStatus($"Не удалось открыть файл: {ex.Message}");
            return;
        }

        var item = new UploadItem(info.Name, info.Exists ? info.Length : 0);
        Uploads.Add(item);

        try
        {
            if (info.Length > RoomServer.MaxFileBytes)
                throw new InvalidOperationException("файл больше 2 ГБ");

            await _uploadSlots.WaitAsync(ct);
            try
            {
                item.StatusText = "Отправка…";
                var progress = new Progress<double>(p =>
                {
                    item.Progress = p * 100;
                    item.StatusText = $"{p * 100:0}%";
                });
                await _client.UploadFileAsync(path, caption, progress, ct, replyToId: replyTo);
            }
            finally
            {
                _uploadSlots.Release();
            }

            Uploads.Remove(item);
        }
        catch (OperationCanceledException)
        {
            Uploads.Remove(item);
        }
        catch (Exception ex)
        {
            item.IsFailed = true;
            item.StatusText = $"Ошибка: {ex.Message}";
            _setStatus($"Не удалось отправить «{info.Name}»: {ex.Message}");
            _ = RemoveLaterAsync(item);
        }
        finally
        {
            if (deleteAfterUpload)
            {
                try { File.Delete(path); } catch { }
            }
        }
    }

    private async Task RemoveLaterAsync(UploadItem item)
    {
        await Task.Delay(TimeSpan.FromSeconds(8));
        Uploads.Remove(item);
    }

    private async Task LoadImagePreviewAsync(ChatMessageItem item, ChatAttachment att, CancellationToken ct)
    {
        try
        {
            string path = Path.Combine(_cacheDir, att.FileId, RoomServer.SanitizeFileName(att.FileName));
            if (!File.Exists(path))
            {
                item.IsTransferring = true;
                item.TransferText = "Загрузка картинки…";
                var progress = new Progress<double>(p => item.Progress = p * 100);
                await _client.DownloadFileAsync(att.FileId, path, progress, ct);
            }

            // Make sure WPF can decode it (e.g. WebP without the Windows codec) before showing it inline.
            await Task.Run(() => AnimatedImage.LoadStatic(path), ct);
            item.ImagePath = path;
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Not decodable or download failed: the file card stays as fallback.
        }
        finally
        {
            item.IsTransferring = false;
            item.TransferText = "";
        }
    }

    public async Task DownloadAsync(ChatMessageItem item)
    {
        if (item.Attachment is not { } att || item.IsTransferring)
            return;

        string target = UniquePath(GetDownloadsFolder(), RoomServer.SanitizeFileName(att.FileName));
        item.IsTransferring = true;
        item.Progress = 0;
        item.TransferText = "Скачивание…";
        try
        {
            if (item.ImagePath != null && File.Exists(item.ImagePath))
            {
                await Task.Run(() => File.Copy(item.ImagePath, target));
            }
            else
            {
                var progress = new Progress<double>(p =>
                {
                    item.Progress = p * 100;
                    item.TransferText = $"Скачивание… {p * 100:0}%";
                });
                await _client.DownloadFileAsync(att.FileId, target, progress, _roomCts.Token);
            }

            MarkFromInternet(target);
            item.LocalPath = target;
            _setStatus($"Сохранено: {target}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _setStatus($"Не удалось скачать «{att.FileName}»: {ex.Message}");
        }
        finally
        {
            item.IsTransferring = false;
            item.TransferText = "";
        }
    }

    public void Open(ChatMessageItem item)
    {
        string? path = item.LocalPath ?? item.ImagePath;
        if (path == null || !File.Exists(path))
        {
            _ = DownloadAsync(item);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _setStatus($"Не удалось открыть файл: {ex.Message}");
        }
    }

    public void ShowInFolder(ChatMessageItem item)
    {
        string? path = item.LocalPath;
        if (path == null || !File.Exists(path))
            return;

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _setStatus($"Не удалось открыть папку: {ex.Message}");
        }
    }

    private static string Preview(ChatMessageInfo info)
    {
        if (!string.IsNullOrEmpty(info.Text))
            return ChatMarkup.ToPlainText(info.Text, 80);
        if (info.Attachment is { } a)
            return a.IsSticker ? "[стикер]" : a.IsImage ? "[картинка]" : $"[файл] {a.FileName}";
        return "";
    }

    /// <summary>
    /// Adds the Mark-of-the-Web, as browsers do, so Windows SmartScreen / Office protected view
    /// still warn before running something a room participant sent.
    /// </summary>
    private static void MarkFromInternet(string path)
    {
        try
        {
            File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        }
        catch
        {
            // Not NTFS (e.g. FAT32 flash drive): nothing to do.
        }
    }

    private static string GetDownloadsFolder()
    {
        try
        {
            if (NativeMethods.SHGetKnownFolderPath(DownloadsFolderId, 0, IntPtr.Zero, out IntPtr ptr) == 0)
            {
                try
                {
                    string? p = Marshal.PtrToStringUni(ptr);
                    if (!string.IsNullOrEmpty(p))
                        return p;
                }
                finally
                {
                    Marshal.FreeCoTaskMem(ptr);
                }
            }
        }
        catch { }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    private static string UniquePath(string dir, string fileName)
    {
        Directory.CreateDirectory(dir);
        string candidate = Path.Combine(dir, fileName);
        string name = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        for (int i = 1; File.Exists(candidate) || File.Exists(candidate + ".part"); i++)
            candidate = Path.Combine(dir, $"{name} ({i}){ext}");
        return candidate;
    }
}
