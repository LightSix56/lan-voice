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
        private readonly WasapiCapture _capture;
        private readonly BufferedWaveProvider _buffer;
        private readonly ISampleProvider _resampledMono48k;
        private readonly Action<float[]> _onFrameReady;
        private readonly float[] _readScratch = new float[AudioConstants.FrameSamples];
        private readonly float[] _accumFrame = new float[AudioConstants.FrameSamples];
        private int _accumPos;

        public CapturePipeline(MMDevice device, Action<float[]> onFrameReady, Action<string> onError)
        {
            _onFrameReady = onFrameReady;
            _capture = new WasapiCapture(device, useEventSync: true, audioBufferMillisecondsLength: 20);
            var wf = _capture.WaveFormat;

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

            _capture.DataAvailable += (_, args) =>
            {
                if (args.BytesRecorded <= 0)
                    return;

                _buffer.AddSamples(args.BufferSpan);
                DrainFrames();
            };

            _capture.RecordingStopped += (_, args) =>
            {
                if (args.Exception != null)
                    onError($"Ошибка микрофона: {args.Exception.Message}");
            };

            _capture.StartRecording();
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
                    _onFrameReady(_accumFrame);
                    _accumPos = 0;
                }
            }
        }

        public void Dispose()
        {
            try { _capture.StopRecording(); } catch { }
            _capture.Dispose();
        }
    }

    private sealed class VoiceMixerSampleProvider : ISampleProvider
    {
        private readonly Action<float[]> _pullFrame;
        private readonly float[] _staging = new float[AudioConstants.FrameSamples];
        private int _stagingPos = AudioConstants.FrameSamples;

        public VoiceMixerSampleProvider(Action<float[]> pullFrame)
        {
            _pullFrame = pullFrame;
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

    private CapturePipeline? _capturePipeline;
    private WasapiOut? _wasapiOut;

    public WasapiAudioEngine(
        Action<float[]> onCaptureFrame,
        Action<float[]> onOutputPull,
        Action<string> onAudioError)
    {
        _onCaptureFrame = onCaptureFrame;
        _onOutputPull = onOutputPull;
        _onAudioError = onAudioError;
    }

    public static (List<AudioDeviceItem> Inputs, List<AudioDeviceItem> Outputs) EnumerateDevices()
    {
        using var enumerator = new MMDeviceEnumerator();
        var inputs = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
            .Select(d => new AudioDeviceItem(d.ID, d.FriendlyName))
            .ToList();

        var outputs = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
            .Select(d => new AudioDeviceItem(d.ID, d.FriendlyName))
            .ToList();

        return (inputs, outputs);
    }

    public void StartInput(string? deviceId)
    {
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
                    _onAudioError("Не найден активный микрофон.");
                    return;
                }

                _capturePipeline = new CapturePipeline(device, _onCaptureFrame, _onAudioError);
            }
            catch (Exception ex)
            {
                _onAudioError($"Не удалось открыть микрофон: {ex.Message}");
            }
        }
    }

    public void StartOutput(string? deviceId)
    {
        lock (_lock)
        {
            try { _wasapiOut?.Stop(); } catch { }
            _wasapiOut?.Dispose();
            _wasapiOut = null;

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = ResolveDevice(enumerator, DataFlow.Render, deviceId);
                if (device == null)
                {
                    _onAudioError("Не найдено активное устройство вывода звука.");
                    return;
                }

                var wasapiOut = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: 40);
                using var audioClient = device.CreateAudioClient();
                var targetFmt = audioClient.MixFormat;

                ISampleProvider provider = new VoiceMixerSampleProvider(_onOutputPull);
                if (targetFmt.SampleRate != AudioConstants.SampleRate)
                    provider = new WdlResamplingSampleProvider(provider, targetFmt.SampleRate);

                if (targetFmt.Channels == 2)
                    provider = provider.ToStereo();
                else if (targetFmt.Channels > 2)
                {
                    var mux = new MultiplexingSampleProvider([provider], targetFmt.Channels);
                    for (int ch = 0; ch < targetFmt.Channels; ch++)
                        mux.ConnectInputToOutput(0, ch);
                    provider = mux;
                }

                wasapiOut.PlaybackStopped += (_, args) =>
                {
                    if (args.Exception != null)
                        _onAudioError($"Ошибка вывода звука: {args.Exception.Message}");
                };

                wasapiOut.Init(provider);
                wasapiOut.Play();
                _wasapiOut = wasapiOut;
            }
            catch (Exception ex)
            {
                _onAudioError($"Не удалось открыть устройство вывода: {ex.Message}");
            }
        }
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

            try { _wasapiOut?.Stop(); } catch { }
            _wasapiOut?.Dispose();
            _wasapiOut = null;
        }
    }
#pragma warning restore CS0618
}
