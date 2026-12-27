using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using LanVoice.Core.Updates;

namespace LanVoice.App.Updates;

public enum UpdateSource
{
    HostPc,
    GitHub
}

public sealed record UpdateInfo(
    string Version,
    UpdateSource Source,
    string? DownloadUrl,
    long? FileSize,
    string? ReleaseNotesUrl,
    string? Sha256 = null)
{
    public string SourceLabel => Source == UpdateSource.HostPc ? "ПК хоста" : "GitHub";
}

/// <summary>
/// Checks for updates from the connected host PC (local dist/releases folder) and GitHub Releases,
/// downloads LanVoice.exe with progress, verifies the PE header, and applies an in-place self-update.
/// </summary>
public static class AppUpdater
{
    public const string GitHubRepo = "LightSix56/lan-voice";
    public const string GitHubLatestReleaseApi = $"https://api.github.com/repos/{GitHubRepo}/releases/latest";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LanVoice", CurrentVersion));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static string CurrentVersion
    {
        get
        {
            var asm = Assembly.GetExecutingAssembly();
            string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (ReleaseScanner.TryParseVersion(info, out var v))
                return ReleaseScanner.FormatVersion(v);
            var asmVer = asm.GetName().Version;
            return asmVer != null ? ReleaseScanner.FormatVersion(asmVer) : "4.5.0";
        }
    }

    public static UpdateInfo? CheckHostOffer(
        string? hostVersion,
        long? hostFileSize,
        string? currentVersion = null,
        string? hostSha256 = null)
    {
        string current = currentVersion ?? CurrentVersion;
        if (!ReleaseScanner.IsNewer(hostVersion, current))
            return null;

        ReleaseScanner.TryParseVersion(hostVersion, out var parsed);
        return new UpdateInfo(
            Version: ReleaseScanner.FormatVersion(parsed),
            Source: UpdateSource.HostPc,
            DownloadUrl: null,
            FileSize: hostFileSize,
            ReleaseNotesUrl: null,
            Sha256: NormalizeSha256(hostSha256));
    }

