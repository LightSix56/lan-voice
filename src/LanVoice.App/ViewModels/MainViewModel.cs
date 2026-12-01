using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using LanVoice.App.Audio;
using LanVoice.App.Sharing;
using LanVoice.App.Views;
using LanVoice.Core.Audio;
using LanVoice.Core.Network;
using LanVoice.Core.Session;
using LanVoice.Core.Storage;

namespace LanVoice.App.ViewModels;

public sealed class ParticipantViewItem : INotifyPropertyChanged
{
    private readonly Action<ushort, float> _onVolumeChanged;
    private float _volumePercent;
    private bool _isSpeaking;
    private bool _isMuted;
    private bool _isStreaming;

    public ParticipantViewItem(ParticipantSnapshot snapshot, bool isLocal, Action<ushort, float> onVolumeChanged)
    {
        PeerId = snapshot.PeerId;
        Nickname = snapshot.Nickname;
        IsHost = snapshot.IsHost;
        IsLocal = isLocal;
        _isMuted = snapshot.IsMuted;
        _isSpeaking = snapshot.IsSpeaking;
        _isStreaming = snapshot.IsStreaming;
        _volumePercent = snapshot.Volume * 100f;
        _onVolumeChanged = onVolumeChanged;
    }

    public ushort PeerId { get; }
    public string Nickname { get; }
    public bool IsHost { get; }
    public bool IsLocal { get; }
    public bool CanAdjustVolume => !IsLocal;
    public string RoleLabel => IsLocal ? "(Вы)" : IsHost ? "(Хост)" : "";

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
            }
        }
    }

    public bool CanWatch => _isStreaming && !IsLocal;

    public float VolumePercent
    {
        get => _volumePercent;
        set
        {
            float clamped = Math.Clamp(value, 0f, 200f);
            if (Math.Abs(_volumePercent - clamped) > 0.1f)
            {
                _volumePercent = clamped;
                _onVolumeChanged(PeerId, clamped / 100f);
                OnPropertyChanged();
                OnPropertyChanged(nameof(VolumeLabel));
            }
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
    private string _statusMessage = "Готов к подключению";
    private bool _showRadminWarning;
    private double _micLevelPercent;
    private int _vadThresholdPercent;
    private bool _isMuted;
    private bool _isDeafened;
    private MonitorItem? _selectedMonitor;
    private SharePreset _selectedPreset;
    private ScreenShareController? _shareController;
    private bool _isShareBusy;
    private readonly Dictionary<ushort, StreamViewerWindow> _viewers = new();

    public MainViewModel(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _settings = AppSettingsStore.Load();
        Chat = new ChatViewModel(_voiceClient, dispatcher, msg => StatusMessage = msg);
        _selectedPreset = ScreenCatalog.Presets[Math.Clamp(_settings.SharePresetIndex, 0, ScreenCatalog.Presets.Count - 1)];
        _nickname = _settings.Nickname;
        _hostAddressInput = _settings.LastHostAddress;
        _portInput = _settings.Port.ToString();
        _vadThresholdPercent = Math.Clamp(_settings.VadThresholdPercent, 0, 100);
        _voiceClient.VadThresholdPercent = _vadThresholdPercent;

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
        _voiceClient.Disconnected += reason => _ = _dispatcher.InvokeAsync(async () => await HandleUnexpectedDisconnectAsync(reason));

        _audioEngine = new WasapiAudioEngine(
            frame => _voiceClient.SubmitCaptureFrame(frame),
            frame => _voiceClient.ReadMixedOutputFrame(frame),
            err => _dispatcher.BeginInvoke(() => StatusMessage = err),
            isInput => _dispatcher.BeginInvoke(() => ScheduleAudioRestart(isInput)));

        RefreshInterfaces();
        RefreshAudioDevices();
        RefreshMonitors();

        _audioEngine.StartInput(_selectedInputDevice?.Id);
        _audioEngine.StartOutput(_selectedOutputDevice?.Id);

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _uiTimer.Tick += (_, _) =>
        {
            MicLevelPercent = _voiceClient.LocalMicLevelPercent;
            if (_isInRoom)
                RefreshParticipantSpeakingStates();
        };
        _uiTimer.Start();
    }

    public ObservableCollection<NetworkEndpointOption> Interfaces { get; } = [];
    public ObservableCollection<AudioDeviceItem> InputDevices { get; } = [];
    public ObservableCollection<AudioDeviceItem> OutputDevices { get; } = [];
    public ObservableCollection<ParticipantViewItem> Participants { get; } = [];
    public ObservableCollection<MonitorItem> Monitors { get; } = [];
    public IReadOnlyList<SharePreset> SharePresets => ScreenCatalog.Presets;
    public ChatViewModel Chat { get; }

    public MonitorItem? SelectedMonitor
    {
        get => _selectedMonitor;
        set { _selectedMonitor = value; OnPropertyChanged(); }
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

    public bool IsSharing => _shareController != null;
    public bool IsNotSharing => _shareController == null;
    public string ShareButtonText => IsSharing ? "Остановить трансляцию" : "Начать трансляцию";

    public bool IsShareBusy
    {
        get => _isShareBusy;
        private set { _isShareBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsShareEnabled)); }
    }

    public bool IsShareEnabled => !_isShareBusy;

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
        set { _nickname = value; _settings.Nickname = value; SaveSettings(); OnPropertyChanged(); }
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

    public string VadThresholdLabel => $"Порог VAD: {_vadThresholdPercent}%";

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

    public string MuteButtonText => IsMuted ? "Микрофон выкл." : "Микрофон вкл.";
    public string DeafenButtonText => IsDeafened ? "Звук выкл." : "Звук вкл.";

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

    public async Task CreateRoomAsync()
    {
        if (IsInRoom || IsBusy) return;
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
                _roomServer = new RoomServer(SelectedInterface.Address, port);
                await _roomServer.StartAsync();
                await _voiceClient.ConnectLocalAsync(_roomServer, Nickname);

                string addr = $"{SelectedInterface.Address}:{_roomServer.BoundPort}";
                _connectedTargetDisplay = "";
                CopyAddressText = addr;
                RoomBadgeText = $"Комната создана: {addr}";
                IsInRoom = true;
                StatusMessage = "Комната активна. Отправьте IP другу.";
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
                await _voiceClient.ConnectRemoteAsync(SelectedInterface.Address, hostIp!, port, Nickname);
                _connectedTargetDisplay = $"{hostIp}:{port}";
                CopyAddressText = "";
                RoomBadgeText = $"Подключено к {_connectedTargetDisplay} (пинг: 0 мс)";
                IsInRoom = true;
                StatusMessage = "Связь установлена.";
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
            try
            {
                await CleanupRoomAsync();
                StatusMessage = "Вы вышли из комнаты.";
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
    }

    public void ToggleDeafen()
    {
        bool next = !IsDeafened;
        _voiceClient.SetDeafened(next);
        IsDeafened = next;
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

    public void RefreshMonitors()
    {
        var previous = SelectedMonitor;
        var monitors = ScreenCatalog.EnumerateMonitors();
        if (monitors.SequenceEqual(Monitors))
            return;

        Monitors.Clear();
        foreach (var m in monitors)
            Monitors.Add(m);
        SelectedMonitor = monitors.FirstOrDefault(m => m == previous)
                          ?? monitors.FirstOrDefault(m => m.IsPrimary)
                          ?? monitors.FirstOrDefault();
    }

    public async Task ToggleShareAsync()
    {
        if (IsShareBusy)
            return;

        if (_shareController != null)
        {
            await StopShareAsync();
            StatusMessage = "Трансляция остановлена.";
            return;
        }

        if (!IsInRoom)
        {
            StatusMessage = "Сначала войдите в комнату.";
            return;
        }

        if (Monitors.Count == 0)
            RefreshMonitors();
        var monitor = SelectedMonitor;
        if (monitor == null)
        {
            StatusMessage = "Не найден ни один экран.";
            return;
        }

        IsShareBusy = true;
        try
        {
            var session = await _voiceClient.StartScreenShareAsync(CancellationToken.None);
            var controller = new ScreenShareController(session, monitor, SelectedPreset,
                err => _dispatcher.BeginInvoke(async () =>
                {
                    StatusMessage = err;
                    if (_shareController?.Session == session)
                        await StopShareAsync();
                }));

            _shareController = controller;
            controller.Start();
            NotifyShareChanged();
            StatusMessage = $"Идёт трансляция: {monitor.DisplayName}";

            _ = session.Completion.ContinueWith(_ => _dispatcher.BeginInvoke(async () =>
            {
                if (_shareController?.Session == session)
                {
                    await StopShareAsync();
                    StatusMessage = "Трансляция прервана (потеряна связь с хостом).";
                }
            }), TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось начать трансляцию: {ex.Message}";
        }
        finally
        {
            IsShareBusy = false;
        }
    }

    private async Task StopShareAsync()
    {
        var controller = _shareController;
        if (controller == null)
            return;

        _shareController = null;
        if (_dispatcher.CheckAccess())
            NotifyShareChanged();
        else
            _ = _dispatcher.BeginInvoke(NotifyShareChanged);

        try { await controller.DisposeAsync(); }
        catch { /* already gone */ }
    }

    private void NotifyShareChanged()
    {
        OnPropertyChanged(nameof(IsSharing));
        OnPropertyChanged(nameof(IsNotSharing));
        OnPropertyChanged(nameof(ShareButtonText));
    }

    public void WatchStream(ParticipantViewItem participant)
    {
        if (!participant.CanWatch)
            return;

        if (_viewers.TryGetValue(participant.PeerId, out var existing) && existing.IsEnded)
        {
            // The participant restarted the stream: replace the finished window.
            _viewers.Remove(participant.PeerId);
            existing.Close();
        }
        else if (existing != null)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var window = new StreamViewerWindow(_voiceClient, participant.PeerId, participant.Nickname);
        _viewers[participant.PeerId] = window;
        window.Closed += (_, _) =>
        {
            if (_viewers.TryGetValue(participant.PeerId, out var w) && ReferenceEquals(w, window))
                _viewers.Remove(participant.PeerId);
        };
        window.Show();
    }

    private void CloseAllViewers()
    {
        foreach (var window in _viewers.Values.ToList())
            window.Close();
        _viewers.Clear();
    }

    private async Task HandleUnexpectedDisconnectAsync(string reason)
    {
        if (!await TryEnterRoomLockAsync()) return;
        try
        {
            await CleanupRoomAsync();
            StatusMessage = reason;
        }
        finally
        {
            ReleaseRoomLockSafely();
        }
    }

    private async Task CleanupRoomAsync()
    {
        await StopShareAsync();
        if (_dispatcher.CheckAccess())
            CloseAllViewers();
        await _voiceClient.DisconnectAsync();
        if (_roomServer != null)
        {
            await _roomServer.DisposeAsync();
            _roomServer = null;
        }

        IsInRoom = false;
        _connectedTargetDisplay = "";
        CopyAddressText = "";
        RoomBadgeText = "";
        if (_dispatcher.CheckAccess())
            Participants.Clear();
    }

    private void RefreshParticipants()
    {
        var snapshots = _voiceClient.GetParticipants();
        var byId = snapshots.ToDictionary(s => s.PeerId);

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
                existing.IsMuted = snap.IsMuted;
                existing.IsSpeaking = snap.IsSpeaking;
                existing.IsStreaming = snap.IsStreaming;
            }
            else
            {
                Participants.Add(new ParticipantViewItem(
                    snap,
                    snap.PeerId == _voiceClient.LocalPeerId,
                    (id, vol) => _voiceClient.SetPeerVolume(id, vol)));
            }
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
                item.IsStreaming = snap.IsStreaming;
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

    /// <summary>Must be called on the UI thread before disposal (DispatcherTimer is thread-affine).</summary>
    public void StopTimersAndFlushSettings()
    {
        CloseAllViewers();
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
