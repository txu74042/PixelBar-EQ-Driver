using NAudio.Wave;

namespace PixelBar.Assistant.Voice;

/// <summary>
/// Generates pleasant, soft glass-bell audio chimes in memory (zero external WAV assets).
/// </summary>
public static class ChimePlayer
{
    public static void PlayWakeChime(float volume = 0.32f)
        => PlayTones(new[] { (587.33, 0.0, 0.11), (880.00, 0.075, 0.16) }, volume); // Soft rising D5 -> A5

    public static void PlayEndListenChime(float volume = 0.22f)
        => PlayTones(new[] { (783.99, 0.0, 0.09), (587.33, 0.055, 0.11) }, volume); // Gentle G5 -> D5

    public static void PlayTimerAlarm(float volume = 0.42f)
        => PlayTones(new[]
        {
            (880.0, 0.00, 0.18), (1174.66, 0.14, 0.24),
            (880.0, 0.48, 0.18), (1174.66, 0.62, 0.24),
            (880.0, 0.96, 0.20), (1318.51, 1.12, 0.35)
        }, volume);

    private static void PlayTones((double FreqHz, double StartSec, double DurationSec)[] notes, float volume)
    {
        const int sr = 48000;
        double totalSec = notes.Max(n => n.StartSec + n.DurationSec) + 0.05;
        int totalSamples = (int)(totalSec * sr);
        var pcm = new byte[totalSamples * 2];

        for (int i = 0; i < totalSamples; i++)
        {
            double t = (double)i / sr;
            double mix = 0.0;
            foreach (var (freq, start, dur) in notes)
            {
                double dt = t - start;
                if (dt < 0 || dt > dur) continue;
                double attack = Math.Min(1.0, dt / 0.012);
                double decay = Math.Exp(-dt * (5.5 / dur));
                double env = attack * decay;
                // Fundamental + subtle 2nd harmonic for warm bell tone
                mix += env * (0.82 * Math.Sin(2.0 * Math.PI * freq * dt) + 0.18 * Math.Sin(4.0 * Math.PI * freq * dt));
            }
            short s = (short)Math.Clamp(mix * volume * 32767.0, short.MinValue, short.MaxValue);
            pcm[i * 2] = (byte)(s & 0xFF);
            pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }

        _ = Task.Run(() =>
        {
            try
            {
                using var ms = new MemoryStream(pcm);
                using var raw = new RawSourceWaveStream(ms, new WaveFormat(sr, 16, 1));
                using var wo = new WaveOut();
                using var done = new ManualResetEventSlim(false);
                wo.PlaybackStopped += (_, _) => done.Set();
                wo.Init(raw);
                wo.Play();
                done.Wait(TimeSpan.FromSeconds(totalSec + 1.0));
            }
            catch { }
        });
    }
}
