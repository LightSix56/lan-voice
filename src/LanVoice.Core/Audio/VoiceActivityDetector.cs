namespace LanVoice.Core.Audio;

public sealed class VoiceActivityDetector
{
    private readonly int _hangoverFrames;
    private int _hangoverRemaining;

    public VoiceActivityDetector(int thresholdPercent = 15, int hangoverFrames = 13)
    {
        ThresholdPercent = Math.Clamp(thresholdPercent, 0, 100);
        _hangoverFrames = Math.Max(0, hangoverFrames);
    }

    public int ThresholdPercent { get; set; }
    public float LastLevelPercent { get; private set; }
    public bool IsActive => _hangoverRemaining > 0;

    public bool ProcessFrame(ReadOnlySpan<float> samples)
    {
        float level = ComputeLevelPercent(samples);
        LastLevelPercent = level;

        if (ThresholdPercent <= 0 || level >= ThresholdPercent)
        {
            _hangoverRemaining = _hangoverFrames + 1;
            return true;
        }

        if (_hangoverRemaining > 0)
        {
            _hangoverRemaining--;
            return _hangoverRemaining > 0;
        }

        return false;
    }

    public void Reset()
    {
        _hangoverRemaining = 0;
        LastLevelPercent = 0f;
    }

    public static float ComputeLevelPercent(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
            return 0f;

        double sumSq = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double s = samples[i];
            sumSq += s * s;
        }

        double rms = Math.Sqrt(sumSq / samples.Length);
        if (rms <= 1e-6)
            return 0f;

        double db = 20.0 * Math.Log10(rms); // -60 dBFS .. 0 dBFS
        return (float)Math.Clamp((db + 60.0) / 60.0 * 100.0, 0.0, 100.0);
    }
}
