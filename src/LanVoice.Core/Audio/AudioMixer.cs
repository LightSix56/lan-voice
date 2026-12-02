namespace LanVoice.Core.Audio;

public readonly record struct MixerInput(float[] Samples, float Volume);

public static class AudioMixer
{
    public static void MixInto(Span<float> destination, IReadOnlyList<MixerInput> inputs)
    {
        destination.Clear();
        if (inputs.Count == 0)
            return;

        for (int p = 0; p < inputs.Count; p++)
        {
            float vol = Math.Clamp(inputs[p].Volume, 0f, 10f);
            if (vol <= 0f)
                continue;

            var src = inputs[p].Samples;
            int len = Math.Min(destination.Length, src.Length);
            for (int i = 0; i < len; i++)
                destination[i] += src[i] * vol;
        }

        for (int i = 0; i < destination.Length; i++)
            destination[i] = SoftLimit(destination[i]);
    }

    public static float SoftLimit(float sample)
    {
        if (float.IsNaN(sample))
            return 0f;

        float abs = MathF.Abs(sample);
        if (abs <= 0.8f)
            return sample;

        if (float.IsPositiveInfinity(abs))
            return MathF.CopySign(0.9999999f, sample);

        float excess = abs - 0.8f;
        float limited = MathF.Min(0.9999999f, 0.8f + 0.2f * MathF.Tanh(excess / 0.2f));
        return MathF.CopySign(limited, sample);
    }
}
