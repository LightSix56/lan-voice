using System.Runtime.InteropServices;
using LanVoice.Core.Audio;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace LanVoice.App.Audio;

/// <summary>
/// Captures everything the PC plays EXCEPT LanVoice itself (WASAPI process loopback, exclude mode),
/// so viewers hear the game/video but not an echo of the call. Requires Windows 10 2004+.
/// Emits Opus packets (48 kHz stereo, 20 ms); silent frames are skipped.
/// </summary>
public sealed class StreamAudioCapture : IAsyncDisposable
{
    internal const int SilenceHangoverFrames = 15; // 15 * 20 ms = 300 ms

    private readonly WasapiRecorder _recorder;
    private readonly StreamAudioEncoder _encoder = new();
    private readonly Action<byte[]> _onPacket;
    private readonly float[] _frame = new float[StreamAudioEncoder.FrameFloats];
    private readonly object _sync = new();
    private int _framePos;
    private int _hangoverRemaining;
    private bool _disposed;

    private StreamAudioCapture(WasapiRecorder recorder, Action<byte[]> onPacket)
    {
        _recorder = recorder;
        _onPacket = onPacket;
        _recorder.DataAvailable += OnData;
    }

    /// <summary>Total 20 ms frames seen, including silent ones (diagnostics/tests).</summary>
    public long FramesCaptured { get; private set; }

    /// <summary>Frames that carried sound and were sent.</summary>
    public long FramesSent { get; private set; }

    public static async Task<StreamAudioCapture> StartAsync(Action<byte[]> onPacket, Action<string> onError, uint? includeProcessId = null)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            throw new PlatformNotSupportedException("звук трансляции требует Windows 10 версии 2004 или новее");

        // 16-bit PCM is the format Microsoft's process-loopback sample uses; float is converted here.
        uint targetPid = includeProcessId is uint pid && pid != 0 ? pid : (uint)Environment.ProcessId;
        var mode = includeProcessId is uint p && p != 0
            ? ProcessLoopbackMode.IncludeTargetProcessTree
            : ProcessLoopbackMode.ExcludeTargetProcessTree;

        var recorder = await new WasapiRecorderBuilder()
            .WithProcessLoopback(targetPid, mode)
            .WithFormat(new WaveFormat(StreamAudioEncoder.SampleRate, 16, StreamAudioEncoder.Channels))
            .WithBufferLength(40)
            .BuildAsync()
            .ConfigureAwait(false);

        var capture = new StreamAudioCapture(recorder, onPacket);
        recorder.RecordingStopped += (_, e) =>
        {
            if (e.Exception != null)
                onError($"Звук трансляции остановлен: {e.Exception.Message}");
        };
        recorder.StartRecording();
        return capture;
    }

    private void OnData(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        bool silent = (flags & AudioClientBufferFlags.Silent) != 0;
        var samples = MemoryMarshal.Cast<byte, short>(buffer);

        lock (_sync)
        {
            if (_disposed)
                return;

            for (int i = 0; i < samples.Length; i++)
            {
                _frame[_framePos++] = silent ? 0f : samples[i] / 32768f;
                if (_framePos == _frame.Length)
                {
                    _framePos = 0;
                    FramesCaptured++;
                    if (ShouldSendFrame(_frame, ref _hangoverRemaining))
                    {
                        FramesSent++;
                        _onPacket(_encoder.Encode(_frame));
                    }
                }
            }
        }
    }

    internal static bool ShouldSendFrame(ReadOnlySpan<float> frame, ref int hangoverRemaining)
    {
        if (!IsSilent(frame))
        {
            hangoverRemaining = SilenceHangoverFrames;
            return true;
        }

        if (hangoverRemaining > 0)
        {
            hangoverRemaining--;
            return true;
        }

        return false;
    }

    private static bool IsSilent(ReadOnlySpan<float> frame)
    {
        foreach (float s in frame)
        {
            if (s > 0.0005f || s < -0.0005f)
                return false;
        }
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        try { _recorder.StopRecording(); } catch { }
        await _recorder.DisposeAsync().ConfigureAwait(false);
        _encoder.Dispose();
    }
}

/// <summary>
/// Plays a viewer's copy of the stream audio on the chosen output device.
/// Keeps ~60 ms of buffer, rebuffers after an underrun and skips ahead if latency grows past 400 ms.
/// </summary>
public sealed class StreamAudioPlayer : IDisposable
{
    private sealed class JitterProvider : ISampleProvider
    {
        private readonly BufferedWaveProvider _buffer;
        private readonly ISampleProvider _source;
        private readonly byte[] _drainScratch = new byte[4096];
        private bool _playing;

        public JitterProvider(BufferedWaveProvider buffer)
        {
            _buffer = buffer;
            _source = buffer.ToSampleProvider();
        }

        public WaveFormat WaveFormat => _source.WaveFormat;

