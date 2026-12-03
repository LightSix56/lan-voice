namespace LanVoice.Core.Audio;

/// <summary>
/// Per-speaker zero-latency Automatic Gain Control (voice leveler) with noise-floor gating,
/// fast attack / smooth release, peak limiting, and click-free gain ramping.
/// </summary>
public sealed class VoiceAutoGain
{
    public const float DefaultTargetRms = 0.20f; // ~ -14 dBFS (Discord-like loudness)
    public const float MinGain = 0.25f;          // -12 dB
    public const float MaxGain = 30.0f;          // +29.5 dB (rescues very quiet mics)
    private const float SpeechFloorRms = 0.002f; // -54 dBFS: do not amplify silence/hiss
    private const float PeakCeiling = 0.90f;
    private const float AttackAlpha = 0.35f;     // fast gain reduction on loud peaks
    private const float ReleaseAlpha = 0.08f;    // smooth gain boost on quiet speech
    private const int RampSamples = 96;          // 2 ms at 48 kHz to prevent zipper clicks

    private float _currentGain = 1.0f;
    private float _lastAppliedGain = 1.0f;

    public float CurrentGain => _currentGain;

    public void Reset()
    {
        _currentGain = 1.0f;
        _lastAppliedGain = 1.0f;
    }

    /// <summary>
    /// Levels <paramref name="monoFrame"/> in-place toward <paramref name="targetPercent"/>% of <see cref="DefaultTargetRms"/>.
    /// </summary>
    public void ProcessInPlace(Span<float> monoFrame, int targetPercent)
    {
        if (monoFrame.IsEmpty)
            return;

        float targetRms = DefaultTargetRms * (Math.Clamp(targetPercent, 50, 250) / 100f);

        double sumSq = 0;
        float peak = 0f;
        for (int i = 0; i < monoFrame.Length; i++)
        {
            float s = monoFrame[i];
            sumSq += (double)s * s;
            float abs = MathF.Abs(s);
            if (abs > peak)
                peak = abs;
        }

        float rms = MathF.Sqrt((float)(sumSq / monoFrame.Length));
        if (rms >= SpeechFloorRms)
        {
            float desiredGain = Math.Clamp(targetRms / rms, MinGain, MaxGain);
            float alpha = desiredGain < _currentGain ? AttackAlpha : ReleaseAlpha;
            _currentGain += (desiredGain - _currentGain) * alpha;
        }

        float appliedGain = _currentGain;
        if (peak > 1e-6f && peak * appliedGain > PeakCeiling)
        {
            appliedGain = PeakCeiling / peak;
            if (appliedGain < _currentGain)
                _currentGain = Math.Max(MinGain, appliedGain);
        }

        float startGain = _lastAppliedGain;
        int rampLen = Math.Min(RampSamples, monoFrame.Length);
        float invRamp = rampLen > 0 ? 1f / rampLen : 0f;

        for (int i = 0; i < rampLen; i++)
        {
            float g = startGain + (appliedGain - startGain) * ((i + 1) * invRamp);
            monoFrame[i] *= g;
        }

        for (int i = rampLen; i < monoFrame.Length; i++)
            monoFrame[i] *= appliedGain;

        _lastAppliedGain = appliedGain;
    }
}
