using System.Collections.ObjectModel;
using System.IO;
using LanVoice.Core.Protocol;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace LanVoice.App.Audio;

public sealed record SoundboardClip(string Name, string FilePath, bool IsBuiltIn)
{
    public bool IsCustom => !IsBuiltIn;
}

/// <summary>
/// Manages built-in + custom user soundboard clips (stored in %APPDATA%\LanVoice\soundboard\)
/// and plays them locally on the chosen WASAPI output device without blocking ThreadPool threads.
/// </summary>
public sealed class SoundboardManager : IDisposable
{
    public const int MaxClipFileBytes = 250_000; // fits cleanly in Base64 inside MaxControlFrameBytes (512 KB)
    private const int MaxConcurrentPlayers = 4;

    private sealed class ActiveClipPlayback : IDisposable
    {
        private readonly IWavePlayer _player;
        private readonly IDisposable _reader;
        private readonly MMDevice? _device;
        private readonly string? _tempPathToDelete;
        private int _disposed;

        public ActiveClipPlayback(IWavePlayer player, IDisposable reader, MMDevice? device, string? tempPathToDelete)
        {
            _player = player;
            _reader = reader;
            _device = device;
            _tempPathToDelete = tempPathToDelete;
        }

        public void StopAndDispose() => Dispose();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try { _player.Stop(); } catch { }
            try { _player.Dispose(); } catch { }
            try { _reader.Dispose(); } catch { }
            try { _device?.Dispose(); } catch { }
            if (!string.IsNullOrEmpty(_tempPathToDelete))
            {
                try { File.Delete(_tempPathToDelete); } catch { }
            }
        }
    }

    private readonly string _folder;
    private readonly List<ActiveClipPlayback> _activePlayers = [];
    private readonly object _playLock = new();
    private bool _disposed;

    public SoundboardManager(string? folder = null)
    {
        _folder = folder ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "LanVoice", "soundboard");
        Directory.CreateDirectory(_folder);
        EnsureBuiltInClips();
        Reload();
    }

    public ObservableCollection<SoundboardClip> Clips { get; } = [];
    public float Volume { get; set; } = 1.0f;
    public bool Muted { get; set; }
    public string? OutputDeviceId { get; set; }

    public void Reload()
    {
        Clips.Clear();
        if (!Directory.Exists(_folder))
            return;

        foreach (string path in Directory.EnumerateFiles(_folder).OrderBy(Path.GetFileName))
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is not (".wav" or ".mp3" or ".ogg" or ".m4a"))
                continue;
            string name = Path.GetFileNameWithoutExtension(path);
            bool builtIn = name.StartsWith("builtin_", StringComparison.OrdinalIgnoreCase);
            string display = builtIn ? name["builtin_".Length..] : name;
            Clips.Add(new SoundboardClip(display, path, builtIn));
        }
    }

    public SoundboardClip AddClip(string sourceFile)
    {
        var fi = new FileInfo(sourceFile);
        if (!fi.Exists)
            throw new FileNotFoundException("Файл не найден.", sourceFile);
        if (fi.Length > MaxClipFileBytes)
            throw new InvalidOperationException($"Звук слишком большой (максимум {MaxClipFileBytes / 1024} КБ, ~3–6 сек).");

        string ext = fi.Extension.ToLowerInvariant();
        if (ext is not (".wav" or ".mp3" or ".ogg" or ".m4a"))
            throw new InvalidOperationException("Поддерживаются .wav, .mp3, .ogg, .m4a.");

        string safeName = string.Concat(Path.GetFileNameWithoutExtension(fi.Name)
            .Where(c => !Path.GetInvalidFileNameChars().Contains(c))).Trim();
        if (string.IsNullOrWhiteSpace(safeName))
            safeName = "clip";
        if (safeName.Length > 32)
            safeName = safeName[..32];

        string dest = Path.Combine(_folder, safeName + ext);
        File.Copy(sourceFile, dest, overwrite: true);
        Reload();
        return Clips.First(c => string.Equals(c.FilePath, dest, StringComparison.OrdinalIgnoreCase));
    }

    public void RemoveClip(SoundboardClip clip)
    {
        if (clip.IsBuiltIn)
            return;
        try { File.Delete(clip.FilePath); } catch { }
        Reload();
    }

    public SoundboardClipPacket EncodeForNetwork(SoundboardClip clip, ushort peerId, string nickname)
    {
        byte[] bytes = File.ReadAllBytes(clip.FilePath);
        if (bytes.Length > MaxClipFileBytes)
            throw new InvalidOperationException("Клип превышает максимальный размер для отправки.");

        string ext = Path.GetExtension(clip.FilePath).TrimStart('.').ToLowerInvariant();
        return new SoundboardClipPacket(clip.Name, nickname, peerId, Convert.ToBase64String(bytes), ext);
    }

    public void PlayLocalFile(string filePath)
    {
        if (_disposed || Muted || Volume <= 0.005f || !File.Exists(filePath))
            return;

        _ = Task.Run(() => StartPlaybackAsync(filePath, deleteAfter: false));
    }

    public void PlayRemotePacket(SoundboardClipPacket packet)
    {
        if (_disposed || Muted || Volume <= 0.005f || string.IsNullOrWhiteSpace(packet.AudioBase64) || packet.AudioBase64.Length > 360_000)
            return;

        _ = Task.Run(() =>
        {
            string ext = packet.Format is "mp3" or "wav" or "ogg" or "m4a" ? "." + packet.Format : ".wav";
            string tempFile = Path.Combine(Path.GetTempPath(), $"lv-sb-{Guid.NewGuid():N}{ext}");
            try
            {
                byte[] bytes = Convert.FromBase64String(packet.AudioBase64);
                if (bytes.Length == 0 || bytes.Length > MaxClipFileBytes + 16_384)
                    return;
                File.WriteAllBytes(tempFile, bytes);
                StartPlaybackAsync(tempFile, deleteAfter: true);
            }
            catch
            {
                try { File.Delete(tempFile); } catch { }
            }
        });
    }

    private void StartPlaybackAsync(string path, bool deleteAfter)
    {
        MediaFoundationReader? reader = null;
        MMDevice? device = null;
        IWavePlayer? output = null;
        try
        {
            lock (_playLock)
            {
                if (_disposed || _activePlayers.Count >= MaxConcurrentPlayers)
                {
                    if (deleteAfter)
                    {
                        try { File.Delete(path); } catch { }
                    }
                    return;
                }
            }

            reader = new MediaFoundationReader(path);
            ISampleProvider provider = new VolumeSampleProvider(reader.ToSampleProvider())
            {
                Volume = Math.Clamp(Volume, 0f, 2f)
            };

            using (var enumerator = new MMDeviceEnumerator())
                device = ResolveDevice(enumerator, OutputDeviceId);

            if (device != null)
            {
                using (var client = device.CreateAudioClient())
                {
                    var mix = client.MixFormat;
                    if (mix.SampleRate != provider.WaveFormat.SampleRate)
                        provider = new WdlResamplingSampleProvider(provider, mix.SampleRate);
                    if (mix.Channels == 1 && provider.WaveFormat.Channels == 2)
                        provider = provider.ToMono();
                    else if (mix.Channels == 2 && provider.WaveFormat.Channels == 1)
                        provider = provider.ToStereo();
                    else if (mix.Channels > 2)
                    {
                        var mux = new MultiplexingSampleProvider([provider], mix.Channels);
                        mux.ConnectInputToOutput(0, 0);
                        mux.ConnectInputToOutput(provider.WaveFormat.Channels > 1 ? 1 : 0, 1);
                        provider = mux;
                    }
                }

                var wasapi = new WasapiPlayerBuilder()
                    .WithDevice(device)
                    .WithSharedMode()
                    .WithLatency(60)
                    .Build();
                wasapi.Init(provider.ToWaveProvider());
                output = wasapi;
            }
            else
            {
                var waveOut = new WaveOut();
                waveOut.Init(provider);
                output = waveOut;
            }

            var active = new ActiveClipPlayback(output, reader, device, deleteAfter ? path : null);
            lock (_playLock)
            {
                if (_disposed)
                {
                    active.Dispose();
                    return;
                }
                _activePlayers.Add(active);
            }

            output.PlaybackStopped += (_, _) =>
            {
                lock (_playLock)
                    _activePlayers.Remove(active);
                active.Dispose();
            };

            output.Play();
            // Enforce maximum 10-second duration asynchronously without tying up a ThreadPool thread.
            _ = Task.Delay(TimeSpan.FromSeconds(10)).ContinueWith(_ =>
            {
                bool removed;
                lock (_playLock)
                    removed = _activePlayers.Remove(active);
                if (removed)
                    active.Dispose();
            }, TaskScheduler.Default);
        }
        catch
        {
            try { output?.Dispose(); } catch { }
            try { reader?.Dispose(); } catch { }
            try { device?.Dispose(); } catch { }
            if (deleteAfter)
            {
                try { File.Delete(path); } catch { }
            }
        }
    }

    private static MMDevice? ResolveDevice(MMDeviceEnumerator enumerator, string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            try
            {
                var d = enumerator.GetDevice(id);
                if (d.State == DeviceState.Active)
                    return d;
                d.Dispose();
            }
            catch { }
        }
        return enumerator.TryGetDefaultAudioEndpoint(DataFlow.Render, Role.Communications, out var comm)
            ? comm
            : enumerator.TryGetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out var dev)
                ? dev
                : null;
    }

    public void Dispose()
    {
        List<ActiveClipPlayback> toStop;
        lock (_playLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            toStop = _activePlayers.ToList();
            _activePlayers.Clear();
        }
        foreach (var p in toStop)
            p.StopAndDispose();
    }

    private void EnsureBuiltInClips()
    {
        WriteSynthIfMissing("builtin_🎺 Фанфары.wav", WriteAirhorn);
        WriteSynthIfMissing("builtin_🥁 Ба-дум-тсс.wav", WriteRimshot);
        WriteSynthIfMissing("builtin_🔔 Дзынь.wav", WriteDing);
        WriteSynthIfMissing("builtin_📉 Фейл.wav", WriteFail);
    }

    private void WriteSynthIfMissing(string fileName, Action<WaveFileWriter> synth)
    {
        string path = Path.Combine(_folder, fileName);
        if (File.Exists(path))
            return;
        try
        {
            using var writer = new WaveFileWriter(path, new WaveFormat(22050, 16, 1));
            synth(writer);
        }
        catch { }
    }

    private static void WriteAirhorn(WaveFileWriter w)
    {
        int sr = 22050;
        double[] freqs = [466.16, 587.33, 698.46, 932.33];
        int total = (int)(sr * 0.75);
        for (int i = 0; i < total; i++)
        {
            double t = (double)i / sr;
            double env = t < 0.02 ? t / 0.02 : (t > 0.60 ? (0.75 - t) / 0.15 : 1.0);
            double s = 0;
            foreach (double f in freqs)
                s += Math.Sin(2 * Math.PI * f * t) + 0.35 * Math.Sin(4 * Math.PI * f * t);
            w.WriteSample((float)Math.Clamp(s * 0.14 * env, -0.95, 0.95));
        }
    }

    private static void WriteRimshot(WaveFileWriter w)
    {
        int sr = 22050;
        var rnd = new Random(42);
        int total = (int)(sr * 0.85);
        for (int i = 0; i < total; i++)
        {
            double t = (double)i / sr;
            double s = 0;
            // Ba (tom 1) at 0.0s, dum (tom 2) at 0.18s, tss (cymbal) at 0.38s
            if (t < 0.14)
                s += Math.Sin(2 * Math.PI * (180 - 300 * t) * t) * Math.Exp(-t * 22) * 0.7;
            if (t >= 0.18 && t < 0.34)
            {
                double dt = t - 0.18;
                s += Math.Sin(2 * Math.PI * (140 - 220 * dt) * dt) * Math.Exp(-dt * 20) * 0.75;
            }
            if (t >= 0.38)
            {
                double dt = t - 0.38;
                s += (rnd.NextDouble() * 2 - 1) * Math.Exp(-dt * 7.5) * 0.45;
            }
            w.WriteSample((float)Math.Clamp(s, -0.95, 0.95));
        }
    }

    private static void WriteDing(WaveFileWriter w)
    {
        int sr = 22050;
        int total = (int)(sr * 0.65);
        for (int i = 0; i < total; i++)
        {
            double t = (double)i / sr;
            double env = Math.Exp(-t * 6.5);
            double s = (Math.Sin(2 * Math.PI * 1046.5 * t) + 0.5 * Math.Sin(2 * Math.PI * 1568 * t)) * 0.35 * env;
            w.WriteSample((float)Math.Clamp(s, -0.95, 0.95));
        }
    }

    private static void WriteFail(WaveFileWriter w)
    {
        int sr = 22050;
        double[] notes = [311.13, 293.66, 277.18, 261.63];
        for (int n = 0; n < notes.Length; n++)
        {
            double dur = n == 3 ? 0.45 : 0.18;
            int samples = (int)(sr * dur);
            for (int i = 0; i < samples; i++)
            {
                double t = (double)i / sr;
                double f = n == 3 ? notes[n] * (1.0 - 0.08 * t) : notes[n];
                double env = t < 0.01 ? t / 0.01 : Math.Exp(-t * (n == 3 ? 2.5 : 4.5));
                double s = (Math.Sin(2 * Math.PI * f * t) + 0.3 * Math.Sin(6 * Math.PI * f * t)) * 0.32 * env;
                w.WriteSample((float)Math.Clamp(s, -0.95, 0.95));
            }
        }
    }
}
