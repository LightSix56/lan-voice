using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace LanVoice.Core.Updates;

public sealed record LocalReleaseInfo(string Version, string FilePath, long FileSize, string? Sha256 = null);

/// <summary>
/// Parses semantic versions from folder names / GitHub tags (e.g. "LanVoice-v4.4.1", "v4.5", "4.5.0")
/// and locates the latest LanVoice.exe release on the host PC.
/// </summary>
public static partial class ReleaseScanner
{
    // Match either an explicit 'v'-prefixed version (e.g. "v4", "LanVoice-v5.2.0-beta.1")
    // or a dotted major.minor[.patch] version (e.g. "4.5.0"), so tokens like "x64" or "win10" never match as v64.0.0 / v10.0.0.
    [GeneratedRegex(@"(?:(?:^|[^a-zA-Z0-9])v(?<vmaj>\d+)(?:\.(?<vmin>\d+))?(?:\.(?<vpat>\d+))?(?:-(?<vpre>[0-9A-Za-z.-]+))?)|(?:(?:^|[^0-9.])(?<dmaj>\d+)\.(?<dmin>\d+)(?:\.(?<dpat>\d+))?(?:-(?<dpre>[0-9A-Za-z.-]+))?)", RegexOptions.IgnoreCase)]
    private static partial Regex VersionRegex();

    public static bool TryParseVersion(string? raw, out Version version) =>
        TryParseVersionCore(raw, out version, out _);

    public static bool TryParseVersion(string? raw, out Version version, out string? prerelease) =>
        TryParseVersionCore(raw, out version, out prerelease);

    internal static bool TryParseVersionCore(string? raw, out Version version, out string? prerelease)
    {
        version = new Version(0, 0, 0);
        prerelease = null;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string trimmed = raw.Trim();
        int plus = trimmed.IndexOf('+');
        if (plus >= 0)
            trimmed = trimmed[..plus];

        var match = VersionRegex().Match(trimmed);
        if (!match.Success)
            return false;

        bool isV = match.Groups["vmaj"].Success;
        string majStr = isV ? match.Groups["vmaj"].Value : match.Groups["dmaj"].Value;
        var minGrp = isV ? match.Groups["vmin"] : match.Groups["dmin"];
        var patGrp = isV ? match.Groups["vpat"] : match.Groups["dpat"];
        var preGrp = isV ? match.Groups["vpre"] : match.Groups["dpre"];

        if (!int.TryParse(majStr, out int major) || major < 0)
            return false;

        int minor = 0;
        if (minGrp.Success && (!int.TryParse(minGrp.Value, out minor) || minor < 0))
            return false;

        int patch = 0;
        if (patGrp.Success && (!int.TryParse(patGrp.Value, out patch) || patch < 0))
            return false;

        if (preGrp.Success && !string.IsNullOrWhiteSpace(preGrp.Value))
            prerelease = preGrp.Value;

        version = new Version(major, minor, patch);
        return true;
    }

    public static string FormatVersion(Version version, string? prerelease = null) =>
        string.IsNullOrWhiteSpace(prerelease)
            ? $"{version.Major}.{Math.Max(0, version.Minor)}.{Math.Max(0, version.Build)}"
            : $"{version.Major}.{Math.Max(0, version.Minor)}.{Math.Max(0, version.Build)}-{prerelease}";

    public static bool IsNewer(string? candidateRaw, string? currentRaw) =>
        CompareVersions(candidateRaw, currentRaw) > 0;

    internal static int CompareVersions(string? leftRaw, string? rightRaw)
    {
        if (!TryParseVersionCore(leftRaw, out var left, out string? leftPre))
            return -1;
        if (!TryParseVersionCore(rightRaw, out var right, out string? rightPre))
            return 1;

        int cmp = left.CompareTo(right);
        if (cmp != 0)
            return cmp;

        // Per SemVer 2.0: stable release (null prerelease) > prerelease (e.g. 5.2.0 > 5.2.0-beta.1).
        if (leftPre == null && rightPre == null) return 0;
        if (leftPre == null) return 1;
        if (rightPre == null) return -1;
        return string.Compare(leftPre, rightPre, StringComparison.OrdinalIgnoreCase);
    }

