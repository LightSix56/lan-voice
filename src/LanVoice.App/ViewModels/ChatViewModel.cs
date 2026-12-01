using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LanVoice.App.Sharing;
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

public sealed class ChatMessageItem : ObservableObject
{
    private static readonly Brush[] NickBrushes =
    [
        Freeze(new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA))),
        Freeze(new SolidColorBrush(Color.FromRgb(0xF4, 0x72, 0xB6))),
        Freeze(new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99))),
        Freeze(new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24))),
        Freeze(new SolidColorBrush(Color.FromRgb(0xA7, 0x8B, 0xFA))),
        Freeze(new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71))),
        Freeze(new SolidColorBrush(Color.FromRgb(0x2D, 0xD4, 0xBF))),
        Freeze(new SolidColorBrush(Color.FromRgb(0xFD, 0xBA, 0x74)))
    ];

    private BitmapSource? _imagePreview;
    private string? _localPath;
    private bool _isTransferring;
    private double _progress;
    private string _transferText = "";

    public ChatMessageItem(ChatMessageInfo info, bool isOwn, bool showHeader)
    {
        Info = info;
        IsOwn = isOwn;
        ShowHeader = showHeader;
        TimeText = DateTimeOffset.FromUnixTimeMilliseconds(info.TimestampUnixMs).ToLocalTime().ToString("HH:mm");
        NickBrush = NickBrushes[info.FromPeerId % NickBrushes.Length];
    }

    private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    public ChatMessageInfo Info { get; }
    public bool IsOwn { get; }
    public bool ShowHeader { get; }
    public string Nickname => Info.Nickname;
    public string Text => Info.Text;
    public bool HasText => !string.IsNullOrEmpty(Info.Text);
    public string TimeText { get; }
    public Brush NickBrush { get; }

    public ChatAttachment? Attachment => Info.Attachment;
    public bool HasAttachment => Info.Attachment != null;
    public string FileName => Info.Attachment?.FileName ?? "";
    public string SizeText => Info.Attachment == null ? "" : FormatSize(Info.Attachment.FileSize);

    public BitmapSource? ImagePreview
    {
        get => _imagePreview;
        set
        {
            if (Set(ref _imagePreview, value))
            {
                OnPropertyChanged(nameof(HasImagePreview));
                OnPropertyChanged(nameof(ShowFileCard));
            }
        }
    }

    public bool HasImagePreview => _imagePreview != null;
    public bool ShowFileCard => HasAttachment && !HasImagePreview;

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

    public string? CachePath { get; set; }

    public bool IsDownloaded => _localPath != null;
    public bool CanDownload => !IsDownloaded && !_isTransferring;

    public bool IsTransferring
    {
        get => _isTransferring;
        set
        {
            if (Set(ref _isTransferring, value))
                OnPropertyChanged(nameof(CanDownload));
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

public sealed class ChatViewModel : ObservableObject
{
    public const long AutoDownloadImageLimit = 25L * 1024 * 1024;
    private static readonly Guid DownloadsFolderId = new("374DE290-123F-4565-9164-39C4925E467B");

    private readonly VoiceClient _client;
    private readonly Dispatcher _dispatcher;
    private readonly Action<string> _setStatus;
    private readonly SemaphoreSlim _uploadSlots = new(2, 2);
    private readonly string _cacheDir = Path.Combine(Path.GetTempPath(), "LanVoice", "cache");
    private readonly string _outgoingDir = Path.Combine(Path.GetTempPath(), "LanVoice", "outgoing");
    private CancellationTokenSource _roomCts = new();
    private string _draftText = "";
    private bool _canChat;

    public ChatViewModel(VoiceClient client, Dispatcher dispatcher, Action<string> setStatus)
    {
        _client = client;
        _dispatcher = dispatcher;
        _setStatus = setStatus;

        DownloadCommand = new RelayCommand(p => { if (p is ChatMessageItem m) _ = DownloadAsync(m); });
        OpenCommand = new RelayCommand(p => { if (p is ChatMessageItem m) Open(m); });
        ShowInFolderCommand = new RelayCommand(p => { if (p is ChatMessageItem m) ShowInFolder(m); });
        SaveImageCommand = new RelayCommand(p => { if (p is ChatMessageItem m) _ = SaveImageCopyAsync(m); });
    }

    public ObservableCollection<ChatMessageItem> Messages { get; } = [];
    public ObservableCollection<UploadItem> Uploads { get; } = [];

    public ICommand DownloadCommand { get; }
    public ICommand OpenCommand { get; }
    public ICommand ShowInFolderCommand { get; }
    public ICommand SaveImageCommand { get; }

    /// <summary>Raised on the UI thread after a message is appended (bool = message is from someone else).</summary>
    public event Action<bool>? MessageAdded;

    public string DraftText
    {
        get => _draftText;
        set => Set(ref _draftText, value);
    }

    public bool CanChat
    {
        get => _canChat;
        set
        {
            if (Set(ref _canChat, value))
                OnPropertyChanged(nameof(ChatPlaceholder));
        }
    }

    public string ChatPlaceholder => _canChat
        ? "Сообщение… (Enter — отправить, Shift+Enter — новая строка, Ctrl+V — вставить картинку)"
        : "Чат доступен после входа в комнату";

    /// <summary>Must be called on the UI thread.</summary>
    public void OnMessage(ChatMessageInfo info)
    {
        var prev = Messages.Count > 0 ? Messages[^1].Info : null;
        bool showHeader = prev == null ||
                          prev.FromPeerId != info.FromPeerId ||
                          info.TimestampUnixMs - prev.TimestampUnixMs > 5 * 60 * 1000 ||
                          prev.Attachment != null;
        bool isOwn = info.FromPeerId == _client.LocalPeerId;
        var item = new ChatMessageItem(info, isOwn, showHeader);
        Messages.Add(item);

        if (info.Attachment is { IsImage: true } att && att.FileSize <= AutoDownloadImageLimit)
            _ = LoadImagePreviewAsync(item, att, _roomCts.Token);

        MessageAdded?.Invoke(!isOwn);
    }

    public void ResetForNewRoom()
    {
        _roomCts.Cancel();
        _roomCts.Dispose();
        _roomCts = new CancellationTokenSource();
        Messages.Clear();
        Uploads.Clear();
    }

    public async Task SendDraftAsync()
    {
        string text = DraftText.Trim();
        if (text.Length == 0 || !CanChat)
            return;

        if (text.Length > RoomServer.MaxChatTextLength)
        {
            _setStatus($"Сообщение слишком длинное (максимум {RoomServer.MaxChatTextLength} символов).");
            return;
        }

        DraftText = "";
        try
        {
            await _client.SendChatAsync(text);
        }
        catch (Exception ex)
        {
            DraftText = text;
            _setStatus($"Сообщение не отправлено: {ex.Message}");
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
        string? caption = string.IsNullOrWhiteSpace(DraftText) ? null : DraftText.Trim();
        if (caption != null)
            DraftText = "";

        var token = _roomCts.Token;
        var tasks = files.Select((path, i) => UploadOneAsync(path, i == 0 ? caption : null, deleteAfterUpload, token));
        await Task.WhenAll(tasks);
    }

    public async Task SendImageAsync(BitmapSource image)
    {
        Directory.CreateDirectory(_outgoingDir);
        string path = Path.Combine(_outgoingDir, $"Изображение_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.png");
        await Task.Run(() =>
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var fs = File.Create(path);
            encoder.Save(fs);
        });
        await SendFilesAsync([path], deleteAfterUpload: true);
    }

    private async Task UploadOneAsync(string path, string? caption, bool deleteAfterUpload, CancellationToken ct)
    {
        var info = new FileInfo(path);
        var item = new UploadItem(info.Name, info.Length);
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
                await _client.UploadFileAsync(path, caption, progress, ct);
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

            var bitmap = await Task.Run(() => DecodePreview(path), ct);
            item.CachePath = path; // preview copy in %TEMP%; "Сохранить" copies it to Downloads
            item.ImagePreview = bitmap;
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Not decodable (e.g. no WebP codec) or download failed: the file card stays as fallback.
        }
        finally
        {
            item.IsTransferring = false;
            item.TransferText = "";
        }
    }

    private static BitmapSource? DecodePreview(string path)
    {
        using var fs = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        int width = decoder.Frames[0].PixelWidth;

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bmp.UriSource = new Uri(path);
        if (width > 900)
            bmp.DecodePixelWidth = 900;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private async Task DownloadAsync(ChatMessageItem item)
    {
        if (item.Attachment is not { } att || item.IsTransferring)
            return;

        string target = UniquePath(GetDownloadsFolder(), RoomServer.SanitizeFileName(att.FileName));
        item.IsTransferring = true;
        item.Progress = 0;
        item.TransferText = "Скачивание…";
        try
        {
            if (item.CachePath != null && File.Exists(item.CachePath))
            {
                await Task.Run(() => File.Copy(item.CachePath, target));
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

    private async Task SaveImageCopyAsync(ChatMessageItem item)
    {
        if (item.LocalPath != null)
        {
            ShowInFolder(item);
            return;
        }
        await DownloadAsync(item);
    }

    private void Open(ChatMessageItem item)
    {
        string? path = item.LocalPath ?? item.CachePath;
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

    private void ShowInFolder(ChatMessageItem item)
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
