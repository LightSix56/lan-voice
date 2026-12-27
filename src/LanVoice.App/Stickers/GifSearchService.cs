using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows.Threading;

namespace LanVoice.App.Stickers;

public sealed class GifSearchItem : INotifyPropertyChanged
{
    private string? _localPreviewPath;

    public GifSearchItem(string id, string previewUrl, string fullUrl)
    {
        Id = id;
        PreviewUrl = previewUrl;
        FullUrl = fullUrl;
    }

    public string Id { get; }
    public string PreviewUrl { get; }
    public string FullUrl { get; }

    public string? LocalPreviewPath
    {
        get => _localPreviewPath;
        set
        {
            if (_localPreviewPath != value)
            {
                _localPreviewPath = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LocalPreviewPath)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// Searches public Giphy GIFs without requiring an API key, caches animated 200w previews locally,
/// and downloads the full GIF for E2EE chat upload when clicked.
/// </summary>
public sealed partial class GifSearchService : INotifyPropertyChanged, IDisposable
{
    private const long MaxSendGifBytes = 10L * 1024 * 1024;
    private const int MaxCachedPreviewFiles = 120;
    private static readonly TimeSpan MaxCacheAge = TimeSpan.FromDays(2);
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly string CacheDir = Path.Combine(Path.GetTempPath(), "LanVoice", "gifcache");
    private readonly SemaphoreSlim _previewDownloadSlots = new(4, 4);
    private readonly Dispatcher _dispatcher;
    private CancellationTokenSource? _searchCts;
    private string _statusText = "Введите запрос (например: Майнкрафт)";
    private bool _isLoading;
    private int _disposed;

    public GifSearchService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public ObservableCollection<GifSearchItem> Results { get; } = [];

    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (_statusText != value)
            {
                _statusText = value;
                OnPropertyChanged();
            }
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (_isLoading != value)
            {
                _isLoading = value;
                OnPropertyChanged();
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("ru-RU,ru;q=0.9,en-US;q=0.8,en;q=0.7");
        return client;
    }

    [GeneratedRegex(@"https://media(?<srv>[0-9]?)\.giphy\.com/media/(?<path>[^""\\]+)/giphy\.gif", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex GiphyUrlRegex();

    public static List<GifSearchItem> ParseGiphyHtml(string html, int maxResults = 24)
    {
        var list = new List<GifSearchItem>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in GiphyUrlRegex().Matches(html))
        {
            string srv = match.Groups["srv"].Value;
            string path = match.Groups["path"].Value;
            string id = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? path;
            if (string.IsNullOrWhiteSpace(id) || !seenIds.Add(id))
                continue;

            string baseUrl = $"https://media{srv}.giphy.com/media/{path}";
            list.Add(new GifSearchItem(id, $"{baseUrl}/200w.gif", $"{baseUrl}/giphy.gif"));
            if (list.Count >= maxResults)
                break;
        }

        return list;
    }

    public async Task SearchAsync(string? query)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _searchCts, cts);
        if (prev != null)
        {
            try { prev.Cancel(); } catch { }
            try { prev.Dispose(); } catch { }
        }
        var ct = cts.Token;

        string trimmed = (query ?? string.Empty).Trim();
        IsLoading = true;
        StatusText = string.IsNullOrEmpty(trimmed) ? "Загрузка популярных GIF…" : $"Поиск «{trimmed}»…";

        try
        {
            string url = string.IsNullOrEmpty(trimmed)
                ? "https://giphy.com/trending-gifs"
                : $"https://giphy.com/search/{Uri.EscapeDataString(trimmed)}";

            string html = await Http.GetStringAsync(url, ct).ConfigureAwait(false);
            var items = ParseGiphyHtml(html, maxResults: 12);
            if (ct.IsCancellationRequested)
                return;

            await _dispatcher.InvokeAsync(() =>
            {
                Results.Clear();
                foreach (var item in items)
                    Results.Add(item);
                StatusText = items.Count == 0
                    ? $"По запросу «{trimmed}» ничего не найдено"
                    : string.IsNullOrEmpty(trimmed)
                        ? "Популярные GIF (Giphy)"
                        : $"Найдено GIF: {items.Count} (Giphy)";
                IsLoading = false;
            });

            // Download animated 200w previews in parallel with bounded concurrency.
            Directory.CreateDirectory(CacheDir);
            _ = Task.Run(CleanupOldCacheFiles);
            foreach (var item in items)
            {
                if (ct.IsCancellationRequested)
                    break;
                _ = LoadPreviewAsync(item, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    StatusText = $"Не удалось загрузить GIF: {ex.Message}";
                    IsLoading = false;
                });
            }
        }
    }

    private async Task LoadPreviewAsync(GifSearchItem item, CancellationToken ct)
    {
        string safeId = new string(item.Id.Where(char.IsLetterOrDigit).ToArray());
        if (safeId.Length == 0) safeId = Guid.NewGuid().ToString("N");
        string localPath = Path.Combine(CacheDir, $"{safeId}_200w.gif");

        if (File.Exists(localPath) && new FileInfo(localPath).Length > 0)
        {
            await _dispatcher.InvokeAsync(() => item.LocalPreviewPath = localPath);
            return;
        }

        try
        {
            await _previewDownloadSlots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (ct.IsCancellationRequested)
                    return;
                byte[] bytes = await Http.GetByteArrayAsync(item.PreviewUrl, ct).ConfigureAwait(false);
                if (bytes.Length == 0 || ct.IsCancellationRequested)
                    return;
                string tmp = localPath + ".part";
                await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
                File.Move(tmp, localPath, overwrite: true);
            }
            finally
            {
                _previewDownloadSlots.Release();
            }

            if (!ct.IsCancellationRequested)
                await _dispatcher.InvokeAsync(() => item.LocalPreviewPath = localPath);
        }
        catch
        {
            // Skip broken preview silently.
        }
    }

