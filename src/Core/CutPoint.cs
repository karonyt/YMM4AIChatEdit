using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4AIChatEdit.Core;

static class CutPoint
{
    const double Hop = 0.004, Window = 0.016, Reach = 0.09;

    public static (double Time, double Quieter) Find(IAudioFileSource source, double near)
    {
        const double margin = 0.25;
        var start = Math.Max(0, near - Reach - margin);
        source.Seek(TimeSpan.FromSeconds(start));
        var samples = new float[(int)((near + Reach + margin - start) * source.Hz) * 2];
        var count = 0;
        for (int n; count < samples.Length && (n = source.Read(samples, count, samples.Length - count)) > 0;) count += n;
        double Level(double time)
        {
            int from = Math.Max(0, (int)((time - Window / 2 - start) * source.Hz) * 2), to = Math.Min(count, (int)((time + Window / 2 - start) * source.Hz) * 2);
            double sum = 0;
            for (var i = from; i < to; i++) sum += samples[i] * samples[i];
            return to <= from ? -100 : 10 * Math.Log10(sum / (to - from) + 1e-10);
        }
        var around = Enumerable.Range(0, (int)((2 * (Reach + margin)) / 0.01)).Select(i => Level(start + i * 0.01)).OrderDescending().ToList();
        var loud = around[around.Count / 5];
        var best = Enumerable.Range(0, (int)(2 * Reach / Hop) + 1).Select(i => near - Reach + i * Hop).Where(t => t >= 0)
            .MinBy(t => Math.Max(Level(t), loud - 40) + 12 * Math.Abs(t - near) / Reach);
        return (best, loud - Level(best));
    }
}
