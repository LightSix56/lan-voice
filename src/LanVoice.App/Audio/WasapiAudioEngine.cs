using System.Collections.Concurrent;
using LanVoice.Core.Audio;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace LanVoice.App.Audio;

public sealed record AudioDeviceItem(string Id, string Name);

public sealed class WasapiAudioEngine : IDisposable
{
#pragma warning disable CS0618 // NAudio 3.3.0 marks WasapiCapture/WasapiOut obsolete; intentionally used here for synchronous ISampleProvider/event-sync integration.
    private sealed class CapturePipeline : IDisposable
    {
        private readonly MMDevice _device;
        private readonly WasapiCapture _capture;
        private readonly BufferedWaveProvider _buffer;
        private readonly ISampleProvider _resampledMono48k;
        private readonly Action<float[]> _onFrameReady;
        private readonly Func<bool> _noiseSuppressionEnabled;
        private readonly NeuralNoiseSuppressor _noiseSuppression = new();
        private bool _noiseSuppressionWasOn;
        private readonly float[] _readScratch = new float[AudioConstants.FrameSamples];
        private readonly float[] _accumFrame = new float[AudioConstants.FrameSamples];
        private int _accumPos;

        public CapturePipeline(MMDevice device, Action<float[]> onFrameReady, Action<string> onError, Func<bool> noiseSuppressionEnabled)
        {
            _device = device;
            _onFrameReady = onFrameReady;
            _noiseSuppressionEnabled = noiseSuppressionEnabled;
            WasapiCapture? capture = null;

            try
            {
                capture = new WasapiCapture(device, useEventSync: true, audioBufferMillisecondsLength: 20);
                var wf = capture.WaveFormat;

                _buffer = new BufferedWaveProvider(wf)
                {
                    DiscardOnBufferOverflow = true,
                    ReadFully = false
                };

                ISampleProvider sample = _buffer.ToSampleProvider();
                if (wf.Channels == 2)
                    sample = sample.ToMono();
                else if (wf.Channels > 2)
                    sample = new MultiplexingSampleProvider([sample], 1);

                if (wf.SampleRate != AudioConstants.SampleRate)
                    sample = new WdlResamplingSampleProvider(sample, AudioConstants.SampleRate);

                _resampledMono48k = sample;

                capture.DataAvailable += (_, args) =>
                {
                    if (args.BytesRecorded <= 0)
                        return;

                    _buffer.AddSamples(args.BufferSpan);
                    DrainFrames();
                };

                capture.RecordingStopped += (_, args) =>
                {
                    if (args.Exception != null)
                        onError($"Ошибка микрофона: {args.Exception.Message}");
                };

                capture.StartRecording();
                _capture = capture;
            }
            catch
            {
                if (capture != null)
                {
                    try { capture.StopRecording(); } catch { }
                    capture.Dispose();
                }
                _device.Dispose();
                throw;
            }
        }

        private void DrainFrames()
        {
            while (true)
            {
                int needed = AudioConstants.FrameSamples - _accumPos;
                int read = _resampledMono48k.Read(_readScratch.AsSpan(0, needed));
                if (read <= 0)
                    break;

                _readScratch.AsSpan(0, read).CopyTo(_accumFrame.AsSpan(_accumPos));
                _accumPos += read;

                if (_accumPos == AudioConstants.FrameSamples)
                {
                    bool suppress = _noiseSuppressionEnabled();
                    if (suppress)
                    {
                        if (!_noiseSuppressionWasOn)
                            _noiseSuppression.Reset();
                        _noiseSuppression.Process(_accumFrame);
                    }
                    _noiseSuppressionWasOn = suppress;
                    _onFrameReady(_accumFrame);
                    _accumPos = 0;
                }
            }
        }

        public void Dispose()
        {
            try { _capture.StopRecording(); } catch { }
            _capture.Dispose();
            _noiseSuppression.Dispose();
            _device.Dispose();
        }
    }

    private sealed class VoiceMixerSampleProvider : ISampleProvider
    {
        private readonly Action<float[]> _pullFrame;
        private readonly SoundEffects _sfx;
        private readonly ConcurrentQueue<float[]> _micLoopback;
        private readonly float[] _staging = new float[AudioConstants.FrameSamples];
        private int _stagingPos = AudioConstants.FrameSamples;