    public static async Task<UpdateInfo?> CheckGitHubAsync(CancellationToken ct = default, string? currentVersion = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, GitHubLatestReleaseApi);
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return null;

        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseGitHubReleaseJson(json, currentVersion ?? CurrentVersion);
    }

    internal static UpdateInfo? ParseGitHubReleaseJson(string json, string currentVersion)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string? tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() : null;
        if (!ReleaseScanner.TryParseVersion(tag, out var parsed, out string? prerelease))
            return null;

        string formatted = ReleaseScanner.FormatVersion(parsed, prerelease);
        if (!ReleaseScanner.IsNewer(formatted, currentVersion))
            return null;

        string? htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() : null;
        string? downloadUrl = null;
        long? fileSize = null;
        string? sha256 = null;

        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            JsonElement? preferred = null;
            JsonElement? anyExe = null;
            foreach (var asset in assetsEl.EnumerateArray())
            {
                string? name = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                if (string.Equals(name, "LanVoice.exe", StringComparison.OrdinalIgnoreCase))
                {
                    preferred = asset;
                    break;
                }
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && anyExe == null)
                    anyExe = asset;
            }

            var chosen = preferred ?? anyExe;
            if (chosen is { } el)
            {
                downloadUrl = el.TryGetProperty("browser_download_url", out var dEl) ? dEl.GetString() : null;
                if (el.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out long sz))
                    fileSize = sz;
                if (el.TryGetProperty("digest", out var digEl) && digEl.ValueKind == JsonValueKind.String)
                    sha256 = NormalizeSha256(digEl.GetString());
            }
        }

        if (string.IsNullOrWhiteSpace(downloadUrl))
            return null;

        return new UpdateInfo(formatted, UpdateSource.GitHub, downloadUrl, fileSize, htmlUrl, sha256);
    }

    public static UpdateInfo? PickBestUpdate(UpdateInfo? hostUpdate, UpdateInfo? githubUpdate)
    {
        if (hostUpdate == null) return githubUpdate;
        if (githubUpdate == null) return hostUpdate;
        if (ReleaseScanner.IsNewer(githubUpdate.Version, hostUpdate.Version))
            return githubUpdate;
        if (ReleaseScanner.IsNewer(hostUpdate.Version, githubUpdate.Version))
            return hostUpdate;

        // On equal versions, only prefer Host PC (fast LAN/Radmin transfer) when its SHA-256
        // matches GitHub's published digest; otherwise prefer GitHub as the authoritative source.
        if (!string.IsNullOrWhiteSpace(hostUpdate.Sha256) &&
            !string.IsNullOrWhiteSpace(githubUpdate.Sha256) &&
            string.Equals(hostUpdate.Sha256, githubUpdate.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return hostUpdate;
        }

        return githubUpdate;
    }

    internal static string? NormalizeSha256(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        string s = raw.Trim();
        if (s.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            s = s["sha256:".Length..].Trim();
        if (s.Length != 64)
            return null;
        foreach (char c in s)
        {
            if (!Uri.IsHexDigit(c))
                return null;
        }
        return s.ToLowerInvariant();
    }

    public static bool VerifyFileSha256(string filePath, string? expectedSha256)
    {
        string? normalized = NormalizeSha256(expectedSha256);
        if (normalized == null)
            return false;
        string? actual = ReleaseScanner.ComputeFileSha256Hex(filePath);
        return actual != null && string.Equals(actual, normalized, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly Guid WinTrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, [In] ref Guid pgActionID, [In] ref WinTrustData pWVTData);

    /// <summary>
    /// Verifies the PE Authenticode digest, embedded signature, and certificate trust chain via Windows WinVerifyTrust.
    /// </summary>
    public static bool HasValidAuthenticodeSignature(string filePath)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return false;

        const uint WtdUiNone = 2;
        const uint WtdRevokeWholeChain = 1;
        const uint WtdChoiceFile = 1;
        const uint WtdStateActionVerify = 1;
        const uint WtdStateActionClose = 2;

        IntPtr filePathPtr = IntPtr.Zero;
        IntPtr fileInfoPtr = IntPtr.Zero;
        Guid action = WinTrustActionGenericVerifyV2;
        var trustData = new WinTrustData
        {
            cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
            dwUIChoice = WtdUiNone,
            fdwRevocationChecks = WtdRevokeWholeChain,
            dwUnionChoice = WtdChoiceFile,
            dwStateAction = WtdStateActionVerify
        };

        try
        {
            filePathPtr = Marshal.StringToCoTaskMemUni(Path.GetFullPath(filePath));
            var fileInfo = new WinTrustFileInfo
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
                pcwszFilePath = filePathPtr
            };
            fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WinTrustFileInfo>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, fDeleteOld: false);
            trustData.pFile = fileInfoPtr;

            int status = WinVerifyTrust(IntPtr.Zero, ref action, ref trustData);
            return status == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (fileInfoPtr != IntPtr.Zero)
            {
                trustData.dwStateAction = WtdStateActionClose;
                try { WinVerifyTrust(IntPtr.Zero, ref action, ref trustData); } catch { }
                Marshal.FreeCoTaskMem(fileInfoPtr);
            }
            if (filePathPtr != IntPtr.Zero)
                Marshal.FreeCoTaskMem(filePathPtr);
        }
    }

    public static async Task DownloadFromGitHubAsync(
        UpdateInfo update,
        string destinationPath,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(update.DownloadUrl))
            throw new InvalidOperationException("В релизе GitHub не найден файл LanVoice.exe.");

        string? dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string partPath = destinationPath + ".part";
        try
        {
            using var downloadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            downloadClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LanVoice", CurrentVersion));

            using var resp = await downloadClient.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            long total = resp.Content.Headers.ContentLength ?? update.FileSize ?? -1;
            await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (var dst = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                long readTotal = 0;
                while (true)
                {
                    int n = await src.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (n == 0)
                        break;
                    await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    readTotal += n;
                    if (total > 0)
                        progress?.Report(Math.Clamp((double)readTotal / total, 0, 1));
                }
            }

            File.Move(partPath, destinationPath, overwrite: true);
            progress?.Report(1);
        }
        catch
        {
            try { File.Delete(partPath); } catch { }
            throw;
        }
    }

    public static bool VerifyPeExecutable(string filePath, long minBytes = 65536)
    {
        try
        {
            var fi = new FileInfo(filePath);
            if (!fi.Exists || fi.Length < minBytes)
                return false;

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            int b0 = fs.ReadByte();
            int b1 = fs.ReadByte();
            return b0 == 'M' && b1 == 'Z';
        }
        catch
        {
            return false;
        }
    }

    public static string GetStagingExePath(string version)
    {
        string safe = string.Concat(version.Where(c => char.IsLetterOrDigit(c) || c == '.' || c == '-'));
        string dir = Path.Combine(Path.GetTempPath(), "LanVoice", "update");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"LanVoice-{safe}.exe");
    }

    /// <summary>
    /// Schedules a self-replacing script that waits for this process to exit, overwrites LanVoice.exe,
    /// and launches the updated executable. Returns false when not running from a standalone LanVoice.exe.
    /// </summary>
    public static bool ApplyUpdateAndRestart(string downloadedExePath, string? targetExePath = null)
    {
        string? target = targetExePath ?? Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(target) ||
            !string.Equals(Path.GetFileName(target), "LanVoice.exe", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(target))
        {
            return false;
        }

        string scriptDir = Path.Combine(Path.GetTempPath(), "LanVoice", "update");
        Directory.CreateDirectory(scriptDir);
        string scriptPath = Path.Combine(scriptDir, "apply-update.cmd");
        int pid = Environment.ProcessId;

        string script = BuildUpdaterBatchScript();
        File.WriteAllText(scriptPath, script, Encoding.UTF8);

        var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{scriptPath}\"\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        psi.Environment["LV_UPD_PID"] = pid.ToString(CultureInfo.InvariantCulture);
        psi.Environment["LV_UPD_SRC"] = downloadedExePath;
        psi.Environment["LV_UPD_DST"] = target;
        Process.Start(psi);

        Application.Current?.Dispatcher.BeginInvoke(() => Application.Current.Shutdown());
        return true;
    }

    internal static string BuildUpdaterBatchScript()
    {
        return """
            @echo off
            chcp 65001 >nul
            setlocal
            set /a TRIES=0
            :wait_exit
            tasklist /FI "PID eq %LV_UPD_PID%" 2>nul | find "%LV_UPD_PID%" >nul
            if %errorlevel%==0 (
                set /a TRIES+=1
                if %TRIES% GEQ 60 goto copy_try
                timeout /t 1 /nobreak >nul
                goto wait_exit
            )
            :copy_try
            set /a MOVES=0
            :move_loop
            move /Y "%LV_UPD_SRC%" "%LV_UPD_DST%" >nul 2>&1
            if %errorlevel%==0 goto launch
            copy /Y "%LV_UPD_SRC%" "%LV_UPD_DST%" >nul 2>&1
            if %errorlevel%==0 (
                del /F /Q "%LV_UPD_SRC%" >nul 2>&1
                goto launch
            )
            set /a MOVES+=1
            if %MOVES% GEQ 20 goto done
            timeout /t 1 /nobreak >nul
            goto move_loop
            :launch
            start "" "%LV_UPD_DST%"
            :done
            del /F /Q "%~f0" >nul 2>&1
            """;
    }
}
