using LanVoice.Core.Audio;
using NAudio.Effects;
using NAudio.Wave;
using RNNoise.NET;

namespace LanVoice.App.Audio;

/// <summary>
/// Neural-network noise suppressor powered by Mozilla RNNoise (48 kHz, 10 ms frames) with
/// an 80 Hz high-pass filter and neural-VAD soft gate that blocks non-speech mouth/keyboard sounds
/// (chewing, smacking, clicks, fans) while keeping real speech transparent.
/// Falls back to NAudio's spectral <see cref="NoiseSuppressionEffect"/> if the native DLL cannot load.
/// </summary>
public sealed class NeuralNoiseSuppressor : IDisposable
{
    public const int SubFrameSamples = 480; // 10 ms at 48 kHz
    private const float PcmScale = 32768f;
    private const float InvPcmScale = 1f / 32768f;

    // 1st-order high-pass filter at ~80 Hz for 48 kHz sample rate: alpha = 1 / (1 + 2*pi*80/48000)
    private const float HighPassAlpha = 0.98964f;

    // Neural VAD soft-gate tuning: RNNoise scores real speech ~0.75..0.99 and non-speech
    // (chewing, smacking, keyboard clicks, fans, white noise) ~0.0..0.45.
    private const float SpeechOnsetThreshold = 0.65f;
    private const float SpeechHoldThreshold = 0.45f;
    private const int SpeechHangoverSubFrames = 24; // 240 ms
    private const float NonSpeechFloorGain = 0.02f; // -34 dB attenuation for non-speech noises
    private const float AttackCoeff = 0.03f;        // ~0.7 ms per-sample ramp up (zero syllable clipping)
    private const float ReleaseCoeff = 0.0008f;     // ~25 ms per-sample ramp down (smooth, no pumping)

    private IntPtr _state;
    private bool _useFallback;
    private NoiseSuppressionEffect? _fallback;
    private readonly float[] _inSubFrame = new float[SubFrameSamples];
    private readonly float[] _outSubFrame = new float[SubFrameSamples];

    private float _hpPrevIn;
    private float _hpPrevOut;
    private float _gateGain = NonSpeechFloorGain;
    private int _hangoverRemaining;
    private int _speechOnsetCount;
    private bool _disposed;

    public NeuralNoiseSuppressor()
    {
        TryCreateNative();
    }

    public bool IsNeuralActive => !_useFallback && _state != IntPtr.Zero;
    public float LastSpeechProbability { get; private set; }

    private void TryCreateNative()
    {
        try
        {
            _state = Native.rnnoise_create(IntPtr.Zero);
            if (_state != IntPtr.Zero)
            {
                _useFallback = false;
                return;
            }
        }
        catch
        {
            _state = IntPtr.Zero;
        }

        _useFallback = true;
        _fallback = new NoiseSuppressionEffect();
        ((IAudioEffect)_fallback).Configure(WaveFormat.CreateIeeeFloatWaveFormat(AudioConstants.SampleRate, 1));
    }

    public void Reset()
    {
        if (_disposed)
            return;

        _hpPrevIn = 0f;
        _hpPrevOut = 0f;
        _gateGain = NonSpeechFloorGain;
        _hangoverRemaining = 0;
        _speechOnsetCount = 0;
        LastSpeechProbability = 0f;

        if (_useFallback)
        {
            _fallback?.Reset();
            return;
        }

        if (_state != IntPtr.Zero)
        {
            try { Native.rnnoise_destroy(_state); } catch { }
            _state = IntPtr.Zero;
        }
        TryCreateNative();
    }

    public unsafe void Process(Span<float> samples)
    {
        if (_disposed || samples.IsEmpty)
            return;

        if (_useFallback || _state == IntPtr.Zero)
        {
            _fallback?.Process(samples);
            return;
        }

        // 1. Remove sub-80 Hz rumble / plosives / DC offset before neural inference.
        for (int i = 0; i < samples.Length; i++)
        {
            float x = samples[i];
            float y = HighPassAlpha * (_hpPrevOut + x - _hpPrevIn);
            _hpPrevIn = x;
            _hpPrevOut = y;
            samples[i] = y;
        }

        // 2. Process in exact 480-sample (10 ms) RNNoise frames.
        int offset = 0;
        while (offset + SubFrameSamples <= samples.Length)
        {
            for (int i = 0; i < SubFrameSamples; i++)
                _inSubFrame[i] = Math.Clamp(samples[offset + i], -1f, 1f) * PcmScale;

            float vadProb;
            fixed (float* pIn = _inSubFrame)
            fixed (float* pOut = _outSubFrame)
            {
                vadProb = Native.rnnoise_process_frame(_state, pOut, pIn);
            }
            LastSpeechProbability = vadProb;

            if (vadProb >= SpeechOnsetThreshold)
            {
                _speechOnsetCount += vadProb >= 0.85f ? 2 : 1;
                if (_hangoverRemaining > 0 || _speechOnsetCount >= 3)
                    _hangoverRemaining = SpeechHangoverSubFrames;
            }
            else if (vadProb >= SpeechHoldThreshold && _hangoverRemaining > 0)
            {
                _speechOnsetCount = 0;
                _hangoverRemaining = Math.Max(_hangoverRemaining, SpeechHangoverSubFrames / 2);
            }
            else
            {
                _speechOnsetCount = 0;
                if (_hangoverRemaining > 0)
                    _hangoverRemaining--;
            }

            float targetGain = _hangoverRemaining > 0 ? 1f : NonSpeechFloorGain;
            float gain = _gateGain;

            for (int i = 0; i < SubFrameSamples; i++)
            {
                float coeff = targetGain > gain ? AttackCoeff : ReleaseCoeff;
                gain += (targetGain - gain) * coeff;
                float s = _outSubFrame[i] * InvPcmScale * gain;
                samples[offset + i] = Math.Clamp(s, -1f, 1f);
            }

            _gateGain = gain;
            offset += SubFrameSamples;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_state != IntPtr.Zero)
        {
            try { Native.rnnoise_destroy(_state); } catch { }
            _state = IntPtr.Zero;
        }
    }
}
