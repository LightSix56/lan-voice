using System.Text.Json;
using LanVoice.Core.Audio;

namespace LanVoice.Core.Storage;

public sealed class AppSettings
{
    public string Nickname { get; set; } = Environment.UserName;
    public string LastHostAddress { get; set; } = "";
    public int Port { get; set; } = AudioConstants.DefaultPort;
    public string RoomPassword { get; set; } = "";
    public string JoinPassword { get; set; } = "";
    public string? InputDeviceId { get; set; }
    public string? OutputDeviceId { get; set; }
    public int VadThresholdPercent { get; set; } = 15;
    public int SharePresetIndex { get; set; }
    public bool ShareAudio { get; set; } = true;
    public double StreamVolumePercent { get; set; } = 100;
    public bool NoiseSuppression { get; set; } = true;
    public bool AutoGainEnabled { get; set; } = true;
    public int AutoGainTargetPercent { get; set; } = 100;
    public bool SoundsEnabled { get; set; } = true;
    public bool PushToTalk { get; set; }
    public int PushToTalkKey { get; set; } = 0x56; // V
    /// <summary>Per-participant volume in percent, keyed by lower-case nickname (like Discord's per-user volume).</summary>
    public Dictionary<string, double> PeerVolumes { get; set; } = new();
    /// <summary>User's custom avatar encoded as compact 128x128 JPEG Base64.</summary>
    public string? AvatarBase64 { get; set; }
}

public static class AppSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        // Keep Cyrillic nicknames readable in settings.json instead of escape sequences.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>%APPDATA%\LanVoice\settings.json, or the LANVOICE_SETTINGS_PATH override (tests, portable setups).</summary>
    public static string DefaultPath =>
        Environment.GetEnvironmentVariable("LANVOICE_SETTINGS_PATH") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LanVoice", "settings.json");

    public static AppSettings Load(string? path = null)
    {
        string target = path ?? DefaultPath;
        try
        {
            if (!File.Exists(target))
                return new AppSettings();

            string json = File.ReadAllText(target);
            return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings, string? path = null)
    {
        string target = path ?? DefaultPath;
        try
        {
            string? dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(target, JsonSerializer.Serialize(settings, JsonOptions));
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
