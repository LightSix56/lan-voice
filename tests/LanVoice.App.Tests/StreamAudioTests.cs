using System.Diagnostics;
using System.IO;
using LanVoice.App.Audio;
using LanVoice.Core.Audio;
using NAudio.Effects;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Xunit.Abstractions;

namespace LanVoice.App.Tests;

public class StreamAudioTests
{
    private readonly ITestOutputHelper _output;

    public StreamAudioTests(ITestOutputHelper output) => _output = output;

    // Very quiet (-50 dBFS) so the test does not disturb anyone, but well above the silence gate.
    private const float ToneAmplitude = 0.003f;

    private static string WriteToneWav(string path, double seconds)
    {
        var format = new WaveFormat(48000, 16, 2);
        using var writer = new WaveFileWriter(path, format);
        int frames = (int)(48000 * seconds);
        for (int i = 0; i < frames; i++)
        {
            short s = (short)(ToneAmplitude * 32767 * Math.Sin(2 * Math.PI * 440 * i / 48000.0));
            writer.WriteSample(s / 32768f);
            writer.WriteSample(s / 32768f);
        }
        return path;
    }

    [Fact]
    public async Task ProcessLoopback_CapturesOtherAppsButNotLanVoiceItself()
    {
        long ownFramesSent;
        long packets = 0;
        await using var capture = await StreamAudioCapture.StartAsync(_ => Interlocked.Increment(ref packets), msg => _output.WriteLine(msg));

        // 1) Our own process plays a tone: it must be excluded (no echo of the call for viewers).
        var signal = new SignalGenerator(48000, 2) { Frequency = 440, Gain = ToneAmplitude, Type = SignalGeneratorType.Sin };
        using (var player = new WasapiPlayerBuilder().WithSharedMode().Build())
        {
            player.Init(signal.Take(TimeSpan.FromSeconds(1.2)).ToWaveProvider());
            player.Play();
            await Task.Delay(1500);
        }
        ownFramesSent = capture.FramesSent;
        _output.WriteLine($"own tone: captured {capture.FramesCaptured} frames, sent {ownFramesSent}");

        // 2) Another application plays the same tone: it must be captured.
        //    It is started through WMI so that it is NOT a child of the test process
        //    (exclude mode drops the whole process tree, children included).
        string dir = Path.Combine(Path.GetTempPath(), $"lv-tone-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string wav = WriteToneWav(Path.Combine(dir, "tone.wav"), 2.0);
        string script = Path.Combine(dir, "play.ps1");
        File.WriteAllText(script, $"(New-Object Media.SoundPlayer '{wav}').PlaySync()");
        try
        {
            string psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            string cmd = $"\"{psExe}\" -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"";
            var psi = new ProcessStartInfo(psExe)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add($"$res = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{{CommandLine='{cmd}'}}; if ($res.ReturnValue -ne 0) {{ throw ('Win32_Process.Create failed: ' + $res.ReturnValue) }}");
            using var launcher = Process.Start(psi)!;
            string stderr = await launcher.StandardError.ReadToEndAsync();
            await launcher.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(launcher.ExitCode == 0, $"Win32_Process launcher failed ({launcher.ExitCode}): {stderr}");
            await Task.Delay(4000);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        long otherFramesSent = capture.FramesSent - ownFramesSent;
        _output.WriteLine($"other process tone: sent {otherFramesSent} frames, captured total {capture.FramesCaptured}, packets {packets}");

        Assert.True(capture.FramesCaptured > 50, "process loopback delivered no audio buffers");
        // Our tone lasts ~60 frames: a broken exclusion leaks nearly all of them. A few frames may come from
        // unrelated system sounds (notifications of other apps) while the test runs, so only half counts as a leak.
        Assert.True(ownFramesSent < 30, $"LanVoice's own audio leaked into the stream: {ownFramesSent} of ~60 frames");
        Assert.True(otherFramesSent >= 30, $"other application's audio was not captured: {otherFramesSent} frames");
    }

    [Fact]
    public void Player_DecodesPackets_WithoutThrowing()
    {
        using var player = new StreamAudioPlayer(null);
        using var enc = new StreamAudioEncoder();
        var silence = new float[StreamAudioEncoder.FrameFloats];
        for (int i = 0; i < 50; i++)
            player.Push(enc.Encode(silence));
        player.Volume = 1.5f;
        player.Muted = true;
        Assert.Equal(1.5f, player.Volume);
    }

    [Fact]
    public void NoiseSuppression_ReducesStationaryNoise()
    {
        var fx = new NoiseSuppressionEffect();
        ((IAudioEffect)fx).Configure(WaveFormat.CreateIeeeFloatWaveFormat(48000, 1));
        var rnd = new Random(1);
        double inEnergy = 0, outEnergy = 0;
        var block = new float[960];
        for (int b = 0; b < 200; b++) // 4 s of white noise
        {
            for (int i = 0; i < block.Length; i++)
                block[i] = (float)(rnd.NextDouble() * 2 - 1) * 0.05f;
            double e = block.Sum(x => (double)x * x);
            fx.Process(block);
            if (b >= 100) // after adaptation
            {
                inEnergy += e;
                outEnergy += block.Sum(x => (double)x * x);
            }
        }
        double reductionDb = 10 * Math.Log10(inEnergy / Math.Max(outEnergy, 1e-12));
        _output.WriteLine($"noise reduction: {reductionDb:0.0} dB");
        Assert.True(reductionDb > 6, $"noise reduced by only {reductionDb:0.0} dB");
    }

    [Fact]
    public void Capture_Applies15FrameHangoverAfterNonSilentAudio()
    {
        var silence = new float[StreamAudioEncoder.FrameFloats];
        var loud = new float[StreamAudioEncoder.FrameFloats];
        loud[0] = 0.25f;

        int hangover = 0;

        // Leading silence before any audio should be skipped.
        Assert.False(StreamAudioCapture.ShouldSendFrame(silence, ref hangover));

        // Non-silent frame sends and arms 15-frame (300 ms) hangover.
        Assert.True(StreamAudioCapture.ShouldSendFrame(loud, ref hangover));
        Assert.Equal(StreamAudioCapture.SilenceHangoverFrames, hangover);
        Assert.Equal(15, StreamAudioCapture.SilenceHangoverFrames);

        // Next 15 silent frames keep flowing continuously, then frame 16 stops.
        for (int i = 0; i < 15; i++)
            Assert.True(StreamAudioCapture.ShouldSendFrame(silence, ref hangover));

        Assert.False(StreamAudioCapture.ShouldSendFrame(silence, ref hangover));
    }
}
