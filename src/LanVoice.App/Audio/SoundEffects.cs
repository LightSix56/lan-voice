using LanVoice.Core.Audio;

namespace LanVoice.App.Audio;

public enum SoundEffect
{
    PeerJoined,
    PeerLeft,
    Message,
    Mention,
    Mute,
    Unmute,
    StreamStarted,
    RoomJoined,
    RoomLeft
}

/// <summary>
/// Short synthesized notification chimes mixed into the call output (so they follow the chosen device).
/// No sample files: every sound is generated once at startup.
/// </summary>
public sealed class SoundEffects
{
    private readonly Dictionary<SoundEffect, float[]> _sounds;
    private readonly List<(float[] Samples, int Position)> _playing = [];
    private readonly object _sync = new();

    public SoundEffects()
    {
        _sounds = new()
        {
            [SoundEffect.PeerJoined] = Notes((659, 90), (880, 140)),
            [SoundEffect.PeerLeft] = Notes((880, 90), (587, 160)),
            [SoundEffect.Message] = Notes((1047, 60), (1319, 90)),
            [SoundEffect.Mention] = Notes((1319, 70), (1568, 70), (1319, 70), (1568, 110)),
            [SoundEffect.Mute] = Notes((392, 110)),
            [SoundEffect.Unmute] = Notes((587, 110)),
            [SoundEffect.StreamStarted] = Notes((523, 80), (659, 80), (784, 150)),
            [SoundEffect.RoomJoined] = Notes((523, 90), (784, 90), (1047, 160)),
            [SoundEffect.RoomLeft] = Notes((1047, 90), (784, 90), (523, 160))
        };
    }

    public bool Enabled { get; set; } = true;

    /// <summary>0..1</summary>
    public float Volume { get; set; } = 0.35f;

    public void Play(SoundEffect effect)
    {
        if (!Enabled || !_sounds.TryGetValue(effect, out var samples))
            return;
        lock (_sync)
        {
            if (_playing.Count < 4)
                _playing.Add((samples, 0));
        }
    }

    /// <summary>Adds the active chimes to a mono 48 kHz frame (called from the audio thread).</summary>
    public void MixInto(Span<float> frame)
    {
        lock (_sync)
        {
            if (_playing.Count == 0)
                return;

            float vol = Volume;
            for (int p = _playing.Count - 1; p >= 0; p--)
            {
                var (samples, pos) = _playing[p];
                int n = Math.Min(frame.Length, samples.Length - pos);
                for (int i = 0; i < n; i++)
                    frame[i] = AudioMixer.SoftLimit(frame[i] + samples[pos + i] * vol);
                pos += n;
                if (pos >= samples.Length)
                    _playing.RemoveAt(p);
                else
                    _playing[p] = (samples, pos);
            }
        }
    }

    private static float[] Notes(params (double Hz, int Ms)[] notes)
    {
        const int rate = AudioConstants.SampleRate;
        var result = new List<float>();
        foreach (var (hz, ms) in notes)
        {
            int count = rate * ms / 1000;
            for (int i = 0; i < count; i++)
            {
                double t = (double)i / rate;
                double attack = Math.Min(1.0, i / (rate * 0.005));
                double decay = Math.Exp(-t * 18.0 * 100 / ms);
                double tone = Math.Sin(2 * Math.PI * hz * t) + 0.25 * Math.Sin(4 * Math.PI * hz * t);
                result.Add((float)(0.6 * attack * decay * tone));
            }
        }
        return result.ToArray();
    }
}
