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
using LanVoice.App.Views;
using LanVoice.Core.Audio;
using LanVoice.Core.Network;
using LanVoice.Core.Protocol;
using LanVoice.Core.Session;
using LanVoice.Core.Storage;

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

    private RoomListener? _roomListener;
    private RoomBeacon? _roomBeacon;
    private (IPAddress Bind, IPAddress Host, int Port, string? Password)? _lastJoin;
    private CancellationTokenSource? _reconnectCts;
    private bool _isReconnecting;

    public MainViewModel(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _settings = AppSettingsStore.Load();
        Stickers = new StickerLibrary();
        Gifs = new GifSearchService(dispatcher);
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
        _voiceClient.RttUpdated += rtt => _dispatcher.BeginInvoke(() => UpdateRoomBanner(rtt));
        _voiceClient.ChatMessageReceived += msg => _dispatcher.BeginInvoke(() => Chat.OnMessage(msg));
        _voiceClient.ChatMessageUpdated += msg => _dispatcher.BeginInvoke(() => Chat.OnMessageUpdated(msg));
        _voiceClient.PeerTyping += (id, nick) => _dispatcher.BeginInvoke(() => Chat.OnPeerTyping(id, nick));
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

        _audioEngine.StartInput(_selectedInputDevice?.Id);
        _audioEngine.StartOutput(_selectedOutputDevice?.Id);

        if (_settings.PushToTalk)
            EnablePushToTalk(true);

        StartRoomDiscovery();

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _uiTimer.Tick += (_, _) =>
        {
            MicLevelPercent = _voiceClient.LocalMicLevelPercent;
            if (_isInRoom)
                RefreshParticipantSpeakingStates();
        };
        _uiTimer.Start();
    }

    /// <summary>Set by the window: whether it is the foreground window (for message chimes).</summary>
    public Func<bool> IsWindowActive { get; set; } = () => true;

    /// <summary>Set by the window: flashes the taskbar button.</summary>
    public Action FlashWindow { get; set; } = () => { };

    public ObservableCollection<NetworkEndpointOption> Interfaces { get; } = [];
    public ObservableCollection<AudioDeviceItem> InputDevices { get; } = [];
    public ObservableCollection<AudioDeviceItem> OutputDevices { get; } = [];
    public ObservableCollection<ParticipantViewItem> Participants { get; } = [];
    public ObservableCollection<ParticipantViewItem> LiveStreams { get; } = [];
    public ObservableCollection<InlineStreamViewItem> ActiveInlineStreams { get; } = [];
    public ObservableCollection<CaptureTarget> CaptureTargets { get; } = [];
    public ObservableCollection<RoomAnnouncement> DiscoveredRooms { get; } = [];
    public bool HasDiscoveredRooms => DiscoveredRooms.Count > 0;
    public IReadOnlyList<SharePreset> SharePresets => ScreenCatalog.Presets;
    public ChatViewModel Chat { get; }
    public StickerLibrary Stickers { get; }
    public GifSearchService Gifs { get; }
    public VoiceClient Client => _voiceClient;
    public IReadOnlyList<StreamHubWindow> StreamWindows => _hubs;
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
            OnPropertyChanged();
        }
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

    private void EnablePushToTalk(bool enabled)
    {
        _voiceClient.PushToTalkEnabled = enabled;
        _voiceClient.PushToTalkPressed = false;
        if (enabled)
        {
            if (_pttHook == null)
            {
                try
                {
                    _pttHook = new PushToTalkHook { KeyCode = _settings.PushToTalkKey };
                    _pttHook.PressedChanged += pressed => _voiceClient.PushToTalkPressed = pressed;
                }
                catch (Exception ex)
                {
                    StatusMessage = ex.Message;
                }
            }
        }
        else if (!_isCapturingPttKey)
        {
            _pttHook?.Dispose();
            _pttHook = null;
        }
    }

    public void BeginPushToTalkKeyCapture()
    {
        if (_pttHook == null)
        {
            try { _pttHook = new PushToTalkHook { KeyCode = _settings.PushToTalkKey }; }
            catch (Exception ex) { StatusMessage = ex.Message; return; }
            _pttHook.PressedChanged += pressed => _voiceClient.PushToTalkPressed = pressed;
        }

        _isCapturingPttKey = true;
        OnPropertyChanged(nameof(PushToTalkKeyText));
        _pttHook.CaptureNextKey = vk => _dispatcher.BeginInvoke(() =>
        {
            _isCapturingPttKey = false;
            if (vk != 0x1B) // Esc cancels
            {
                _settings.PushToTalkKey = vk;
                SaveSettings();
                if (_pttHook != null)
                    _pttHook.KeyCode = vk;
            }
            if (!PushToTalk)
            {
                _pttHook?.Dispose();
                _pttHook = null;
            }
            OnPropertyChanged(nameof(PushToTalkKeyText));
        });
    }

    // ---------------- Screen sharing ----------------

    public CaptureTarget? SelectedCaptureTarget
    {
        get => _selectedCaptureTarget;
        set { _selectedCaptureTarget = value; OnPropertyChanged(); }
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
        }
    }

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
            controller.Start();
            NotifyShareChanged();
            StatusMessage = $"Идёт трансляция: {target.DisplayName}";

            if (shareAudio)
            {
                try
                {
                    _shareAudio = await StreamAudioCapture.StartAsync(
                        packet => session.TrySendAudio(packet),
                        err => _dispatcher.BeginInvoke(() => StatusMessage = err));
                    StatusMessage = $"Идёт трансляция со звуком: {target.DisplayName}";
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
                        if (discovered != null && await TryReconnectToEndpointAsync(target.Bind, discovered.Address, discovered.Port, target.Password, cts.Token))
                        {
                            _lastJoin = (target.Bind, discovered.Address, discovered.Port, target.Password);
                            StatusMessage = $"Комната перенесена к новому хосту ({discovered.HostNickname}).";
                            return;
                        }

                        // Deterministic election: rank 0 becomes host on attempt 3, rank 1 on attempt 5, etc.
                        int activeRank = Math.Min((attempt - 3) / 2, migrationCandidates!.Count - 1);
                        if (myRank >= 0 && myRank <= activeRank)
                        {
                            if (await TryPromoteSelfToHostAsync(target.Bind, target.Port, target.Password))
                                return;
                        }
                        else
                        {
                            var elected = migrationCandidates[activeRank];
                            if (!string.IsNullOrWhiteSpace(elected.EndpointIp) &&
                                IPAddress.TryParse(elected.EndpointIp, out var electedIp) &&
                                !electedIp.Equals(target.Host) &&
                                await TryReconnectToEndpointAsync(target.Bind, electedIp, target.Port, target.Password, cts.Token))
                            {
                                _lastJoin = (target.Bind, electedIp, target.Port, target.Password);
                                StatusMessage = "Хост отключился — подключено к новому хосту комнаты.";
                                return;
                            }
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
            _roomServer = new RoomServer(bind, port, password: roomPassword);
            await _roomServer.StartAsync();
            Chat.IsHost = true;
            await _voiceClient.ConnectLocalAsync(_roomServer, Nickname);
            Chat.EnterRoom(_voiceClient.RoomId);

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
                _roomServer = new RoomServer(SelectedInterface.Address, port, password: roomPassword);
                await _roomServer.StartAsync();
                Chat.IsHost = true;
                await _voiceClient.ConnectLocalAsync(_roomServer, Nickname);
                Chat.EnterRoom(_voiceClient.RoomId);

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
        // Deafened users hear nothing, chimes included (as in Discord).
        if (!_isDeafened || effect is SoundEffect.Mute or SoundEffect.Unmute)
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
            RoomBadgeText = $"Подключено к {_connectedTargetDisplay} (пинг: {rtt} мс)";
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
        _reconnectCts?.Cancel();
        StopBeacon();
        if (_roomListener != null)
            await _roomListener.DisposeAsync();
        await StopShareAsync();
        _audioEngine.Dispose();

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