    /// <summary>Downloads the selected GIF to a temp file ready for chat upload.</summary>
    public async Task<string> DownloadForSendAsync(GifSearchItem item, CancellationToken ct = default)
    {
        Directory.CreateDirectory(CacheDir);
        string safeId = new string(item.Id.Where(char.IsLetterOrDigit).ToArray());
        if (safeId.Length == 0) safeId = Guid.NewGuid().ToString("N");
        string outPath = Path.Combine(CacheDir, $"gif_{safeId}_{Guid.NewGuid().ToString("N")[..6]}.gif");

        try
        {
            using var resp = await Http.GetAsync(item.FullUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            long? len = resp.Content.Headers.ContentLength;
            if (len is null || len <= MaxSendGifBytes)
            {
                string partPath = outPath + ".part";
                bool exceeded = false;
                long totalRead = 0;
                try
                {
                    await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using (var dst = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    {
                        byte[] buf = new byte[81920];
                        while (true)
                        {
                            int n = await src.ReadAsync(buf, ct).ConfigureAwait(false);
                            if (n == 0)
                                break;
                            totalRead += n;
                            if (totalRead > MaxSendGifBytes)
                            {
                                exceeded = true;
                                break;
                            }
                            await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                        }
                    }

                    if (!exceeded && totalRead > 0)
                    {
                        File.Move(partPath, outPath, overwrite: true);
                        return outPath;
                    }
                    try { File.Delete(partPath); } catch { }
                }
                catch
                {
                    try { File.Delete(partPath); } catch { }
                    throw;
                }
            }
        }
        catch
        {
            // Fall back to 200w preview below.
        }

        if (!string.IsNullOrEmpty(item.LocalPreviewPath) && File.Exists(item.LocalPreviewPath))
        {
            File.Copy(item.LocalPreviewPath, outPath, overwrite: true);
            return outPath;
        }

        byte[] fallbackBytes = await Http.GetByteArrayAsync(item.PreviewUrl, ct).ConfigureAwait(false);
        await File.WriteAllBytesAsync(outPath, fallbackBytes, ct).ConfigureAwait(false);
        return outPath;
    }

    private static void CleanupOldCacheFiles()
    {
        try
        {
            if (!Directory.Exists(CacheDir))
                return;
            var cutoff = DateTime.UtcNow - MaxCacheAge;
            var files = new DirectoryInfo(CacheDir)
                .EnumerateFiles()
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();

            for (int i = 0; i < files.Count; i++)
            {
                if (i >= MaxCachedPreviewFiles || files[i].LastWriteTimeUtc < cutoff)
                {
                    try { files[i].Delete(); } catch { }
                }
            }
        }
        catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        var cts = Interlocked.Exchange(ref _searchCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
        _previewDownloadSlots.Dispose();
        CleanupOldCacheFiles();
    }
}