    public static string? ComputeFileSha256Hex(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920);
            byte[] hash = SHA256.HashData(fs);
            return Convert.ToHexStringLower(hash);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Scans a releases root folder for versioned subdirectories (e.g. "LanVoice-v4.5.0", "v4.5")
    /// containing LanVoice.exe and returns the highest-version release.
    /// </summary>
    public static LocalReleaseInfo? FindLatestInFolder(string? releasesRoot, string exeFileName = "LanVoice.exe")
    {
        if (string.IsNullOrWhiteSpace(releasesRoot) || !Directory.Exists(releasesRoot))
            return null;

        LocalReleaseInfo? best = null;
        string? bestRawTag = null;

        try
        {
            foreach (string dir in Directory.EnumerateDirectories(releasesRoot))
            {
                string folderName = Path.GetFileName(dir);
                if (!TryParseVersionCore(folderName, out var parsed, out string? pre))
                    continue;

                string exePath = Path.Combine(dir, exeFileName);
                if (!File.Exists(exePath))
                    continue;

                var fi = new FileInfo(exePath);
                if (fi.Length <= 0)
                    continue;

                string formatted = pre == null ? FormatVersion(parsed) : $"{FormatVersion(parsed)}-{pre}";
                if (bestRawTag == null || CompareVersions(formatted, bestRawTag) > 0)
                {
                    bestRawTag = formatted;
                    best = new LocalReleaseInfo(formatted, exePath, fi.Length, ComputeFileSha256Hex(exePath));
                }
            }
        }
        catch
        {
            // Ignore unreadable directories.
        }

        return best;
    }

    /// <summary>
    /// Auto-detects a local releases folder (e.g. a sibling "dist" directory or parent of "LanVoice-v*"),
    /// preferring <paramref name="configuredFolder"/> when specified.
    /// </summary>
    public static string? DetectReleasesFolder(string? configuredFolder, string? baseExeOrDir)
    {
        if (!string.IsNullOrWhiteSpace(configuredFolder) && Directory.Exists(configuredFolder))
            return configuredFolder;

        string? startDir = null;
        if (!string.IsNullOrWhiteSpace(baseExeOrDir))
        {
            startDir = Directory.Exists(baseExeOrDir)
                ? baseExeOrDir
                : Path.GetDirectoryName(baseExeOrDir);
        }

        if (string.IsNullOrWhiteSpace(startDir) || !Directory.Exists(startDir))
            return null;

        var current = new DirectoryInfo(startDir);
        for (int depth = 0; depth < 6 && current != null; depth++)
        {
            // Case 1: current folder itself is a releases root (e.g. running from dist\LanVoice-v4.4.1 -> parent is dist\)
            if (FindLatestInFolder(current.FullName) != null)
                return current.FullName;

            // Case 2: a "dist" subfolder exists here (e.g. repo root D:\prog\lan\lan-voice\dist)
            string distCandidate = Path.Combine(current.FullName, "dist");
            if (Directory.Exists(distCandidate) && FindLatestInFolder(distCandidate) != null)
                return distCandidate;

            current = current.Parent;
        }

        return null;
    }

    /// <summary>
    /// Resolves the latest release this host PC can serve to peers:
    /// 1) Highest versioned subfolder in the configured or auto-detected releases folder.
    /// 2) Falls back to (or upgrades to) the currently running LanVoice.exe if it is newer or no folder exists.
    /// </summary>
    public static LocalReleaseInfo? FindLatestLocalRelease(
        string? configuredFolder,
        string? currentExePath,
        string currentAppVersion)
    {
        string? detectedRoot = DetectReleasesFolder(configuredFolder, currentExePath ?? AppContext.BaseDirectory);
        LocalReleaseInfo? fromFolder = FindLatestInFolder(detectedRoot);

        LocalReleaseInfo? fromSelf = null;
        if (!string.IsNullOrWhiteSpace(currentExePath) &&
            string.Equals(Path.GetFileName(currentExePath), "LanVoice.exe", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(currentExePath) &&
            TryParseVersion(currentAppVersion, out var selfVer))
        {
            try
            {
                var fi = new FileInfo(currentExePath);
                if (fi.Length > 0)
                    fromSelf = new LocalReleaseInfo(FormatVersion(selfVer), currentExePath, fi.Length, ComputeFileSha256Hex(currentExePath));
            }
            catch { }
        }

        if (fromFolder == null)
            return fromSelf;
        if (fromSelf == null)
            return fromFolder;

        return IsNewer(fromSelf.Version, fromFolder.Version) ? fromSelf : fromFolder;
    }
}
