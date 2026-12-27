using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using LanVoice.App.Audio;
using LanVoice.App.Input;
using LanVoice.App.Sharing;
using LanVoice.App.Stickers;
using LanVoice.App.Updates;
using LanVoice.App.Views;
using LanVoice.Core.Audio;
using LanVoice.Core.Network;
using LanVoice.Core.Protocol;
using LanVoice.Core.Session;
using LanVoice.Core.Storage;
using LanVoice.Core.Updates;

namespace LanVoice.App.ViewModels;

public sealed class ParticipantViewItem : INotifyPropertyChanged
{
    private readonly Action<ushort, float> _onVolumeChanged;
    private float _volumePercent;
    private float _volumeBeforeMute = 100f;
    private ImageSource? _avatarImage;
    private bool _isSpeaking;
    private bool _isMuted;
    private bool _isStreaming;
    private int _streamViewers;
    private string? _avatarBase64;
    private int _channelId;

    public ParticipantViewItem(ParticipantSnapshot snapshot, bool isLocal, Action<ushort, float> onVolumeChanged)
    {
        PeerId = snapshot.PeerId;
        Nickname = snapshot.Nickname;
        IsHost = snapshot.IsHost;
        IsLocal = isLocal;
        _isMuted = snapshot.IsMuted;
        _isSpeaking = snapshot.IsSpeaking;
        _isStreaming = snapshot.IsStreaming;
        _streamViewers = snapshot.StreamViewers;
        _avatarBase64 = snapshot.AvatarBase64;
        _channelId = snapshot.ChannelId;
        _avatarImage = Controls.AvatarHelper.Decode(snapshot.AvatarBase64);
        _volumePercent = snapshot.Volume * 100f;
        _onVolumeChanged = onVolumeChanged;
        Initials = Palette.Initials(Nickname);
        AvatarBrush = Palette.ForPeer(PeerId);
    }

    public ushort PeerId { get; }
    public string Nickname { get; }
    public bool IsHost { get; }
    public bool IsLocal { get; }
    public string Initials { get; }
    public Brush AvatarBrush { get; }
    public ImageSource? AvatarImage => _avatarImage;
    public bool HasAvatarImage => _avatarImage != null;

    public string? AvatarBase64
    {
        get => _avatarBase64;
        set
        {
            if (_avatarBase64 != value)
            {
                _avatarBase64 = value;
                _avatarImage = Controls.AvatarHelper.Decode(value);
                OnPropertyChanged();
                OnPropertyChanged(nameof(AvatarImage));
                OnPropertyChanged(nameof(HasAvatarImage));
            }
        }
    }
    public bool CanAdjustVolume => !IsLocal;
    public string RoleLabel => IsLocal ? "(Вы)" : IsHost ? "👑" : "";

    public bool IsSpeaking
    {
        get => _isSpeaking;
        set { if (_isSpeaking != value) { _isSpeaking = value; OnPropertyChanged(); } }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set { if (_isMuted != value) { _isMuted = value; OnPropertyChanged(); } }
    }