        public int Read(Span<float> buffer)
        {
            var buffered = _buffer.BufferedDuration;
            if (!_playing)
            {
                if (buffered < TimeSpan.FromMilliseconds(60))
                {
                    buffer.Clear();
                    return buffer.Length;
                }
                _playing = true;
            }

            if (buffered > TimeSpan.FromMilliseconds(400))
            {
                // Network hiccup delivered a burst: drop the backlog without allocating in LOH.
                int dropBytes = _buffer.BufferedBytes - _buffer.WaveFormat.AverageBytesPerSecond / 10;
                dropBytes -= dropBytes % _buffer.WaveFormat.BlockAlign;
                while (dropBytes > 0)
                {
                    int chunk = Math.Min(dropBytes, _drainScratch.Length);
                    chunk -= chunk % _buffer.WaveFormat.BlockAlign;
                    if (chunk <= 0)
                        break;
                    int drained = _buffer.Read(_drainScratch.AsSpan(0, chunk));
                    if (drained <= 0)
                        break;
                    dropBytes -= drained;
                }
            }

            int read = _source.Read(buffer);
            if (read < buffer.Length)
            {
                buffer[read..].Clear();
                _playing = false; // underrun: build up a cushion again
            }
            return buffer.Length;
        }
    }

    private readonly StreamAudioDecoder _decoder = new();
    private readonly float[] _decoded = new float[StreamAudioEncoder.FrameFloats];
    private readonly byte[] _bytes = new byte[StreamAudioEncoder.FrameFloats * sizeof(float)];
    private readonly BufferedWaveProvider _buffer;
    private readonly VolumeSampleProvider _volume;
    private readonly object _sync = new();
    private WasapiPlayer? _output;
    private MMDevice? _device;
    private float _volumeLevel = 1f;
    private bool _muted;
    private bool _disposed;

    public StreamAudioPlayer(string? outputDeviceId)
    {
        _buffer = new BufferedWaveProvider(
            WaveFormat.CreateIeeeFloatWaveFormat(StreamAudioEncoder.SampleRate, StreamAudioEncoder.Channels),
            TimeSpan.FromSeconds(2))
        {
            DiscardOnBufferOverflow = true,
            ReadFully = false
        };
        _volume = new VolumeSampleProvider(new JitterProvider(_buffer));
        OpenOutputLocked(outputDeviceId);
    }

    private void OpenOutputLocked(string? outputDeviceId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            _device = ResolveDevice(enumerator, outputDeviceId);
            if (_device == null)
                return;

            ISampleProvider provider = _volume;
            using (var client = _device.CreateAudioClient())
            {
                var mix = client.MixFormat;
                if (mix.SampleRate != StreamAudioEncoder.SampleRate)
                    provider = new WdlResamplingSampleProvider(provider, mix.SampleRate);
                if (mix.Channels == 1)
                    provider = provider.ToMono();
                else if (mix.Channels > 2)
                {
                    var mux = new MultiplexingSampleProvider([provider], mix.Channels);
                    mux.ConnectInputToOutput(0, 0);
                    mux.ConnectInputToOutput(1, 1);
                    provider = mux;
                }
            }

            _output = new WasapiPlayerBuilder()
                .WithDevice(_device)
                .WithSharedMode()
                .WithLatency(60)
                .Build();
            _output.Init(provider.ToWaveProvider());
            _output.Play();
        }
        catch
        {
            // No output device: the stream is still watchable without sound.
            _output?.Dispose();
            _output = null;
            _device?.Dispose();
            _device = null;
        }
    }

    public void SwitchOutputDevice(string? outputDeviceId)
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            try { _output?.Stop(); } catch { }
            _output?.Dispose();
            _output = null;
            _device?.Dispose();
            _device = null;
            OpenOutputLocked(outputDeviceId);
            ApplyVolume();
        }
    }

    public bool HasOutput => _output != null;

    /// <summary>0..2 (200%).</summary>
    public float Volume
    {
        get => _volumeLevel;
        set
        {
            _volumeLevel = Math.Clamp(value, 0f, 2f);
            ApplyVolume();
        }
    }

    public bool Muted
    {
        get => _muted;
        set
        {
            _muted = value;
            ApplyVolume();
        }
    }

    private void ApplyVolume() => _volume.Volume = _muted ? 0f : _volumeLevel;

    /// <summary>Thread-safe; called from the network thread.</summary>
    public void Push(byte[] opusPacket)
    {
        lock (_sync)
        {
            if (_disposed || _output == null)
                return;
            int samples;
            try { samples = _decoder.Decode(opusPacket, _decoded); }
            catch { return; }
            Buffer.BlockCopy(_decoded, 0, _bytes, 0, samples * sizeof(float));
            _buffer.AddSamples(_bytes, 0, samples * sizeof(float));
        }
    }

    public void Clear() => _buffer.ClearBuffer();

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
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        try { _output?.Stop(); } catch { }
        _output?.Dispose();
        _device?.Dispose();
        _decoder.Dispose();
    }
}