        public VoiceMixerSampleProvider(Action<float[]> pullFrame, SoundEffects sfx, ConcurrentQueue<float[]> micLoopback)
        {
            _pullFrame = pullFrame;
            _sfx = sfx;
            _micLoopback = micLoopback;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(AudioConstants.SampleRate, 1);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(Span<float> buffer)
        {
            int written = 0;
            while (written < buffer.Length)
            {
                if (_stagingPos >= AudioConstants.FrameSamples)
                {
                    _pullFrame(_staging);
                    _sfx.MixInto(_staging);
                    if (_micLoopback.TryDequeue(out var loop))
                    {
                        for (int i = 0; i < _staging.Length && i < loop.Length; i++)
                            _staging[i] = Math.Clamp(_staging[i] + loop[i], -0.98f, 0.98f);
                    }
                    _stagingPos = 0;
                }

                int avail = AudioConstants.FrameSamples - _stagingPos;
                int toCopy = Math.Min(avail, buffer.Length - written);
                _staging.AsSpan(_stagingPos, toCopy).CopyTo(buffer[written..]);
                _stagingPos += toCopy;
                written += toCopy;
            }
            return written;
        }
    }

    private readonly object _lock = new();
    private readonly Action<float[]> _onCaptureFrame;
    private readonly Action<float[]> _onOutputPull;
    private readonly Action<string> _onAudioError;
    private readonly Action<bool> _onStreamLost;

    private CapturePipeline? _capturePipeline;
    private volatile bool _noiseSuppressionEnabled;
    private volatile bool _micLoopbackTestEnabled;
    private readonly ConcurrentQueue<float[]> _micLoopbackQueue = new();

    /// <summary>Notification chimes mixed into the call output.</summary>
    public SoundEffects Sfx { get; } = new();

    /// <summary>Spectral noise suppression on the microphone (fans, keyboard hum).</summary>
    public bool NoiseSuppressionEnabled
    {
        get => _noiseSuppressionEnabled;
        set => _noiseSuppressionEnabled = value;
    }

    /// <summary>When true, routes the processed microphone signal (after RNNoise) back to speakers for self-testing.</summary>
    public bool MicLoopbackTestEnabled
    {
        get => _micLoopbackTestEnabled;
        set
        {
            _micLoopbackTestEnabled = value;
            if (!value)
            {
                while (_micLoopbackQueue.TryDequeue(out _)) { }
            }
        }
    }
    private WasapiOut? _wasapiOut;
    private MMDevice? _outputDevice;

    public WasapiAudioEngine(
        Action<float[]> onCaptureFrame,
        Action<float[]> onOutputPull,
        Action<string> onAudioError,
        Action<bool> onStreamLost)
    {
        _onCaptureFrame = onCaptureFrame;
        _onOutputPull = onOutputPull;
        _onAudioError = onAudioError;
        _onStreamLost = onStreamLost;
    }

    public static (List<AudioDeviceItem> Inputs, List<AudioDeviceItem> Outputs) EnumerateDevices()
    {
        using var enumerator = new MMDeviceEnumerator();
        return (EnumerateFlow(enumerator, DataFlow.Capture), EnumerateFlow(enumerator, DataFlow.Render));
    }

    private static List<AudioDeviceItem> EnumerateFlow(MMDeviceEnumerator enumerator, DataFlow flow)
    {
        var items = new List<AudioDeviceItem>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            using (device)
                items.Add(new AudioDeviceItem(device.ID, device.FriendlyName));
        }
        return items;
    }