    public bool IsStreaming
    {
        get => _isStreaming;
        set
        {
            if (_isStreaming != value)
            {
                _isStreaming = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanWatch));
                OnPropertyChanged(nameof(ViewersText));
            }
        }
    }

    public int StreamViewers
    {
        get => _streamViewers;
        set
        {
            if (_streamViewers != value)
            {
                _streamViewers = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ViewersText));
            }
        }
    }

    public string ViewersText => _isStreaming && _streamViewers > 0 ? $"👁 {_streamViewers}" : "";
    public bool CanWatch => _isStreaming && !IsLocal;

    public float VolumePercent
    {
        get => _volumePercent;
        set
        {
            float clamped = Math.Clamp(value, 0f, 1000f);
            if (Math.Abs(_volumePercent - clamped) > 0.1f)
            {
                _volumePercent = clamped;
                _onVolumeChanged(PeerId, clamped / 100f);
                OnPropertyChanged();
                OnPropertyChanged(nameof(VolumeLabel));
                OnPropertyChanged(nameof(IsLocallyMuted));
            }
        }
    }

    public bool IsLocallyMuted => _volumePercent < 0.5f;

    /// <summary>Discord's "mute this user for me".</summary>
    public void ToggleLocalMute()
    {
        if (IsLocallyMuted)
        {
            VolumePercent = _volumeBeforeMute > 0.5f ? _volumeBeforeMute : 100f;
        }
        else
        {
            _volumeBeforeMute = _volumePercent;
            VolumePercent = 0;
        }
    }

    public string VolumeLabel => $"{Math.Round(_volumePercent)}%";

    public int ChannelId
    {
        get => _channelId;
        set { if (_channelId != value) { _channelId = value; OnPropertyChanged(); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class VoiceChannelViewItem : INotifyPropertyChanged
{
    private string _name;
    private bool _isCurrentChannel;
    private bool _canRename;
    private bool _canDelete;
    private bool _isDropTarget;

    public VoiceChannelViewItem(int channelId, string name, bool isDefault)
    {
        ChannelId = channelId;
        _name = name;
        IsDefault = isDefault;
        Members.CollectionChanged += (_, _) => OnPropertyChanged(nameof(MemberCountText));
    }

    public int ChannelId { get; }
    public bool IsDefault { get; }
    public ObservableCollection<ParticipantViewItem> Members { get; } = [];
    public string MemberCountText => Members.Count > 0 ? $"{Members.Count}" : "";

    public string Name
    {
        get => _name;
        set { if (_name != value) { _name = value; OnPropertyChanged(); } }
    }

    public bool IsCurrentChannel
    {
        get => _isCurrentChannel;
        set { if (_isCurrentChannel != value) { _isCurrentChannel = value; OnPropertyChanged(); } }
    }

    public bool CanRename
    {
        get => _canRename;
        set { if (_canRename != value) { _canRename = value; OnPropertyChanged(); } }
    }

    public bool CanDelete
    {
        get => _canDelete;
        set { if (_canDelete != value) { _canDelete = value; OnPropertyChanged(); } }
    }

    public bool IsDropTarget
    {
        get => _isDropTarget;
        set { if (_isDropTarget != value) { _isDropTarget = value; OnPropertyChanged(); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _audioRestartTimer;
    private bool _restartInputPending;
    private bool _restartOutputPending;
    private readonly AppSettings _settings;
    private readonly VoiceClient _voiceClient = new();
    private readonly WasapiAudioEngine _audioEngine;
    private readonly SemaphoreSlim _roomLock = new(1, 1);
    private readonly List<StreamHubWindow> _hubs = [];
    private StreamAnnotationOverlayWindow? _shareAnnotationOverlay;
    private string _annotationColorHex = "#FF3B30";
    private bool _isDrawModeActive;
    private readonly HashSet<ushort> _knownPeers = [];
    private bool _participantsPrimed;
    private RoomServer? _roomServer;
    private int _disposed;

    private NetworkEndpointOption? _selectedInterface;
    private AudioDeviceItem? _selectedInputDevice;
    private AudioDeviceItem? _selectedOutputDevice;
    private string _nickname;
    private string _hostAddressInput;
    private string _portInput;
    private string _connectedTargetDisplay = "";
    private bool _isHostTab = true;
    private bool _isInRoom;
    private bool _isBusy;
    private string _roomBadgeText = "";
    private string _copyAddressText = "";
    private string _copyAddressButtonText = "📋 Копировать адрес";
    private string _roomAddressHint = "";
    private string _hostPasswordInput = "";
    private string _joinPasswordInput = "";
    private string _activeRoomPassword = "";
    private bool _showActivePassword;
    private string _securityBadgeText = "🔒 AES-256-GCM";
    private string _statusMessage = "Готов к подключению";
    private bool _showRadminWarning;
    private double _micLevelPercent;
    private int _vadThresholdPercent;
    private bool _isMuted;
    private bool _isDeafened;

    private CaptureTarget? _selectedCaptureTarget;
    private SharePreset _selectedPreset;
    private ScreenShareController? _shareController;
    private StreamAudioCapture? _shareAudio;
    private (CaptureTarget Target, SharePreset Preset, bool ShareAudio)? _activeShareIntent;
    private CancellationTokenSource? _shareRecoveryCts;
    private bool _isShareBusy;

    private PushToTalkHook? _pttHook;
    private bool _isCapturingPttKey;
    private bool _isCapturingMuteKey;
    private bool _isCapturingDeafenKey;
    private bool _isMicTesting;

    private RoomMusicHost? _musicHost;
    private StreamAudioPlayer? _musicPlayer;
    private CancellationTokenSource? _musicSubCts;
    private MusicStateInfo? _musicState;
    private string _musicUrlInput = "";
    private float _currentDuckFactor = 1.0f;

    private (IPAddress Bind, IPAddress Host, int Port, string? Password)? _preJoinUpdateHost;

    private RoomListener? _roomListener;
    private RoomBeacon? _roomBeacon;
    private (IPAddress Bind, IPAddress Host, int Port, string? Password)? _lastJoin;
    private CancellationTokenSource? _reconnectCts;
    private bool _isReconnecting;

    private readonly CancellationTokenSource _updateCts = new();
    private UpdateInfo? _availableUpdate;
    private bool _isCheckingUpdates;
    private bool _isDownloadingUpdate;
    private double _updateProgressPercent;
    private string _updateStatusText = "";

    public MainViewModel(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _settings = AppSettingsStore.Load();
        Stickers = new StickerLibrary();
        Gifs = new GifSearchService(dispatcher);
        Soundboard = new SoundboardManager
        {
            Volume = (float)(Math.Clamp(_settings.SoundboardVolumePercent, 0, 200) / 100.0),
            Muted = _settings.SoundboardMuted
        };
        Chat = new ChatViewModel(_voiceClient, dispatcher, msg => StatusMessage = msg, Stickers,
            sfx => PlaySound(sfx), () => IsWindowActive(), () => FlashWindow());
        _selectedPreset = ScreenCatalog.Presets[Math.Clamp(_settings.SharePresetIndex, 0, ScreenCatalog.Presets.Count - 1)];
        _nickname = _settings.Nickname;
        _hostAddressInput = _settings.LastHostAddress;
        _portInput = _settings.Port.ToString();
        _hostPasswordInput = string.IsNullOrWhiteSpace(_settings.RoomPassword)
            ? SecureTransport.GenerateReadablePassword()
            : _settings.RoomPassword;
        if (string.IsNullOrWhiteSpace(_settings.RoomPassword))
        {
            _settings.RoomPassword = _hostPasswordInput;
        }
        _joinPasswordInput = _settings.JoinPassword;
        _vadThresholdPercent = Math.Clamp(_settings.VadThresholdPercent, 0, 100);
        _voiceClient.VadThresholdPercent = _vadThresholdPercent;
        _voiceClient.AutoGainEnabled = _settings.AutoGainEnabled;
        _voiceClient.AutoGainTargetPercent = Math.Clamp(_settings.AutoGainTargetPercent, 50, 250);
        if (!string.IsNullOrWhiteSpace(_settings.AvatarBase64))
            _ = _voiceClient.SetLocalAvatarAsync(_settings.AvatarBase64);
        Chat.LocalNickname = _nickname;

        // Settings are written once typing/dragging pauses, not on every keystroke or slider tick.
        _saveTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(500) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            AppSettingsStore.Save(_settings);
        };

        _audioRestartTimer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher) { Interval = TimeSpan.FromMilliseconds(1500) };
        _audioRestartTimer.Tick += (_, _) => RestartLostAudioStreams();

        _voiceClient.ParticipantsChanged += () => _dispatcher.BeginInvoke(RefreshParticipants);
        _voiceClient.ChannelsChanged += () => _dispatcher.BeginInvoke(RefreshVoiceChannels);
        _voiceClient.RttUpdated += rtt => _dispatcher.BeginInvoke(() => UpdateRoomBanner(rtt));
        _voiceClient.ChatMessageReceived += msg => _dispatcher.BeginInvoke(() => Chat.OnMessage(msg));
        _voiceClient.ChatMessageUpdated += msg => _dispatcher.BeginInvoke(() => Chat.OnMessageUpdated(msg));
        _voiceClient.PeerTyping += (id, nick) => _dispatcher.BeginInvoke(() => Chat.OnPeerTyping(id, nick));
        _voiceClient.MusicStateReceived += state => _dispatcher.BeginInvoke(() => ApplyMusicState(state));
        _voiceClient.SoundboardPlayed += clip => _dispatcher.BeginInvoke(() => OnRemoteSoundboardPlayed(clip));
        _voiceClient.StreamAnnotationReceived += pkt => _dispatcher.BeginInvoke(() => OnStreamAnnotationReceived(pkt));
        _voiceClient.Disconnected += reason => _ = _dispatcher.InvokeAsync(async () => await HandleUnexpectedDisconnectAsync(reason));

        _audioEngine = new WasapiAudioEngine(
            frame => _voiceClient.SubmitCaptureFrame(frame),
            frame => _voiceClient.ReadMixedOutputFrame(frame),
            err => _dispatcher.BeginInvoke(() => StatusMessage = err),
            isInput => _dispatcher.BeginInvoke(() => ScheduleAudioRestart(isInput)));
        _audioEngine.NoiseSuppressionEnabled = _settings.NoiseSuppression;
        _audioEngine.Sfx.Enabled = _settings.SoundsEnabled;

        RefreshInterfaces();
        RefreshAudioDevices();
        RefreshCaptureTargets();

        Soundboard.OutputDeviceId = _selectedOutputDevice?.Id;
        _audioEngine.StartInput(_selectedInputDevice?.Id);
        _audioEngine.StartOutput(_selectedOutputDevice?.Id);

        EnsureGlobalHookState();

        StartRoomDiscovery();

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _uiTimer.Tick += (_, _) =>
        {
            MicLevelPercent = _voiceClient.LocalMicLevelPercent;
            if (_isInRoom)
            {
                RefreshParticipantSpeakingStates();
                UpdateMusicAutoDucking();
            }
        };
        _uiTimer.Start();

        if (_settings.AutoCheckUpdates &&
            Environment.GetEnvironmentVariable("LANVOICE_DISABLE_AUTO_UPDATE") != "1")
        {
            _ = AutoCheckUpdatesOnStartupAsync(_updateCts.Token);
        }
    }

    /// <summary>Set by the window: whether it is the foreground window (for message chimes).</summary>
    public Func<bool> IsWindowActive { get; set; } = () => true;

    /// <summary>Set by the window: flashes the taskbar button.</summary>
    public Action FlashWindow { get; set; } = () => { };

    public ObservableCollection<NetworkEndpointOption> Interfaces { get; } = [];
    public ObservableCollection<AudioDeviceItem> InputDevices { get; } = [];
    public ObservableCollection<AudioDeviceItem> OutputDevices { get; } = [];
    public ObservableCollection<ParticipantViewItem> Participants { get; } = [];
    public ObservableCollection<ParticipantViewItem> CurrentChannelParticipants { get; } = [];
    public ObservableCollection<VoiceChannelViewItem> VoiceChannels { get; } = [];
    public ObservableCollection<ParticipantViewItem> LiveStreams { get; } = [];
    public ObservableCollection<InlineStreamViewItem> ActiveInlineStreams { get; } = [];
    public ObservableCollection<CaptureTarget> CaptureTargets { get; } = [];
    public ObservableCollection<RoomAnnouncement> DiscoveredRooms { get; } = [];
    public bool HasDiscoveredRooms => DiscoveredRooms.Count > 0;
    public IReadOnlyList<SharePreset> SharePresets => ScreenCatalog.Presets;
    public ChatViewModel Chat { get; }
    public StickerLibrary Stickers { get; }
    public GifSearchService Gifs { get; }
    public SoundboardManager Soundboard { get; }
    public ObservableCollection<MusicTrackInfo> MusicQueue { get; } = [];
    public event Action<bool>? OverlayToggled;
    public VoiceClient Client => _voiceClient;
    public IReadOnlyList<StreamHubWindow> StreamWindows => _hubs;

    /// <summary>Fires on the UI thread when another peer draws an ephemeral annotation over a stream.</summary>
    public event Action<StreamAnnotationPacket>? StreamAnnotationReceived;

    public string AnnotationColorHex
    {
        get => _annotationColorHex;
        set
        {
            if (_annotationColorHex != value && !string.IsNullOrWhiteSpace(value))
            {
                _annotationColorHex = value;
                OnPropertyChanged();
            }
        }
    }

    public bool IsDrawModeActive
    {
        get => _isDrawModeActive;
        set
        {
            if (_isDrawModeActive != value)
            {
                _isDrawModeActive = value;
                OnPropertyChanged();
            }
        }
    }

    public void CycleAnnotationColor()
    {
        var palette = Controls.StreamAnnotationCanvas.Palette;
        int idx = -1;
        for (int i = 0; i < palette.Count; i++)
        {
            if (string.Equals(palette[i].Hex, _annotationColorHex, StringComparison.OrdinalIgnoreCase))
            {
                idx = i;
                break;
            }
        }
        AnnotationColorHex = palette[(idx + 1) % palette.Count].Hex;
    }

    public void SendStreamAnnotation(ushort streamPeerId, string colorHex, float[] points)
    {
        if (!IsInRoom || streamPeerId == 0 || points is not { Length: >= 2 })
            return;
        _ = _voiceClient.SendStreamAnnotationAsync(streamPeerId, colorHex, points);
    }

    private void OnStreamAnnotationReceived(StreamAnnotationPacket pkt)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (_shareController != null && pkt.StreamPeerId == _voiceClient.LocalPeerId && _shareAnnotationOverlay != null)
            _shareAnnotationOverlay.AddStroke(pkt.Points, pkt.ColorHex, pkt.FromNickname);

        StreamAnnotationReceived?.Invoke(pkt);
    }
    public string? OutputDeviceId => _selectedOutputDevice?.Id;

    // ---------------- Basic properties ----------------

    public NetworkEndpointOption? SelectedInterface
    {
        get => _selectedInterface;
        set { _selectedInterface = value; OnPropertyChanged(); }
    }

    public AudioDeviceItem? SelectedInputDevice
    {
        get => _selectedInputDevice;
        set
        {
            if (_selectedInputDevice?.Id == value?.Id) return;
            _selectedInputDevice = value;
            _settings.InputDeviceId = value?.Id;
            SaveSettings();
            _audioEngine.StartInput(value?.Id);
            OnPropertyChanged();
        }
    }

    public AudioDeviceItem? SelectedOutputDevice
    {
        get => _selectedOutputDevice;
        set
        {
            if (_selectedOutputDevice?.Id == value?.Id) return;
            _selectedOutputDevice = value;
            _settings.OutputDeviceId = value?.Id;
            SaveSettings();
            _audioEngine.StartOutput(value?.Id);
            SwitchAuxiliaryOutputDevices(value?.Id);
            OnPropertyChanged();
        }
    }

    private void SwitchAuxiliaryOutputDevices(string? deviceId)
    {
        Soundboard.OutputDeviceId = deviceId;
        lock (_musicPlayerLock)
            _musicPlayer?.SwitchOutputDevice(deviceId);
        foreach (var stream in ActiveInlineStreams)
            stream.SwitchOutputDevice(deviceId);
        foreach (var hub in _hubs)
            hub.SwitchOutputDevice(deviceId);
    }

    public string Nickname
    {
        get => _nickname;
        set
        {
            _nickname = value;
            _settings.Nickname = value;
            Chat.LocalNickname = RoomServer.NormalizeNickname(value, "Гость");
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(LocalInitials));
        }
    }

    public string LocalInitials => Palette.Initials(_nickname);
    public ImageSource? LocalAvatarImage => Controls.AvatarHelper.Decode(_settings.AvatarBase64);
    public bool HasLocalAvatar => LocalAvatarImage != null;

    public async Task SetLocalAvatarFromFileAsync(string filePath)
    {
        try
        {
            string b64 = Controls.AvatarHelper.EncodeAvatarFromFile(filePath);
            _settings.AvatarBase64 = b64;
            SaveSettings();
            OnPropertyChanged(nameof(LocalAvatarImage));
            OnPropertyChanged(nameof(HasLocalAvatar));
            await _voiceClient.SetLocalAvatarAsync(b64);
            StatusMessage = "Аватар обновлён.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось установить аватар: {ex.Message}";
        }
    }

    public async Task ClearLocalAvatarAsync()
    {
        _settings.AvatarBase64 = null;
        SaveSettings();
        OnPropertyChanged(nameof(LocalAvatarImage));
        OnPropertyChanged(nameof(HasLocalAvatar));
        await _voiceClient.SetLocalAvatarAsync(null);
        StatusMessage = "Аватар сброшен.";
    }

    public string HostAddressInput
    {
        get => _hostAddressInput;
        set { _hostAddressInput = value; _settings.LastHostAddress = value; SaveSettings(); OnPropertyChanged(); }
    }

    public string PortInput
    {
        get => _portInput;
        set { _portInput = value; OnPropertyChanged(); }
    }

    public bool IsHostTab
    {
        get => _isHostTab;
        set
        {
            if (_isHostTab == value) return;
            _isHostTab = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsJoinTab));
        }
    }

    public bool IsJoinTab
    {
        get => !_isHostTab;
        set => IsHostTab = !value;
    }

    public bool IsInRoom
    {
        get => _isInRoom;
        private set { _isInRoom = value; Chat.CanChat = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsNotInRoom)); }
    }

    public bool IsNotInRoom => !_isInRoom;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (_isBusy == value) return;
            _isBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsNotBusy));
        }
    }

    public bool IsNotBusy => !_isBusy;

    public bool IsReconnecting
    {
        get => _isReconnecting;
        private set { _isReconnecting = value; OnPropertyChanged(); }
    }

    public string RoomBadgeText
    {
        get => _roomBadgeText;
        private set { _roomBadgeText = value; OnPropertyChanged(); }
    }

    public string CopyAddressText
    {
        get => _copyAddressText;
        private set { _copyAddressText = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasCopyAddress)); }
    }

    public bool HasCopyAddress => !string.IsNullOrEmpty(_copyAddressText);

    public string CopyAddressButtonText
    {
        get => _copyAddressButtonText;
        private set { _copyAddressButtonText = value; OnPropertyChanged(); }
    }

    public string RoomAddressHint
    {
        get => _roomAddressHint;
        private set { _roomAddressHint = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasRoomAddressHint)); }
    }

    public bool HasRoomAddressHint => !string.IsNullOrEmpty(_roomAddressHint);

    public string HostPasswordInput
    {
        get => _hostPasswordInput;
        set
        {
            _hostPasswordInput = value;
            _settings.RoomPassword = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public string JoinPasswordInput
    {
        get => _joinPasswordInput;
        set
        {
            _joinPasswordInput = value;
            _settings.JoinPassword = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public string ActiveRoomPassword
    {
        get => _activeRoomPassword;
        private set
        {
            _activeRoomPassword = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasActiveRoomPassword));
            OnPropertyChanged(nameof(ActiveRoomPasswordDisplay));
        }
    }

    public bool HasActiveRoomPassword => !string.IsNullOrEmpty(_activeRoomPassword);

    public bool ShowActivePassword
    {
        get => _showActivePassword;
        set
        {
            _showActivePassword = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ActiveRoomPasswordDisplay));
        }
    }

    public string ActiveRoomPasswordDisplay =>
        string.IsNullOrEmpty(_activeRoomPassword) ? "" : (_showActivePassword ? _activeRoomPassword : "••••••••••••");

    public string SecurityBadgeText
    {
        get => _securityBadgeText;
        private set { _securityBadgeText = value; OnPropertyChanged(); }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set { _statusMessage = value; OnPropertyChanged(); }
    }

    public bool ShowRadminWarning
    {
        get => _showRadminWarning;
        private set { _showRadminWarning = value; OnPropertyChanged(); }
    }

    public double MicLevelPercent
    {
        get => _micLevelPercent;
        private set { _micLevelPercent = value; OnPropertyChanged(); }
    }

    public int VadThresholdPercent
    {
        get => _vadThresholdPercent;
        set
        {
            int clamped = Math.Clamp(value, 0, 100);
            _vadThresholdPercent = clamped;
            _voiceClient.VadThresholdPercent = clamped;
            _settings.VadThresholdPercent = clamped;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(VadThresholdLabel));
        }
    }

    public string VadThresholdLabel => $"Порог голосовой активации: {_vadThresholdPercent}%";

    public bool IsMuted
    {
        get => _isMuted;
        private set { _isMuted = value; OnPropertyChanged(); OnPropertyChanged(nameof(MuteButtonText)); }
    }

    public bool IsDeafened
    {
        get => _isDeafened;
        private set { _isDeafened = value; OnPropertyChanged(); OnPropertyChanged(nameof(DeafenButtonText)); }
    }

    public string MuteButtonText => IsMuted ? "🎙 Микрофон выкл." : "🎙 Микрофон вкл.";
    public string DeafenButtonText => IsDeafened ? "🎧 Звук выкл." : "🎧 Звук вкл.";

    // ---------------- Voice options ----------------

    public bool NoiseSuppression
    {
        get => _settings.NoiseSuppression;
        set
        {
            _settings.NoiseSuppression = value;
            _audioEngine.NoiseSuppressionEnabled = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool AutoGainEnabled
    {
        get => _settings.AutoGainEnabled;
        set
        {
            _settings.AutoGainEnabled = value;
            _voiceClient.AutoGainEnabled = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public int AutoGainTargetPercent
    {
        get => Math.Clamp(_settings.AutoGainTargetPercent, 50, 250);
        set
        {
            int clamped = Math.Clamp(value, 50, 250);
            _settings.AutoGainTargetPercent = clamped;
            _voiceClient.AutoGainTargetPercent = clamped;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(AutoGainTargetLabel));
        }
    }

    public string AutoGainTargetLabel => $"Целевая громкость автоуровня: {AutoGainTargetPercent}%";

    public bool SoundsEnabled
    {
        get => _settings.SoundsEnabled;
        set
        {
            _settings.SoundsEnabled = value;
            _audioEngine.Sfx.Enabled = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    // ---------------- Updates ----------------

    public string CurrentVersionText => $"v{AppUpdater.CurrentVersion}";

    public bool AutoCheckUpdates
    {
        get => _settings.AutoCheckUpdates;
        set
        {
            if (_settings.AutoCheckUpdates == value) return;
            _settings.AutoCheckUpdates = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public UpdateInfo? AvailableUpdate
    {
        get => _availableUpdate;
        private set
        {
            _availableUpdate = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasAvailableUpdate));
            OnPropertyChanged(nameof(UpdateBannerText));
        }
    }

    public bool HasAvailableUpdate => _availableUpdate != null;

    public string UpdateBannerText => _availableUpdate == null
        ? ""
        : $"✨ Доступна v{_availableUpdate.Version} ({_availableUpdate.SourceLabel})";

    public bool IsCheckingUpdates
    {
        get => _isCheckingUpdates;
        private set
        {
            if (_isCheckingUpdates == value) return;
            _isCheckingUpdates = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanCheckUpdates));
        }
    }

    public bool IsDownloadingUpdate
    {
        get => _isDownloadingUpdate;
        private set
        {
            if (_isDownloadingUpdate == value) return;
            _isDownloadingUpdate = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanCheckUpdates));
            OnPropertyChanged(nameof(CanInstallUpdate));
        }
    }

    public bool CanCheckUpdates => !_isCheckingUpdates && !_isDownloadingUpdate;
    public bool CanInstallUpdate => !_isDownloadingUpdate && _availableUpdate != null;

    public double UpdateProgressPercent
    {
        get => _updateProgressPercent;
        private set { _updateProgressPercent = value; OnPropertyChanged(); }
    }

    public string UpdateStatusText
    {
        get => _updateStatusText;
        private set { _updateStatusText = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasUpdateStatusText)); }
    }

    public bool HasUpdateStatusText => !string.IsNullOrEmpty(_updateStatusText);

    public string LocalReleasesFolderDisplay
    {
        get
        {
            var latest = ResolveHostRelease();
            if (!string.IsNullOrWhiteSpace(_settings.LocalReleasesFolder))
            {
                string name = System.IO.Path.GetFileName(_settings.LocalReleasesFolder.TrimEnd('\\', '/'));
                return latest != null ? $"{name} (v{latest.Version})" : name;
            }
            string? detected = ReleaseScanner.DetectReleasesFolder(null, Environment.ProcessPath ?? AppContext.BaseDirectory);
            if (detected != null)
            {
                string name = System.IO.Path.GetFileName(detected.TrimEnd('\\', '/'));
                return latest != null ? $"Авто: {name} (v{latest.Version})" : $"Авто: {name}";
            }
            return latest != null ? $"Текущий exe (v{latest.Version})" : "Авто (папка dist не найдена)";
        }
    }

    public LocalReleaseInfo? ResolveHostRelease() =>
        ReleaseScanner.FindLatestLocalRelease(_settings.LocalReleasesFolder, Environment.ProcessPath, AppUpdater.CurrentVersion);

    public void SetLocalReleasesFolder(string? folder)
    {
        _settings.LocalReleasesFolder = string.IsNullOrWhiteSpace(folder) ? null : folder.Trim();
        SaveSettings();
        OnPropertyChanged(nameof(LocalReleasesFolderDisplay));
        StatusMessage = string.IsNullOrWhiteSpace(_settings.LocalReleasesFolder)
            ? "Папка релизов сброшена на автоопределение."
            : $"Папка релизов хоста: {_settings.LocalReleasesFolder}";
    }

    public void DismissUpdateBanner()
    {
        if (!IsDownloadingUpdate)
        {
            AvailableUpdate = null;
            OnPropertyChanged(nameof(CanInstallUpdate));
        }
    }

    private async Task AutoCheckUpdatesOnStartupAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(2500, ct);
            await CheckForUpdatesAsync(silent: true);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private void CheckHostUpdateOffer()
    {
        var offer = AppUpdater.CheckHostOffer(
            _voiceClient.HostAppVersion,
            _voiceClient.HostAppUpdateSize,
            hostSha256: _voiceClient.HostAppUpdateSha256);
        if (offer == null)
            return;

        var best = AppUpdater.PickBestUpdate(offer, _availableUpdate);
        if (best != null)
        {
            AvailableUpdate = best;
            OnPropertyChanged(nameof(CanInstallUpdate));
            UpdateStatusText = $"У хоста есть новая версия v{best.Version}.";
        }
    }

    public async Task CheckForUpdatesAsync(bool silent = false)
    {
        if (IsCheckingUpdates || IsDownloadingUpdate)
            return;

        IsCheckingUpdates = true;
        if (!silent)
            UpdateStatusText = "Проверка обновлений…";

        try
        {
            UpdateInfo? hostOffer = null;
            if (IsInRoom && _roomServer == null)
            {
                _preJoinUpdateHost = null;
                hostOffer = AppUpdater.CheckHostOffer(
                    _voiceClient.HostAppVersion,
                    _voiceClient.HostAppUpdateSize,
                    hostSha256: _voiceClient.HostAppUpdateSha256);
            }
            else if (!IsInRoom && SelectedInterface != null)
            {
                // Pre-join host update probe (checks saved host IP or discovered LAN/Radmin room).
                IPAddress? probeIp = null;
                int probePort = AudioConstants.DefaultPort;
                if (TryParseHostPort(HostAddressInput, AudioConstants.DefaultPort, out var parsedIp, out int parsedPort) && parsedIp != null)
                {
                    probeIp = parsedIp;
                    probePort = parsedPort;
                }
                else if (DiscoveredRooms.FirstOrDefault() is { } disc)
                {
                    probeIp = disc.Address;
                    probePort = disc.Port;
                }

                if (probeIp != null)
                {
                    try
                    {
                        string pwd = JoinPasswordInput.Trim();
                        var probed = await VoiceClient.ProbeHostUpdateAsync(SelectedInterface.Address, probeIp, probePort, pwd, _updateCts.Token);
                        if (probed is { } info)
                        {
                            hostOffer = AppUpdater.CheckHostOffer(info.Version, info.FileSize, hostSha256: info.Sha256);
                            if (hostOffer != null)
                                _preJoinUpdateHost = (SelectedInterface.Address, probeIp, probePort, pwd);
                        }
                    }
                    catch { /* host offline or wrong password: fall back to GitHub */ }
                }
            }

            UpdateInfo? githubOffer = null;
            string? githubError = null;
            try
            {
                githubOffer = await AppUpdater.CheckGitHubAsync(_updateCts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                githubError = ex.Message;
            }

            var best = AppUpdater.PickBestUpdate(hostOffer, githubOffer);
            if (best != null)
            {
                AvailableUpdate = best;
                OnPropertyChanged(nameof(CanInstallUpdate));
                UpdateStatusText = $"Доступна версия v{best.Version} ({best.SourceLabel}).";
                if (!silent)
                    StatusMessage = UpdateStatusText;
            }
            else if (!silent)
            {
                UpdateStatusText = githubError == null
                    ? $"Установлена актуальная версия ({CurrentVersionText})."
                    : $"Не удалось проверить GitHub: {githubError}";
                StatusMessage = UpdateStatusText;
            }
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    public async Task DownloadAndInstallUpdateAsync()
    {
        var update = _availableUpdate;
        if (update == null || IsDownloadingUpdate)
            return;

        IsDownloadingUpdate = true;
        UpdateProgressPercent = 0;
        UpdateStatusText = $"Скачивание v{update.Version} ({update.SourceLabel})…";
        StatusMessage = UpdateStatusText;

        try
        {
            string stagedPath = AppUpdater.GetStagingExePath(update.Version);
            var progress = new Progress<double>(p => _dispatcher.BeginInvoke(() =>
            {
                UpdateProgressPercent = Math.Round(p * 100, 1);
                UpdateStatusText = $"Скачивание v{update.Version}: {UpdateProgressPercent:0}%";
            }));

            if (update.Source == UpdateSource.HostPc && IsInRoom && _roomServer == null)
                await _voiceClient.DownloadAppUpdateAsync(stagedPath, progress, _updateCts.Token);
            else if (update.Source == UpdateSource.HostPc && _preJoinUpdateHost is { } pre)
                await VoiceClient.DownloadHostUpdateDirectAsync(pre.Bind, pre.Host, pre.Port, pre.Password, stagedPath, progress, _updateCts.Token);
            else
                await AppUpdater.DownloadFromGitHubAsync(update, stagedPath, progress, _updateCts.Token);

            if (!AppUpdater.VerifyPeExecutable(stagedPath))
            {
                try { System.IO.File.Delete(stagedPath); } catch { }
                throw new System.IO.InvalidDataException("Скачанный файл повреждён или не является LanVoice.exe.");
            }

            if (!string.IsNullOrWhiteSpace(update.Sha256) && !AppUpdater.VerifyFileSha256(stagedPath, update.Sha256))
            {
                try { System.IO.File.Delete(stagedPath); } catch { }
                throw new System.IO.InvalidDataException("Контрольная сумма SHA-256 обновления не совпала.");
            }

            if (update.Source == UpdateSource.HostPc && !AppUpdater.HasValidAuthenticodeSignature(stagedPath))
            {
                string actualSha = ReleaseScanner.ComputeFileSha256Hex(stagedPath) ?? "неизвестно";
                var confirm = MessageBox.Show(
                    $"Обновление v{update.Version} получено с ПК хоста и не имеет доверенной цифровой подписи.\n\n" +
                    $"SHA-256:\n{actualSha}\n\nУстановить и перезапустить LanVoice?",
                    "LanVoice — Проверка обновления",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No);
                if (confirm != MessageBoxResult.Yes)
                {
                    try { System.IO.File.Delete(stagedPath); } catch { }
                    UpdateStatusText = "Установка неподписанного обновления отменена.";
                    StatusMessage = UpdateStatusText;
                    return;
                }
            }

            UpdateStatusText = "Установка обновления и перезапуск…";
            StatusMessage = UpdateStatusText;

            bool restarted = AppUpdater.ApplyUpdateAndRestart(stagedPath);
            if (!restarted)
            {
                UpdateStatusText = $"Обновление скачано: {stagedPath}";
                StatusMessage = UpdateStatusText;
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{stagedPath}\"")
                    {
                        UseShellExecute = true
                    });
                }
                catch { }
            }
        }
        catch (OperationCanceledException)
        {
            UpdateStatusText = "Скачивание обновления отменено.";
        }
        catch (Exception ex)
        {
            UpdateStatusText = $"Ошибка обновления: {ex.Message}";
            StatusMessage = UpdateStatusText;
        }
        finally
        {
            IsDownloadingUpdate = false;
        }
    }

    public bool PushToTalk
    {
        get => _settings.PushToTalk;
        set
        {
            if (_settings.PushToTalk == value) return;
            _settings.PushToTalk = value;
            SaveSettings();
            EnablePushToTalk(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsVoiceActivity));
        }
    }

    public bool IsVoiceActivity
    {
        get => !PushToTalk;
        set => PushToTalk = !value;
    }

    public string PushToTalkKeyText => _isCapturingPttKey
        ? "Нажмите клавишу…"
        : $"Клавиша: {PushToTalkHook.KeyName(_settings.PushToTalkKey)}";

    public string MuteHotkeyText => _isCapturingMuteKey
        ? "Нажмите клавишу…"
        : $"Мут микрофона: {PushToTalkHook.KeyName(_settings.MuteHotkey)}";

    public string DeafenHotkeyText => _isCapturingDeafenKey
        ? "Нажмите клавишу…"
        : $"Мут звука: {PushToTalkHook.KeyName(_settings.DeafenHotkey)}";

    public bool IsMicTesting
    {
        get => _isMicTesting;
        private set
        {
            if (_isMicTesting == value) return;
            _isMicTesting = value;
            _audioEngine.MicLoopbackTestEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MicTestButtonText));
        }
    }

    public string MicTestButtonText => _isMicTesting ? "⏹ Остановить проверку" : "🎙 Прослушать себя";

    public void ToggleMicTest() => IsMicTesting = !IsMicTesting;

    // ---------------- Notifications / Tray / Overlay ----------------

    public IReadOnlyList<string> NotificationModes { get; } = ["Все сообщения", "Только @упоминания", "Выключены"];

    public string SelectedNotificationMode
    {
        get => _settings.NotificationMode switch
        {
            "MentionsOnly" => "Только @упоминания",
            "None" => "Выключены",
            _ => "Все сообщения"
        };
        set
        {
            _settings.NotificationMode = value switch
            {
                "Только @упоминания" => "MentionsOnly",
                "Выключены" => "None",
                _ => "All"
            };
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool DoNotDisturb
    {
        get => _settings.DoNotDisturb;
        set
        {
            if (_settings.DoNotDisturb == value) return;
            _settings.DoNotDisturb = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool MinimizeToTray
    {
        get => _settings.MinimizeToTray;
        set
        {
            if (_settings.MinimizeToTray == value) return;
            _settings.MinimizeToTray = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool OverlayEnabled
    {
        get => _settings.OverlayEnabled;
        set
        {
            if (_settings.OverlayEnabled == value) return;
            _settings.OverlayEnabled = value;
            SaveSettings();
            OnPropertyChanged();
            OverlayToggled?.Invoke(value);
        }
    }

    public bool ShouldShowToast(bool isMention)
    {
        if (DoNotDisturb || IsWindowActive())
            return false;
        return _settings.NotificationMode switch
        {
            "None" => false,
            "MentionsOnly" => isMention,
            _ => true
        };
    }

    // ---------------- Shared Room Music ----------------

    public double MusicVolumePercent
    {
        get => _settings.MusicVolumePercent;
        set
        {
            double clamped = Math.Clamp(value, 0, 200);
            _settings.MusicVolumePercent = clamped;
            if (_settings.MusicMuted && clamped > 0.5)
                IsMusicMuted = false;
            ApplyMusicPlayerVolume();
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(MusicVolumeLabel));
            OnPropertyChanged(nameof(MusicMuteIcon));
        }
    }

    public string MusicVolumeLabel => $"{Math.Round(_settings.MusicVolumePercent)}%";

    public bool IsMusicMuted
    {
        get => _settings.MusicMuted;
        set
        {
            if (_settings.MusicMuted == value) return;
            _settings.MusicMuted = value;
            if (value)
            {
                lock (_musicPlayerLock)
                {
                    _musicPlayer?.Dispose();
                    _musicPlayer = null;
                }
            }
            else
            {
                ApplyMusicPlayerVolume();
            }
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(MusicMuteIcon));
        }
    }

    public string MusicMuteIcon => _settings.MusicMuted || _settings.MusicVolumePercent < 0.5 ? "🔇" : "🎵";

    public bool MusicAutoDucking
    {
        get => _settings.MusicAutoDucking;
        set
        {
            if (_settings.MusicAutoDucking == value) return;
            _settings.MusicAutoDucking = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public string MusicUrlInput
    {
        get => _musicUrlInput;
        set { _musicUrlInput = value; OnPropertyChanged(); }
    }

    public bool HasMusicTrack => _musicState?.CurrentTrack != null;
    public bool IsMusicHost => _musicHost != null;
    public bool IsMusicWaveEnabled => _musicState?.IsWaveEnabled == true;
    public string MusicWaveButtonText => IsMusicWaveEnabled ? "🌊 Волна: ВКЛ" : "🌊 Волна";
    public string MusicTrackTitle => _musicState?.CurrentTrack?.Title ?? "Ничего не играет";
    public string MusicTrackSubtitle => _musicState?.CurrentTrack is { } t
        ? (_musicState.IsLiveWindowCapture
            ? $"Захват окна · {t.AddedBy} (у каждого своя громкость)"
            : $"Заказал: {t.AddedBy} · {FormatTime(_musicState.PositionSeconds)} / {FormatTime(t.DurationSeconds)}")
        : "Название трека, ссылка YouTube / Яндекс или «🎧 Из окна»";
    public string MusicNowPlayingShort => _musicState?.CurrentTrack is { } t ? $"🎵 {t.Title}" : "";
    public double MusicProgressPercent => _musicState?.CurrentTrack is { DurationSeconds: > 0 } t
        ? Math.Clamp(_musicState.PositionSeconds / t.DurationSeconds * 100.0, 0, 100)
        : 0;
    public string MusicPlayPauseIcon => _musicState?.IsPlaying == true ? "⏸" : "▶";
    public string MusicQueueCountText => MusicQueue.Count > 0 ? $"В очереди: {MusicQueue.Count}" : "";
    public bool HasMusicQueue => MusicQueue.Count > 0;

    public async Task ToggleMusicWaveAsync()
    {
        if (!IsInRoom) return;
        try { await _voiceClient.SendMusicCommandAsync("toggle_wave"); }
        catch { }
    }

    public List<CaptureTarget> GetOpenWindowTargets() =>
        CaptureCatalog.Enumerate().Where(t => t.IsWindow).ToList();

    public async Task StartWindowMusicCaptureAsync(CaptureTarget windowTarget)
    {
        if (_musicHost == null)
        {
            StatusMessage = "Захват музыки из окна доступен хосту комнаты.";
            return;
        }
        await _musicHost.StartWindowCaptureAsync(windowTarget, RoomServer.NormalizeNickname(_nickname, "Хост"));
    }

    private static string FormatTime(double sec)
    {
        if (sec <= 0 || double.IsNaN(sec)) return "0:00";
        var ts = TimeSpan.FromSeconds(sec);
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
    }

    public void ToggleMusicMute() => IsMusicMuted = !IsMusicMuted;

    public async Task AddMusicUrlAsync()
    {
        string url = MusicUrlInput.Trim();
        if (string.IsNullOrWhiteSpace(url) || !IsInRoom)
            return;
        MusicUrlInput = "";
        try { await _voiceClient.SendMusicCommandAsync("add_url", url); }
        catch (Exception ex) { StatusMessage = $"Ошибка музыки: {ex.Message}"; }
    }

    public async Task AddMusicFileAsync(string filePath)
    {
        if (!IsInRoom || string.IsNullOrWhiteSpace(filePath))
            return;
        try
        {
            if (_musicHost != null)
            {
                _musicHost.EnqueueFile(filePath, null, RoomServer.NormalizeNickname(_nickname, "Хост"));
            }
            else
            {
                StatusMessage = $"Загрузка трека {System.IO.Path.GetFileName(filePath)}…";
                await _voiceClient.UploadMusicFileAsync(filePath, null, CancellationToken.None);
                StatusMessage = "Трек добавлен в очередь комнаты.";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось добавить трек: {ex.Message}";
        }
    }

    public async Task ToggleMusicPlayPauseAsync()
    {
        if (!IsInRoom) return;
        try { await _voiceClient.SendMusicCommandAsync("play_pause"); }
        catch { }
    }

    public async Task SkipMusicAsync()
    {
        if (!IsInRoom) return;
        try { await _voiceClient.SendMusicCommandAsync("skip"); }
        catch { }
    }

    public async Task StopMusicAsync()
    {
        if (!IsInRoom) return;
        try { await _voiceClient.SendMusicCommandAsync("stop"); }
        catch { }
    }

    public async Task RemoveMusicTrackAsync(string trackId)
    {
        if (!IsInRoom || string.IsNullOrWhiteSpace(trackId)) return;
        try { await _voiceClient.SendMusicCommandAsync("remove", trackId); }
        catch { }
    }

    private readonly object _musicPlayerLock = new();

    private void StartMusicSubscriber()
    {
        StopMusicSubscriber();
        OnPropertyChanged(nameof(IsMusicHost));
        var cts = new CancellationTokenSource();
        _musicSubCts = cts;
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested && _voiceClient.IsConnected)
            {
                try
                {
                    await _voiceClient.SubscribeMusicAsync(OnMusicOpusPacket, cts.Token);
                }
                catch (OperationCanceledException) { break; }
                catch
                {
                    try { await Task.Delay(1500, cts.Token); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }, CancellationToken.None);
    }

    private void OnMusicOpusPacket(byte[] pkt)
    {
        if (_settings.MusicMuted || _isDeafened)
            return;

        // Lazy-create StreamAudioPlayer only when music is actually playing (0 RAM when idle).
        StreamAudioPlayer? player;
        lock (_musicPlayerLock)
        {
            player = _musicPlayer;
            if (player == null)
            {
                player = new StreamAudioPlayer(_selectedOutputDevice?.Id);
                player.Volume = (float)(_settings.MusicVolumePercent / 100.0) * _currentDuckFactor;
                player.Muted = _settings.MusicMuted || _isDeafened;
                _musicPlayer = player;
            }
        }
        player.Push(pkt);
    }

    private void StopMusicSubscriber()
    {
        try { _musicSubCts?.Cancel(); } catch { }
        _musicSubCts?.Dispose();
        _musicSubCts = null;
        lock (_musicPlayerLock)
        {
            _musicPlayer?.Dispose();
            _musicPlayer = null;
        }
        _musicState = null;
        if (_dispatcher.CheckAccess())
        {
            MusicQueue.Clear();
            OnPropertyChanged(nameof(IsMusicHost));
            NotifyMusicStateChanged();
        }
    }

    private void ApplyMusicState(MusicStateInfo state)
    {
        _musicState = state;
        MusicQueue.Clear();
        foreach (var t in state.Queue)
            MusicQueue.Add(t);
        if (state.CurrentTrack == null)
        {
            lock (_musicPlayerLock)
            {
                _musicPlayer?.Dispose();
                _musicPlayer = null;
            }
        }
        else if (state.IsPaused)
        {
            lock (_musicPlayerLock)
                _musicPlayer?.Clear();
        }
        NotifyMusicStateChanged();
    }

    private void NotifyMusicStateChanged()
    {
        OnPropertyChanged(nameof(HasMusicTrack));
        OnPropertyChanged(nameof(IsMusicHost));
        OnPropertyChanged(nameof(IsMusicWaveEnabled));
        OnPropertyChanged(nameof(MusicWaveButtonText));
        OnPropertyChanged(nameof(MusicTrackTitle));
        OnPropertyChanged(nameof(MusicTrackSubtitle));
        OnPropertyChanged(nameof(MusicNowPlayingShort));
        OnPropertyChanged(nameof(MusicProgressPercent));
        OnPropertyChanged(nameof(MusicPlayPauseIcon));
        OnPropertyChanged(nameof(MusicQueueCountText));
        OnPropertyChanged(nameof(HasMusicQueue));
    }

    private void UpdateMusicAutoDucking()
    {
        if (_musicPlayer == null)
            return;
        bool someoneSpeaking = _settings.MusicAutoDucking && Participants.Any(p => p.IsSpeaking);
        if (!someoneSpeaking && _currentDuckFactor >= 0.999f)
            return;
        float target = someoneSpeaking ? 0.35f : 1.0f;
        _currentDuckFactor += (target - _currentDuckFactor) * (someoneSpeaking ? 0.35f : 0.12f);
        if (!someoneSpeaking && _currentDuckFactor > 0.999f)
            _currentDuckFactor = 1.0f;
        ApplyMusicPlayerVolume();
    }

    private void ApplyMusicPlayerVolume()
    {
        lock (_musicPlayerLock)
        {
            if (_musicPlayer == null)
                return;
            _musicPlayer.Muted = _settings.MusicMuted || _isDeafened;
            _musicPlayer.Volume = (float)(_settings.MusicVolumePercent / 100.0) * _currentDuckFactor;
        }
    }

    // ---------------- Soundboard ----------------

    public double SoundboardVolumePercent
    {
        get => _settings.SoundboardVolumePercent;
        set
        {
            double clamped = Math.Clamp(value, 0, 200);
            _settings.SoundboardVolumePercent = clamped;
            Soundboard.Volume = (float)(clamped / 100.0);
            if (_settings.SoundboardMuted && clamped > 0.5)
                IsSoundboardMuted = false;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(SoundboardVolumeLabel));
            OnPropertyChanged(nameof(SoundboardMuteIcon));
        }
    }

    public string SoundboardVolumeLabel => $"{Math.Round(_settings.SoundboardVolumePercent)}%";

    public bool IsSoundboardMuted
    {
        get => _settings.SoundboardMuted;
        set
        {
            if (_settings.SoundboardMuted == value) return;
            _settings.SoundboardMuted = value;
            Soundboard.Muted = value;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(SoundboardMuteIcon));
        }
    }

    public string SoundboardMuteIcon => _settings.SoundboardMuted || _settings.SoundboardVolumePercent < 0.5 ? "🔇" : "🔊";

    public void ToggleSoundboardMute() => IsSoundboardMuted = !IsSoundboardMuted;

    public async Task PlaySoundboardClipAsync(SoundboardClip clip)
    {
        if (!_isDeafened)
            Soundboard.PlayLocalFile(clip.FilePath);
        if (!IsInRoom)
            return;
        try
        {
            var packet = Soundboard.EncodeForNetwork(clip, _voiceClient.LocalPeerId, RoomServer.NormalizeNickname(_nickname, "Гость"));
            await _voiceClient.SendSoundboardClipAsync(packet);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Саундборд: {ex.Message}";
        }
    }

    private void OnRemoteSoundboardPlayed(SoundboardClipPacket clip)
    {
        if (_isDeafened || _settings.SoundboardMuted)
            return;
        Soundboard.PlayRemotePacket(clip);
        StatusMessage = $"🔊 {clip.FromNickname} включил звук: {clip.ClipName}";
    }

    private void EnablePushToTalk(bool enabled)
    {
        _voiceClient.PushToTalkEnabled = enabled;
        _voiceClient.PushToTalkPressed = false;
        EnsureGlobalHookState();
    }

    private void EnsureGlobalHookState()
    {
        bool needHook = _settings.PushToTalk || _settings.MuteHotkey != 0 || _settings.DeafenHotkey != 0 ||
                        _isCapturingPttKey || _isCapturingMuteKey || _isCapturingDeafenKey;
        if (needHook)
        {
            if (_pttHook == null)
            {
                try
                {
                    _pttHook = new PushToTalkHook();
                    _pttHook.PressedChanged += pressed => _voiceClient.PushToTalkPressed = pressed;
                    _pttHook.MuteHotkeyPressed += () => _dispatcher.BeginInvoke(async () => await ToggleMuteAsync());
                    _pttHook.DeafenHotkeyPressed += () => _dispatcher.BeginInvoke(ToggleDeafen);
                }
                catch (Exception ex)
                {
                    StatusMessage = ex.Message;
                    return;
                }
            }
            _pttHook.PushToTalkEnabled = _settings.PushToTalk;
            _pttHook.KeyCode = _settings.PushToTalkKey;
            _pttHook.MuteHotkey = _settings.MuteHotkey;
            _pttHook.DeafenHotkey = _settings.DeafenHotkey;
        }
        else if (_pttHook != null)
        {
            _pttHook.Dispose();
            _pttHook = null;
        }
    }

    public void BeginPushToTalkKeyCapture()
    {
        _isCapturingPttKey = true;
        EnsureGlobalHookState();
        OnPropertyChanged(nameof(PushToTalkKeyText));
        if (_pttHook == null) { _isCapturingPttKey = false; OnPropertyChanged(nameof(PushToTalkKeyText)); return; }
        _pttHook.CaptureNextKey = vk => _dispatcher.BeginInvoke(() =>
        {
            _isCapturingPttKey = false;
            if (vk != 0x1B)
            {
                _settings.PushToTalkKey = vk;
                SaveSettings();
            }
            EnsureGlobalHookState();
            OnPropertyChanged(nameof(PushToTalkKeyText));
        });
    }

    public void BeginMuteHotkeyCapture()
    {
        _isCapturingMuteKey = true;
        EnsureGlobalHookState();
        OnPropertyChanged(nameof(MuteHotkeyText));
        if (_pttHook == null) { _isCapturingMuteKey = false; OnPropertyChanged(nameof(MuteHotkeyText)); return; }
        _pttHook.CaptureNextKey = vk => _dispatcher.BeginInvoke(() =>
        {
            _isCapturingMuteKey = false;
            _settings.MuteHotkey = vk == 0x1B ? 0 : vk; // Esc clears hotkey
            SaveSettings();
            EnsureGlobalHookState();
            OnPropertyChanged(nameof(MuteHotkeyText));
        });
    }

    public void BeginDeafenHotkeyCapture()
    {
        _isCapturingDeafenKey = true;
        EnsureGlobalHookState();
        OnPropertyChanged(nameof(DeafenHotkeyText));
        if (_pttHook == null) { _isCapturingDeafenKey = false; OnPropertyChanged(nameof(DeafenHotkeyText)); return; }
        _pttHook.CaptureNextKey = vk => _dispatcher.BeginInvoke(() =>
        {
            _isCapturingDeafenKey = false;
            _settings.DeafenHotkey = vk == 0x1B ? 0 : vk; // Esc clears hotkey
            SaveSettings();
            EnsureGlobalHookState();
            OnPropertyChanged(nameof(DeafenHotkeyText));
        });
    }

    // ---------------- Screen sharing ----------------

    public CaptureTarget? SelectedCaptureTarget
    {
        get => _selectedCaptureTarget;
        set { _selectedCaptureTarget = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanShareWindowAudioOnly)); }
    }

    public SharePreset SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (value == null) return;
            _selectedPreset = value;
            int index = ScreenCatalog.Presets.ToList().IndexOf(value);
            if (index >= 0)
            {
                _settings.SharePresetIndex = index;
                SaveSettings();
            }
            OnPropertyChanged();
        }
    }

    public bool ShareAudio
    {
        get => _settings.ShareAudio;
        set
        {
            _settings.ShareAudio = value;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanShareWindowAudioOnly));
        }
    }

    public bool ShareWindowAudioOnly
    {
        get => _settings.ShareWindowAudioOnly;
        set
        {
            if (_settings.ShareWindowAudioOnly == value) return;
            _settings.ShareWindowAudioOnly = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool CanShareWindowAudioOnly => SelectedCaptureTarget?.IsWindow == true && ShareAudio && IsNotSharing;

    public double StreamVolumePercent
    {
        get => _settings.StreamVolumePercent;
        set
        {
            _settings.StreamVolumePercent = Math.Clamp(value, 0, 200);
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool IsSharing => _shareController != null || _shareRecoveryCts != null;
    public bool IsNotSharing => !IsSharing;
    public string ShareButtonText => IsSharing ? "⏹ Остановить трансляцию" : "📺 Начать трансляцию";

    public bool IsShareBusy
    {
        get => _isShareBusy;
        private set { _isShareBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsShareEnabled)); }
    }

    public bool IsShareEnabled => !_isShareBusy;

    public void RefreshCaptureTargets()
    {
        string? previousKey = SelectedCaptureTarget?.Key;
        var targets = CaptureCatalog.Enumerate();
        CaptureTargets.Clear();
        foreach (var t in targets)
            CaptureTargets.Add(t);
        SelectedCaptureTarget = targets.FirstOrDefault(t => t.Key == previousKey)
                                ?? targets.FirstOrDefault(t => t.Monitor?.IsPrimary == true)
                                ?? targets.FirstOrDefault();
    }

    public async Task ToggleShareAsync()
    {
        if (IsShareBusy)
            return;

        if (_shareController != null || _shareRecoveryCts != null)
        {
            await StopShareAsync(clearIntent: true);
            StatusMessage = "Трансляция остановлена.";
            return;
        }

        if (!IsInRoom)
        {
            StatusMessage = "Сначала войдите в комнату.";
            return;
        }

        if (CaptureTargets.Count == 0)
            RefreshCaptureTargets();
        var target = SelectedCaptureTarget;
        if (target == null)
        {
            StatusMessage = "Не найдено, что транслировать.";
            return;
        }

        await StartShareInternalAsync(target, SelectedPreset, ShareAudio);
    }

    private async Task<bool> StartShareInternalAsync(CaptureTarget target, SharePreset preset, bool shareAudio)
    {
        IsShareBusy = true;
        try
        {
            var session = await _voiceClient.StartScreenShareAsync(CancellationToken.None);
            var controller = new ScreenShareController(session, target, preset,
                err => _dispatcher.BeginInvoke(async () =>
                {
                    StatusMessage = err;
                    if (_shareController?.Session == session)
                        await StopShareAsync(clearIntent: true);
                }));

            _activeShareIntent = (target, preset, shareAudio);
            _shareController = controller;
            CloseShareAnnotationOverlay();
            _shareAnnotationOverlay = new StreamAnnotationOverlayWindow(target);
            controller.Start();
            NotifyShareChanged();
            StatusMessage = $"Идёт трансляция: {target.DisplayName}";

            if (shareAudio)
            {
                try
                {
                    uint? targetPid = _settings.ShareWindowAudioOnly && target.IsWindow
                        ? CaptureCatalog.GetWindowProcessId(target.Window)
                        : null;
                    _shareAudio = await StreamAudioCapture.StartAsync(
                        packet => session.TrySendAudio(packet),
                        err => _dispatcher.BeginInvoke(() => StatusMessage = err),
                        includeProcessId: targetPid);
                    StatusMessage = targetPid != null
                        ? $"Идёт трансляция (только звук окна): {target.DisplayName}"
                        : $"Идёт трансляция со звуком: {target.DisplayName}";
                }
                catch (Exception ex)
                {
                    StatusMessage = $"Трансляция идёт без звука: {ex.Message}";
                }
            }

            _ = session.Completion.ContinueWith(_ => _dispatcher.BeginInvoke(async () =>
            {
                if (_shareController?.Session == session)
                {
                    await StopShareAsync(clearIntent: false);
                    if (IsInRoom && _voiceClient.IsConnected && _activeShareIntent is { } intent && Volatile.Read(ref _disposed) == 0)
                    {
                        _ = RecoverShareAsync(intent);
                    }
                    else
                    {
                        StatusMessage = "Трансляция прервана (потеряна связь с хостом).";
                    }
                }
            }), TaskScheduler.Default);
            return true;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось начать трансляцию: {ex.Message}";
            return false;
        }
        finally
        {
            IsShareBusy = false;
        }
    }

    private async Task RecoverShareAsync((CaptureTarget Target, SharePreset Preset, bool ShareAudio) intent)
    {
        _shareRecoveryCts?.Cancel();
        var cts = new CancellationTokenSource();
        _shareRecoveryCts = cts;
        NotifyShareChanged();

        try
        {
            int[] delaysMs = [1000, 2000, 3000];
            for (int i = 0; i < delaysMs.Length; i++)
            {
                StatusMessage = $"Переподключение трансляции… (попытка {i + 1} из {delaysMs.Length})";
                await Task.Delay(delaysMs[i], cts.Token);
                if (cts.IsCancellationRequested || !IsInRoom || !_voiceClient.IsConnected || _shareController != null || _activeShareIntent == null)
                    return;

                if (intent.Target.IsWindow && !CaptureCatalog.IsWindow(intent.Target.Window))
                {
                    _activeShareIntent = null;
                    StatusMessage = "Трансляция остановлена: окно закрыто.";
                    return;
                }

                if (await StartShareInternalAsync(intent.Target, intent.Preset, intent.ShareAudio))
                    return;
            }

            _activeShareIntent = null;
            StatusMessage = "Трансляция прервана (потеряна связь с хостом).";
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_shareRecoveryCts, cts))
            {
                _shareRecoveryCts = null;
                cts.Dispose();
                NotifyShareChanged();
            }
        }
    }

    private async Task StopShareAsync(bool clearIntent = true)
    {
        if (clearIntent)
        {
            _activeShareIntent = null;
            _shareRecoveryCts?.Cancel();
            _shareRecoveryCts = null;
        }

        var controller = _shareController;
        var audio = _shareAudio;
        if (_dispatcher.CheckAccess())
            CloseShareAnnotationOverlay();
        else
            _ = _dispatcher.BeginInvoke(CloseShareAnnotationOverlay);

        if (controller == null && audio == null)
            return;

        _shareController = null;
        _shareAudio = null;
        if (_dispatcher.CheckAccess())
            NotifyShareChanged();
        else
            _ = _dispatcher.BeginInvoke(NotifyShareChanged);

        try { if (audio != null) await audio.DisposeAsync(); }
        catch { /* device already gone */ }
        try { if (controller != null) await controller.DisposeAsync(); }
        catch { /* already gone */ }
    }

    private void NotifyShareChanged()
    {
        OnPropertyChanged(nameof(IsSharing));
        OnPropertyChanged(nameof(IsNotSharing));
        OnPropertyChanged(nameof(ShareButtonText));
    }

    private void CloseShareAnnotationOverlay()
    {
        var overlay = _shareAnnotationOverlay;
        _shareAnnotationOverlay = null;
        if (overlay == null)
            return;
        try { overlay.Close(); }
        catch { }
    }

    private InlineStreamViewItem? _focusedStream;

    public InlineStreamViewItem? FocusedStream
    {
        get => _focusedStream;
        private set
        {
            if (!ReferenceEquals(_focusedStream, value))
            {
                _focusedStream = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsStreamFocused));
                OnPropertyChanged(nameof(IsNotStreamFocused));
            }
        }
    }

    public bool IsStreamFocused => _focusedStream != null;
    public bool IsNotStreamFocused => _focusedStream == null;

    /// <summary>Opens a stream inline as a tile inside the voice stage (Discord-style, no separate window).</summary>
    public void WatchInlineStream(ParticipantViewItem participant)
    {
        if (!participant.CanWatch)
            return;

        var existing = ActiveInlineStreams.FirstOrDefault(s => s.PeerId == participant.PeerId);
        if (existing != null)
        {
            ToggleFocusStream(existing);
            return;
        }

        InlineStreamViewItem? tile = null;
        tile = new InlineStreamViewItem(this, _dispatcher, participant.PeerId, participant.Nickname, ended => CloseInlineStream(ended));
        ActiveInlineStreams.Add(tile);
    }

    public void ToggleFocusStream(InlineStreamViewItem? stream)
    {
        if (stream == null)
        {
            FocusedStream = null;
            return;
        }
        FocusedStream = ReferenceEquals(_focusedStream, stream) ? null : stream;
    }

    public void CloseInlineStream(InlineStreamViewItem? stream)
    {
        if (stream == null)
            return;
        if (ReferenceEquals(_focusedStream, stream))
            FocusedStream = null;
        if (ActiveInlineStreams.Remove(stream))
            stream.Dispose();
    }

    public void PopOutInlineStream(InlineStreamViewItem? stream)
    {
        if (stream == null)
            return;
        ushort peerId = stream.PeerId;
        CloseInlineStream(stream);
        OpenStreamWindow(peerId);
    }

    private void CloseAllInlineStreams()
    {
        FocusedStream = null;
        foreach (var s in ActiveInlineStreams.ToList())
            s.Dispose();
        ActiveInlineStreams.Clear();
    }

    /// <summary>Opens (or focuses) the pop-out stream window and switches it to this participant.</summary>
    public void WatchStream(ParticipantViewItem participant)
    {
        if (!participant.CanWatch)
            return;

        var hub = _hubs.FirstOrDefault();
        if (hub == null)
        {
            OpenStreamWindow(participant.PeerId);
            return;
        }

        hub.SwitchTo(participant.PeerId);
        if (hub.WindowState == WindowState.Minimized)
            hub.WindowState = WindowState.Normal;
        hub.Activate();
    }

    /// <summary>Opens an additional stream window (to watch several streams side by side).</summary>
    public StreamHubWindow OpenStreamWindow(ushort peerId)
    {
        var hub = new StreamHubWindow(this, peerId);
        _hubs.Add(hub);
        hub.Closed += (_, _) => _hubs.Remove(hub);
        hub.Show();
        return hub;
    }

    private void CloseAllViewers()
    {
        CloseAllInlineStreams();
        foreach (var hub in _hubs.ToList())
            hub.Close();
        _hubs.Clear();
    }

    // ---------------- Room discovery ----------------

    private void StartRoomDiscovery()
    {
        try
        {
            _roomListener = new RoomListener();
            _roomListener.RoomsChanged += () => _dispatcher.BeginInvoke(RefreshDiscoveredRooms);
            _roomListener.Start();
        }
        catch (Exception)
        {
            // Port busy or no network: the room list just stays empty, joining by IP still works.
            _roomListener = null;
        }
    }

    private void RefreshDiscoveredRooms()
    {
        if (_roomListener == null)
            return;

        var rooms = _roomListener.Rooms
            .Where(r => !(_roomServer != null && r.Port == _roomServer.BoundPort && r.Address.Equals(_roomServer.BindAddress)))
            .ToList();
        DiscoveredRooms.Clear();
        foreach (var r in rooms)
            DiscoveredRooms.Add(r);
        OnPropertyChanged(nameof(HasDiscoveredRooms));
    }

    public async Task JoinDiscoveredRoomAsync(RoomAnnouncement room)
    {
        if (!room.IsCompatible)
        {
            StatusMessage = $"У хоста {room.HostNickname} другая версия LanVoice — обновитесь оба до одной версии.";
            return;
        }

        // Use our address on the same network as the room (e.g. our Radmin IP for a 26.x room).
        if (InterfaceSelector.PickFor(room.Address, Interfaces) is { } local)
            SelectedInterface = local;

        IsJoinTab = true;
        HostAddressInput = room.Endpoint;
        await JoinRoomAsync();
    }

    private void StartBeacon()
    {
        StopBeacon();
        if (_roomServer == null)
            return;
        try
        {
            var bind = _roomServer.BindAddress;
            _roomBeacon = new RoomBeacon(bind, RoomBeacon.DefaultTargets(bind), _roomServer.BoundPort,
                () => (RoomServer.NormalizeNickname(_nickname, "Хост"), _voiceClient.GetParticipants().Count));
            _roomBeacon.Start();
        }
        catch
        {
            _roomBeacon = null; // discovery is a convenience; joining by IP still works
        }
    }

    private void StopBeacon()
    {
        var beacon = _roomBeacon;
        _roomBeacon = null;
        if (beacon != null)
            _ = beacon.DisposeAsync().AsTask();
    }

    // ---------------- Reconnect ----------------

    public void CancelReconnect()
    {
        _reconnectCts?.Cancel();
        _reconnectCts = null;
        _activeShareIntent = null;
        if (IsReconnecting)
        {
            IsReconnecting = false;
            StatusMessage = "Переподключение отменено.";
        }
    }

    private async Task ReconnectLoopAsync(
        (IPAddress Bind, IPAddress Host, int Port, string? Password) target,
        string reason,
        IReadOnlyList<(ushort PeerId, string? EndpointIp)>? migrationCandidates = null,
        ushort localPeerIdBeforeDrop = 0)
    {
        _reconnectCts?.Cancel();
        var cts = new CancellationTokenSource();
        _reconnectCts = cts;
        IsReconnecting = true;
        const int attempts = 20;
        bool canMigrate = migrationCandidates is { Count: >= 2 } && localPeerIdBeforeDrop >= 2;
        int myRank = canMigrate
            ? migrationCandidates!.Select((c, idx) => (c.PeerId, idx)).FirstOrDefault(x => x.PeerId == localPeerIdBeforeDrop, (PeerId: (ushort)0, idx: -1)).idx
            : -1;

        try
        {
            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                StatusMessage = $"{reason} Переподключение… (попытка {attempt} из {attempts})";
                await Task.Delay(attempt == 1 ? 1000 : 3000, cts.Token);
                if (IsInRoom)
                    return;

                if (!await TryEnterRoomLockAsync())
                    return;
                try
                {
                    if (IsInRoom || cts.IsCancellationRequested)
                        return;

                    // 1. Try reconnecting to the original host first.
                    if (await TryReconnectToEndpointAsync(target.Bind, target.Host, target.Port, target.Password, cts.Token))
                        return;

                    // 2. Starting from attempt 3, if >= 2 friends were in the call, run automatic host migration!
                    if (canMigrate && attempt >= 3)
                    {
                        // Check if another peer already took over and is broadcasting on the same port.
                        var discovered = DiscoveredRooms.FirstOrDefault(r =>
                            r.IsCompatible && r.Port == target.Port && !r.Address.Equals(target.Bind));
                        if (discovered != null)
                        {
                            var discoveredBind = InterfaceSelector.PickFor(discovered.Address, Interfaces)?.Address ?? target.Bind;
                            if (await TryReconnectToEndpointAsync(discoveredBind, discovered.Address, discovered.Port, target.Password, cts.Token))
                            {
                                _lastJoin = (discoveredBind, discovered.Address, discovered.Port, target.Password);
                                StatusMessage = $"Комната перенесена к новому хосту ({discovered.HostNickname}).";
                                return;
                            }
                        }

                        // Deterministic election: rank 0 becomes host on attempt 3, rank 1 on attempt 5, etc.
                        int activeRank = Math.Min((attempt - 3) / 2, migrationCandidates!.Count - 1);
                        int maxProbeRank = myRank >= 0 ? Math.Min(activeRank, myRank - 1) : activeRank;
                        for (int r = 0; r <= maxProbeRank; r++)
                        {
                            var candidate = migrationCandidates[r];
                            if (!string.IsNullOrWhiteSpace(candidate.EndpointIp) &&
                                IPAddress.TryParse(candidate.EndpointIp, out var candIp) &&
                                !candIp.Equals(target.Host))
                            {
                                var probeBind = InterfaceSelector.PickFor(candIp, Interfaces)?.Address ?? target.Bind;
                                if (await TryReconnectToEndpointAsync(probeBind, candIp, target.Port, target.Password, cts.Token))
                                {
                                    _lastJoin = (probeBind, candIp, target.Port, target.Password);
                                    StatusMessage = "Хост отключился — подключено к новому хосту комнаты.";
                                    return;
                                }
                            }
                        }

                        if (myRank >= 0 && myRank <= activeRank)
                        {
                            if (await TryPromoteSelfToHostAsync(target.Bind, target.Port, target.Password))
                                return;
                        }
                    }
                }
                catch (Exception) when (!cts.IsCancellationRequested)
                {
                    // host still unreachable: try again
                }
                finally
                {
                    ReleaseRoomLockSafely();
                }
            }

            _activeShareIntent = null;
            StatusMessage = "Не удалось переподключиться к хосту. Попробуйте войти заново или нажмите «Быстрый вход (авто-хост)».";
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_reconnectCts, cts))
            {
                _reconnectCts = null;
                IsReconnecting = false;
            }
        }
    }

    private async Task<bool> TryReconnectToEndpointAsync(IPAddress bind, IPAddress host, int port, string? password, CancellationToken ct)
    {
        try
        {
            PrepareParticipantTracking();
            Chat.IsHost = false;
            await _voiceClient.ConnectRemoteAsync(bind, host, port, Nickname, password, ct);
            bool restarted = Chat.EnterRoom(_voiceClient.RoomId);
            _connectedTargetDisplay = $"{host}:{port}";
            RoomBadgeText = $"Подключено к {_connectedTargetDisplay} (пинг: 0 мс)";
            SecurityBadgeText = string.IsNullOrEmpty(password)
                ? "🔒 AES-256-GCM · Шифрование активно"
                : "🔒 AES-256-GCM · Защищено паролем";
            IsInRoom = true;
            StartMusicSubscriber();
            CheckHostUpdateOffer();
            StatusMessage = restarted
                ? "Связь восстановлена. Хост перезапустил комнату: старые файлы из чата больше недоступны."
                : "Связь восстановлена.";
            PlaySound(SoundEffect.RoomJoined);
            if (!restarted && _activeShareIntent is { } resumeIntent)
            {
                if (!resumeIntent.Target.IsWindow || CaptureCatalog.IsWindow(resumeIntent.Target.Window))
                    _ = _dispatcher.BeginInvoke(async () =>
                    {
                        if (IsInRoom && _voiceClient.IsConnected && _shareController == null && _activeShareIntent != null)
                            await StartShareInternalAsync(resumeIntent.Target, resumeIntent.Preset, resumeIntent.ShareAudio);
                    });
                else
                    _activeShareIntent = null;
            }
            else
            {
                _activeShareIntent = null;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> TryPromoteSelfToHostAsync(IPAddress bind, int port, string? password)
    {
        try
        {
            string roomPassword = password ?? string.Empty;
            PrepareParticipantTracking();
            _roomServer = new RoomServer(bind, port, password: roomPassword)
            {
                ReleaseProvider = ResolveHostRelease
            };
            try
            {
                await _roomServer.StartAsync();
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse && port != 0)
            {
                await _roomServer.DisposeAsync();
                _roomServer = new RoomServer(bind, 0, password: roomPassword)
                {
                    ReleaseProvider = ResolveHostRelease
                };
                await _roomServer.StartAsync();
            }
            _musicHost = CreateMusicHost(_roomServer);
            Chat.IsHost = true;
            await _voiceClient.ConnectLocalAsync(_roomServer, Nickname);
            Chat.EnterRoom(_voiceClient.RoomId);
            StartMusicSubscriber();

            string addr = $"{bind}:{_roomServer.BoundPort}";
            _connectedTargetDisplay = "";
            CopyAddressText = addr;
            ActiveRoomPassword = roomPassword;
            ShowActivePassword = false;
            SecurityBadgeText = string.IsNullOrEmpty(roomPassword)
                ? "🔒 AES-256-GCM · Без пароля (задайте пароль для открытого порта!)"
                : "🔒 AES-256-GCM · Защищено паролем";
            CopyAddressButtonText = SelectedInterface?.IsRadmin == true ? "📋 Копировать Radmin IP" : "📋 Копировать адрес";
            RoomBadgeText = $"Комната активна (авто-хост) · {addr}";
            RoomAddressHint = "";
            IsInRoom = true;
            _lastJoin = null;
            StatusMessage = "Хост отключился — вы автоматически стали новым хостом комнаты.";
            PlaySound(SoundEffect.RoomJoined);
            StartBeacon();
            RefreshDiscoveredRooms();
            return true;
        }
        catch
        {
            await CleanupRoomAsync(clearShareIntent: false);
            return false;
        }
    }

    /// <summary>
    /// Serverless / host-offline quick connect: joins any active room found on Radmin/LAN,
    /// or automatically creates a room on this PC if nobody is hosting yet.
    /// </summary>
    public async Task QuickConnectAsync()
    {
        if (IsInRoom || IsBusy)
            return;

        StatusMessage = "Поиск активной комнаты в сети…";
        RefreshDiscoveredRooms();
        if (DiscoveredRooms.All(r => !r.IsCompatible))
        {
            await Task.Delay(1200);
            RefreshDiscoveredRooms();
        }

        var found = DiscoveredRooms.FirstOrDefault(r => r.IsCompatible);
        if (found != null)
        {
            await JoinDiscoveredRoomAsync(found);
            return;
        }

        // No active room on the network (usual host is offline): host automatically!
        IsHostTab = true;
        if (!string.IsNullOrWhiteSpace(JoinPasswordInput))
            HostPasswordInput = JoinPasswordInput.Trim();
        await CreateRoomAsync();
        if (IsInRoom)
            StatusMessage = "Активных комнат не найдено — вы стали хостом. Друзья увидят вашу комнату в сети.";
    }

    // ---------------- Devices / interfaces ----------------

    public void RefreshInterfaces()
    {
        var result = InterfaceSelector.DiscoverSystemInterfaces();
        Interfaces.Clear();
        foreach (var opt in result.Options)
            Interfaces.Add(opt);

        SelectedInterface = result.Recommended;
        ShowRadminWarning = !result.IsRadminDetected;
        if (!result.IsRadminDetected)
            StatusMessage = "Radmin VPN не обнаружен — запустите Radmin или выберите интерфейс вручную.";
        else
            StatusMessage = $"Выбран Radmin VPN ({result.Recommended.Address})";
    }

    public void RefreshAudioDevices()
    {
        var (inputs, outputs) = WasapiAudioEngine.EnumerateDevices();
        InputDevices.Clear();
        foreach (var d in inputs) InputDevices.Add(d);

        OutputDevices.Clear();
        foreach (var d in outputs) OutputDevices.Add(d);

        _selectedInputDevice = inputs.FirstOrDefault(d => d.Id == _settings.InputDeviceId) ?? inputs.FirstOrDefault();
        _selectedOutputDevice = outputs.FirstOrDefault(d => d.Id == _settings.OutputDeviceId) ?? outputs.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedInputDevice));
        OnPropertyChanged(nameof(SelectedOutputDevice));
    }

    private string _newChannelNameInput = "";

    public string NewChannelNameInput
    {
        get => _newChannelNameInput;
        set { _newChannelNameInput = value; OnPropertyChanged(); }
    }

    public bool CanDragParticipant(ParticipantViewItem? participant) =>
        participant != null && IsInRoom && (_roomServer != null || participant.IsLocal);

    public async Task CreateChannelAsync(string? customName = null)
    {
        if (!IsInRoom) return;
        string name = (customName ?? _newChannelNameInput).Trim();
        NewChannelNameInput = "";
        try
        {
            await _voiceClient.CreateChannelAsync(name);
            PlaySound(SoundEffect.RoomJoined);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось создать канал: {ex.Message}";
        }
    }

    public async Task JoinChannelAsync(int channelId)
    {
        if (!IsInRoom || _voiceClient.LocalChannelId == channelId) return;
        try
        {
            await _voiceClient.JoinChannelAsync(channelId);
            PlaySound(SoundEffect.RoomJoined);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось перейти в канал: {ex.Message}";
        }
    }

    public async Task MovePeerToChannelAsync(ushort peerId, int channelId)
    {
        if (!IsInRoom) return;
        try
        {
            await _voiceClient.MovePeerToChannelAsync(peerId, channelId);
            PlaySound(SoundEffect.PeerJoined);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось переместить участника: {ex.Message}";
        }
    }

    public async Task RenameChannelAsync(int channelId, string newName)
    {
        if (!IsInRoom || string.IsNullOrWhiteSpace(newName)) return;
        try
        {
            await _voiceClient.RenameChannelAsync(channelId, newName.Trim());
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось переименовать канал: {ex.Message}";
        }
    }

    public async Task DeleteChannelAsync(int channelId)
    {
        if (!IsInRoom || channelId == 1) return;
        try
        {
            await _voiceClient.DeleteChannelAsync(channelId);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось удалить канал: {ex.Message}";
        }
    }

    private void RefreshVoiceChannels()
    {
        if (!IsInRoom)
        {
            VoiceChannels.Clear();
            return;
        }

        bool isHost = _roomServer != null;
        int localCh = _voiceClient.LocalChannelId;
        var serverChannels = _voiceClient.GetChannels();
        var byId = serverChannels.ToDictionary(c => c.ChannelId);

        for (int i = VoiceChannels.Count - 1; i >= 0; i--)
        {
            if (!byId.ContainsKey(VoiceChannels[i].ChannelId))
                VoiceChannels.RemoveAt(i);
        }

        foreach (var ch in serverChannels)
        {
            var item = VoiceChannels.FirstOrDefault(v => v.ChannelId == ch.ChannelId);
            if (item == null)
            {
                item = new VoiceChannelViewItem(ch.ChannelId, ch.Name, ch.IsDefault);
                VoiceChannels.Add(item);
            }
            item.Name = ch.Name;
            item.IsCurrentChannel = ch.ChannelId == localCh;
            item.CanRename = isHost || !ch.IsDefault;
            item.CanDelete = isHost && !ch.IsDefault;

            var members = Participants.Where(p => p.ChannelId == ch.ChannelId).ToList();
            for (int m = item.Members.Count - 1; m >= 0; m--)
            {
                if (!members.Contains(item.Members[m]))
                    item.Members.RemoveAt(m);
            }
            foreach (var p in members)
            {
                if (!item.Members.Contains(p))
                    item.Members.Add(p);
            }
        }
        SyncCurrentChannelParticipants();
    }

    private void SyncCurrentChannelParticipants()
    {
        if (!IsInRoom)
        {
            CurrentChannelParticipants.Clear();
            return;
        }
        int localCh = _voiceClient.LocalChannelId;
        var inChannel = Participants.Where(p => p.ChannelId == localCh).ToList();
        for (int i = CurrentChannelParticipants.Count - 1; i >= 0; i--)
        {
            if (!inChannel.Contains(CurrentChannelParticipants[i]))
                CurrentChannelParticipants.RemoveAt(i);
        }
        foreach (var p in inChannel)
        {
            if (!CurrentChannelParticipants.Contains(p))
                CurrentChannelParticipants.Add(p);
        }
    }

    private RoomMusicHost CreateMusicHost(RoomServer server)
    {
        return new RoomMusicHost(server, msg => _dispatcher.BeginInvoke(() => StatusMessage = msg))
        {
            ConfirmYtDlpDownload = () =>
            {
                if (Environment.GetEnvironmentVariable("LANVOICE_DISABLE_TRAY") == "1" ||
                    !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LANVOICE_SETTINGS_PATH")))
                {
                    return false;
                }
                return _dispatcher.Invoke(() =>
                    MessageBox.Show(
                        "Гость запросил трек по ссылке/поиску, но yt-dlp.exe не установлен.\n" +
                        "Скачать официальный yt-dlp.exe с GitHub (с проверкой SHA-256)?",
                        "LanVoice — Музыка",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question,
                        MessageBoxResult.No) == MessageBoxResult.Yes);
            }
        };
    }

    // ---------------- Room lifecycle ----------------

    public async Task CreateRoomAsync()
    {
        if (IsInRoom || IsBusy) return;
        CancelReconnect();
        if (!await TryEnterRoomLockAsync()) return;
        try
        {
            if (IsInRoom || IsBusy) return;
            if (SelectedInterface == null)
            {
                StatusMessage = "Выберите сетевой интерфейс.";
                return;
            }
            if (!int.TryParse(PortInput.Trim(), out int port) || port < 1024 || port > 65535)
            {
                StatusMessage = "Укажите корректный порт (1024–65535).";
                return;
            }

            IsBusy = true;
            try
            {
                _settings.Port = port;
                SaveSettings();

                Chat.ResetForNewRoom();
                PrepareParticipantTracking();
                string roomPassword = HostPasswordInput.Trim();
                _roomServer = new RoomServer(SelectedInterface.Address, port, password: roomPassword)
                {
                    ReleaseProvider = ResolveHostRelease
                };
                await _roomServer.StartAsync();
                _musicHost = CreateMusicHost(_roomServer);
                Chat.IsHost = true;
                await _voiceClient.ConnectLocalAsync(_roomServer, Nickname);
                Chat.EnterRoom(_voiceClient.RoomId);
                StartMusicSubscriber();

                string addr = $"{SelectedInterface.Address}:{_roomServer.BoundPort}";
                _connectedTargetDisplay = "";
                CopyAddressText = addr;
                ActiveRoomPassword = roomPassword;
                ShowActivePassword = false;
                SecurityBadgeText = string.IsNullOrEmpty(roomPassword)
                    ? "🔒 AES-256-GCM · Без пароля (задайте пароль для открытого порта!)"
                    : "🔒 AES-256-GCM · Защищено паролем";

                if (SelectedInterface.IsRadmin)
                {
                    CopyAddressButtonText = "📋 Копировать Radmin IP";
                    RoomBadgeText = $"Комната активна · {addr}";
                    RoomAddressHint = "";
                }
                else if (IPAddress.IsLoopback(SelectedInterface.Address))
                {
                    CopyAddressButtonText = "📋 Копировать адрес";
                    RoomBadgeText = $"Комната активна · {addr}";
                    RoomAddressHint = "";
                }
                else
                {
                    CopyAddressButtonText = "📋 Копировать локальный IP";
                    RoomBadgeText = $"Комната активна · LAN {addr}";
                    RoomAddressHint = $"Для входа из интернета друг вводит внешний IP роутера:{_roomServer.BoundPort} и пароль комнаты.";
                }

                IsInRoom = true;
                StatusMessage = string.IsNullOrEmpty(roomPassword)
                    ? "Комната активна (шифрование AES-256-GCM). Рекомендуется задать пароль."
                    : "Комната активна и защищена паролем (AES-256-GCM + защита от подбора).";
                PlaySound(SoundEffect.RoomJoined);
                StartBeacon();
                RefreshDiscoveredRooms();
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                StatusMessage = $"Порт {port} уже занят — укажите другой порт.";
                await CleanupRoomAsync();
            }
            catch (Exception ex)
            {
                StatusMessage = $"Не удалось создать комнату: {ex.Message}";
                await CleanupRoomAsync();
            }
            finally
            {
                IsBusy = false;
            }
        }
        finally
        {
            ReleaseRoomLockSafely();
        }
    }

    public async Task JoinRoomAsync()
    {
        if (IsInRoom || IsBusy) return;
        CancelReconnect();
        if (!await TryEnterRoomLockAsync()) return;
        try
        {
            if (IsInRoom || IsBusy) return;
            if (SelectedInterface == null)
            {
                StatusMessage = "Выберите сетевой интерфейс.";
                return;
            }
            if (!TryParseHostPort(HostAddressInput, AudioConstants.DefaultPort, out var hostIp, out int port))
            {
                StatusMessage = "Введите корректный IP хоста (например, 26.14.55.12 или 26.14.55.12:7777).";
                return;
            }

            IsBusy = true;
            StatusMessage = $"Подключение к {hostIp}:{port}...";
            try
            {
                Chat.ResetForNewRoom();
                Chat.IsHost = false;
                PrepareParticipantTracking();
                string joinPassword = JoinPasswordInput.Trim();
                await _voiceClient.ConnectRemoteAsync(SelectedInterface.Address, hostIp!, port, Nickname, joinPassword);
                Chat.EnterRoom(_voiceClient.RoomId);
                _lastJoin = (SelectedInterface.Address, hostIp!, port, joinPassword);
                _connectedTargetDisplay = $"{hostIp}:{port}";
                CopyAddressText = "";
                ActiveRoomPassword = "";
                RoomAddressHint = "";
                SecurityBadgeText = string.IsNullOrEmpty(joinPassword)
                    ? "🔒 AES-256-GCM · Шифрование активно"
                    : "🔒 AES-256-GCM · Защищено паролем";
                RoomBadgeText = $"Подключено к {_connectedTargetDisplay} (пинг: 0 мс)";
                IsInRoom = true;
                StartMusicSubscriber();
                CheckHostUpdateOffer();
                StatusMessage = "Защищённое соединение установлено (AES-256-GCM).";
                PlaySound(SoundEffect.RoomJoined);
            }
            catch (Exception ex)
            {
                StatusMessage = $"Ошибка подключения: {ex.Message}";
            }
            finally
            {
                IsBusy = false;
            }
        }
        finally
        {
            ReleaseRoomLockSafely();
        }
    }

    public async Task LeaveRoomAsync()
    {
        if (IsBusy) return;
        if (!await TryEnterRoomLockAsync()) return;
        try
        {
            if (IsBusy) return;
            IsBusy = true;
            CancelReconnect();
            _lastJoin = null;
            try
            {
                bool wasInRoom = IsInRoom;
                await CleanupRoomAsync();
                StatusMessage = "Вы вышли из комнаты.";
                if (wasInRoom)
                    PlaySound(SoundEffect.RoomLeft);
            }
            finally
            {
                IsBusy = false;
            }
        }
        finally
        {
            ReleaseRoomLockSafely();
        }
    }

    public async Task ToggleMuteAsync()
    {
        bool next = !IsMuted;
        await _voiceClient.SetMutedAsync(next);
        IsMuted = next;
        PlaySound(next ? SoundEffect.Mute : SoundEffect.Unmute);
    }

    public void ToggleDeafen()
    {
        bool next = !IsDeafened;
        _voiceClient.SetDeafened(next);
        IsDeafened = next;
        ApplyMusicPlayerVolume();
        PlaySound(next ? SoundEffect.Mute : SoundEffect.Unmute);
    }

    public void GenerateRoomPassword()
    {
        HostPasswordInput = SecureTransport.GenerateReadablePassword();
        StatusMessage = "Сгенерирован новый пароль комнаты.";
    }

    public void ToggleActivePasswordVisibility() => ShowActivePassword = !ShowActivePassword;

    public void CopyRoomPassword()
    {
        if (string.IsNullOrEmpty(ActiveRoomPassword)) return;
        try
        {
            Clipboard.SetText(ActiveRoomPassword);
            StatusMessage = "Пароль комнаты скопирован в буфер обмена.";
        }
        catch (ExternalException)
        {
            StatusMessage = "Не удалось скопировать пароль: буфер обмена занят.";
        }
    }

    public void CopyHostAddress()
    {
        if (string.IsNullOrEmpty(CopyAddressText)) return;
        try
        {
            Clipboard.SetText(CopyAddressText);
            StatusMessage = $"Адрес {CopyAddressText} скопирован.";
        }
        catch (ExternalException)
        {
            StatusMessage = "Не удалось скопировать адрес: буфер обмена занят.";
        }
    }

    private void PlaySound(SoundEffect effect)
    {
        // Deafened or DND users hear no notification chimes (mute/unmute feedback still plays).
        if ((_isDeafened || _settings.DoNotDisturb) && effect is not (SoundEffect.Mute or SoundEffect.Unmute))
            return;
        _audioEngine.Sfx.Play(effect);
    }

    private List<(ushort PeerId, string? EndpointIp)> _lastMigrationCandidates = [];
    private ushort _lastLocalPeerId;

    private async Task HandleUnexpectedDisconnectAsync(string reason)
    {
        if (!await TryEnterRoomLockAsync()) return;
        bool wasClient = _roomServer == null && _lastJoin != null;
        var migrationCandidates = _lastMigrationCandidates.ToList();
        ushort localPeerIdBeforeDrop = _lastLocalPeerId;
        try
        {
            await CleanupRoomAsync(clearShareIntent: !wasClient);
            StatusMessage = reason;
            PlaySound(SoundEffect.RoomLeft);
        }
        finally
        {
            ReleaseRoomLockSafely();
        }

        // Like Discord: a dropped connection is retried automatically (Radmin VPN hiccups, host Wi-Fi blips),
        // and if the host left while >= 2 friends remain, the lowest-ID peer automatically takes over as host.
        if (wasClient && _lastJoin is { } target && Volatile.Read(ref _disposed) == 0)
            await ReconnectLoopAsync(target, reason, migrationCandidates, localPeerIdBeforeDrop);
    }

    private async Task CleanupRoomAsync(bool clearShareIntent = true)
    {
        StopBeacon();
        StopMusicSubscriber();
        if (_musicHost != null)
        {
            await _musicHost.DisposeAsync();
            _musicHost = null;
        }
        await StopShareAsync(clearIntent: clearShareIntent);
        if (_dispatcher.CheckAccess())
            CloseAllViewers();
        await _voiceClient.DisconnectAsync();
        if (_roomServer != null)
        {
            await _roomServer.DisposeAsync();
            _roomServer = null;
        }
        ActiveRoomPassword = "";
        ShowActivePassword = false;
        RoomAddressHint = "";

        IsInRoom = false;
        Chat.IsHost = false;
        _connectedTargetDisplay = "";
        CopyAddressText = "";
        RoomBadgeText = "";
        if (_dispatcher.CheckAccess())
        {
            Participants.Clear();
            CurrentChannelParticipants.Clear();
            VoiceChannels.Clear();
            LiveStreams.Clear();
        }
    }

    // ---------------- Participants ----------------

    private void PrepareParticipantTracking()
    {
        _knownPeers.Clear();
        _participantsPrimed = false;
    }

    private void RefreshParticipants()
    {
        var snapshots = _voiceClient.GetParticipants();
        if (_voiceClient.IsConnected && snapshots.Count > 0)
        {
            _lastLocalPeerId = _voiceClient.LocalPeerId;
            _lastMigrationCandidates = snapshots
                .Where(s => !s.IsHost)
                .OrderBy(s => s.PeerId)
                .Select(s => (s.PeerId, s.EndpointIp))
                .ToList();
        }
        var byId = snapshots.ToDictionary(s => s.PeerId);

        bool chime = _participantsPrimed && _isInRoom;
        foreach (var id in _knownPeers.Where(id => !byId.ContainsKey(id)).ToList())
        {
            _knownPeers.Remove(id);
            if (chime && id != _voiceClient.LocalPeerId)
                PlaySound(SoundEffect.PeerLeft);
        }
        foreach (var snap in snapshots)
        {
            if (_knownPeers.Add(snap.PeerId) && chime && snap.PeerId != _voiceClient.LocalPeerId)
                PlaySound(SoundEffect.PeerJoined);
        }
        if (_isInRoom && snapshots.Count > 0)
            _participantsPrimed = true;

        for (int i = Participants.Count - 1; i >= 0; i--)
        {
            if (!byId.ContainsKey(Participants[i].PeerId))
                Participants.RemoveAt(i);
        }

        foreach (var snap in snapshots)
        {
            var existing = Participants.FirstOrDefault(p => p.PeerId == snap.PeerId);
            if (existing != null)
            {
                if (!existing.IsStreaming && snap.IsStreaming && !existing.IsLocal && chime)
                    PlaySound(SoundEffect.StreamStarted);
                existing.IsMuted = snap.IsMuted;
                existing.IsSpeaking = snap.IsSpeaking;
                existing.IsStreaming = snap.IsStreaming;
                existing.StreamViewers = snap.StreamViewers;
                existing.AvatarBase64 = snap.AvatarBase64;
                existing.ChannelId = snap.ChannelId;
            }
            else
            {
                string key = snap.Nickname.ToLowerInvariant();
                bool isLocal = snap.PeerId == _voiceClient.LocalPeerId;
                var item = new ParticipantViewItem(snap, isLocal, (id, vol) =>
                {
                    _voiceClient.SetPeerVolume(id, vol);
                    if (Math.Abs(vol - 1f) < 0.005f)
                        _settings.PeerVolumes.Remove(key);
                    else
                        _settings.PeerVolumes[key] = Math.Round(vol * 100, 1);
                    SaveSettings();
                });
                Participants.Add(item);
                // Remembered per-person volume (Discord keeps it between sessions too).
                if (!isLocal && _settings.PeerVolumes.TryGetValue(key, out double saved))
                    item.VolumePercent = (float)saved;
            }
        }

        SyncLiveStreams();
        RefreshVoiceChannels();
        Chat.MentionNames = Participants.Where(p => !p.IsLocal).Select(p => p.Nickname).ToList();
        Chat.SyncPeerAvatars(snapshots);
    }

    private void SyncLiveStreams()
    {
        var live = Participants.Where(p => p.CanWatch).ToList();
        for (int i = LiveStreams.Count - 1; i >= 0; i--)
        {
            if (!live.Contains(LiveStreams[i]))
                LiveStreams.RemoveAt(i);
        }
        foreach (var p in live)
        {
            if (!LiveStreams.Contains(p))
                LiveStreams.Add(p);
        }
    }

    private void RefreshParticipantSpeakingStates()
    {
        var snapshots = _voiceClient.GetParticipants();
        foreach (var snap in snapshots)
        {
            var item = Participants.FirstOrDefault(p => p.PeerId == snap.PeerId);
            if (item != null)
            {
                item.IsSpeaking = snap.IsSpeaking;
                item.IsMuted = snap.IsMuted;
            }
        }
    }

    private void UpdateRoomBanner(int rtt)
    {
        if (_roomServer == null && IsInRoom && !string.IsNullOrEmpty(_connectedTargetDisplay))
        {
            string dot = rtt < 60 ? "🟢" : rtt <= 150 ? "🟡" : "🔴";
            RoomBadgeText = $"{dot} {_connectedTargetDisplay} ({rtt} мс)";
        }
    }

    private static bool TryParseHostPort(string raw, int defaultPort, out IPAddress? ip, out int port)
    {
        ip = null;
        port = defaultPort;
        string trimmed = raw.Trim();
        if (string.IsNullOrEmpty(trimmed)) return false;

        int colon = trimmed.LastIndexOf(':');
        if (colon > 0)
        {
            string ipPart = trimmed[..colon];
            string portPart = trimmed[(colon + 1)..];
            if (!int.TryParse(portPart, out port) || port < 1 || port > 65535)
                return false;
            return IPAddress.TryParse(ipPart, out ip) && ip.AddressFamily == AddressFamily.InterNetwork;
        }

        return IPAddress.TryParse(trimmed, out ip) && ip.AddressFamily == AddressFamily.InterNetwork;
    }

    // ---------------- Infrastructure ----------------

    private async Task<bool> TryEnterRoomLockAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        try
        {
            await _roomLock.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            ReleaseRoomLockSafely();
            return false;
        }

        return true;
    }

    private void ReleaseRoomLockSafely()
    {
        try
        {
            _roomLock.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void SaveSettings()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>Must be called on the UI thread before disposal (DispatcherTimer and windows are thread-affine).</summary>
    public void StopTimersAndFlushSettings()
    {
        CloseAllViewers();
        _pttHook?.Dispose();
        _pttHook = null;
        _uiTimer.Stop();
        _audioRestartTimer.Stop();
        if (_saveTimer.IsEnabled)
        {
            _saveTimer.Stop();
            AppSettingsStore.Save(_settings);
        }
    }

    private void ScheduleAudioRestart(bool isInput)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (isInput)
            _restartInputPending = true;
        else
            _restartOutputPending = true;

        _audioRestartTimer.Stop();
        _audioRestartTimer.Start();
    }

    private void RestartLostAudioStreams()
    {
        _audioRestartTimer.Stop();
        if (Volatile.Read(ref _disposed) != 0)
            return;

        // The selected device may be gone: the engine falls back to the default device.
        if (_restartInputPending)
        {
            _restartInputPending = false;
            _audioEngine.StartInput(_selectedInputDevice?.Id);
        }

        if (_restartOutputPending)
        {
            _restartOutputPending = false;
            _audioEngine.StartOutput(_selectedOutputDevice?.Id);
        }

        StatusMessage = "Аудиоустройство переподключено.";
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_dispatcher.CheckAccess())
            StopTimersAndFlushSettings();
        _updateCts.Cancel();
        _updateCts.Dispose();
        _reconnectCts?.Cancel();
        StopBeacon();
        if (_roomListener != null)
            await _roomListener.DisposeAsync();
        await StopShareAsync();
        _audioEngine.Dispose();
        Soundboard.Dispose();
        Gifs.Dispose();
        Chat.Dispose();

        bool lockAcquired = false;
        try
        {
            await _roomLock.WaitAsync();
            lockAcquired = true;
            await CleanupRoomAsync();
            await _voiceClient.DisposeAsync();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            if (lockAcquired)
                ReleaseRoomLockSafely();
            _roomLock.Dispose();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