    public void StartInput(string? deviceId)
    {
        string? error = null;
        lock (_lock)
        {
            _capturePipeline?.Dispose();
            _capturePipeline = null;

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = ResolveDevice(enumerator, DataFlow.Capture, deviceId);
                if (device == null)
                {
                    error = "Не найден активный микрофон.";
                }
                else
                {
                    // A stream that stops with an error (device unplugged, format change) is reported
                    // as lost so the owner can reopen it instead of leaving the app silent.
                    CapturePipeline? created = null;
                    created = new CapturePipeline(device, frame =>
                    {
                        if (_micLoopbackTestEnabled)
                        {
                            while (_micLoopbackQueue.Count >= 4)
                                _micLoopbackQueue.TryDequeue(out _);
                            var copy = new float[frame.Length];
                            frame.CopyTo(copy, 0);
                            _micLoopbackQueue.Enqueue(copy);
                        }
                        _onCaptureFrame(frame);
                    }, msg =>
                    {
                        bool isCurrent;
                        lock (_lock)
                            isCurrent = ReferenceEquals(_capturePipeline, created);
                        if (!isCurrent)
                            return;
                        _onAudioError(msg);
                        _onStreamLost(true);
                    }, () => _noiseSuppressionEnabled);
                    _capturePipeline = created;
                }
            }
            catch (Exception ex)
            {
                error = $"Не удалось открыть микрофон: {ex.Message}";
            }
        }

        if (error != null)
            _onAudioError(error);
    }

    public void StartOutput(string? deviceId)
    {
        string? error = null;
        lock (_lock)
        {
            StopOutputLocked();

            MMDevice? device = null;
            WasapiOut? wasapiOut = null;
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                device = ResolveDevice(enumerator, DataFlow.Render, deviceId);
                if (device == null)
                {
                    error = "Не найдено активное устройство вывода звука.";
                }
                else
                {
                    wasapiOut = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: 60);
                    using var audioClient = device.CreateAudioClient();
                    var targetFmt = audioClient.MixFormat;

                    ISampleProvider provider = new VoiceMixerSampleProvider(_onOutputPull, Sfx, _micLoopbackQueue);
                    if (targetFmt.SampleRate != AudioConstants.SampleRate)
                        provider = new WdlResamplingSampleProvider(provider, targetFmt.SampleRate);

                    if (targetFmt.Channels == 2)
                        provider = provider.ToStereo();
                    else if (targetFmt.Channels > 2)
                    {
                        var mux = new MultiplexingSampleProvider([provider], targetFmt.Channels);
                        mux.ConnectInputToOutput(0, 0);
                        mux.ConnectInputToOutput(0, 1);
                        provider = mux;
                    }

                    var activeOut = wasapiOut;
                    activeOut.PlaybackStopped += (_, args) =>
                    {
                        if (args.Exception == null)
                            return;
                        bool isCurrent;
                        lock (_lock)
                            isCurrent = ReferenceEquals(_wasapiOut, activeOut);
                        if (!isCurrent)
                            return;
                        _onAudioError($"Ошибка вывода звука: {args.Exception.Message}");
                        _onStreamLost(false);
                    };

                    wasapiOut.Init(provider);
                    wasapiOut.Play();
                    _wasapiOut = wasapiOut;
                    _outputDevice = device;
                    wasapiOut = null;
                    device = null;
                }
            }
            catch (Exception ex)
            {
                try { wasapiOut?.Stop(); } catch { }
                wasapiOut?.Dispose();
                device?.Dispose();
                error = $"Не удалось открыть устройство вывода: {ex.Message}";
            }
        }

        if (error != null)
            _onAudioError(error);
    }

    private void StopOutputLocked()
    {
        try { _wasapiOut?.Stop(); } catch { }
        _wasapiOut?.Dispose();
        _wasapiOut = null;
        _outputDevice?.Dispose();
        _outputDevice = null;
    }

    private static MMDevice? ResolveDevice(MMDeviceEnumerator enumerator, DataFlow flow, string? deviceId)
    {
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            try
            {
                var specific = enumerator.GetDevice(deviceId);
                if (specific.State == DeviceState.Active)
                    return specific;
                specific.Dispose();
            }
            catch { /* Fall back to default */ }
        }

        return enumerator.TryGetDefaultAudioEndpoint(flow, Role.Communications, out var comm)
            ? comm
            : enumerator.TryGetDefaultAudioEndpoint(flow, Role.Multimedia, out var multi)
                ? multi
                : null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _capturePipeline?.Dispose();
            _capturePipeline = null;
            StopOutputLocked();
        }
    }
#pragma warning restore CS0618
}
