using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4AIChatEdit.Core;

static class CutPoint
{
    const double Hop = 0.004, Reach = 0.09;

    public static (double Time, double Quieter) Find(IAudioFileSource source, double near)
    {
        var sound = new Sound(source, near - Reach - 0.25, near + Reach + 0.25);
        var best = Steps(near - Reach, near + Reach).MinBy(t => Math.Max(sound.Level(t), sound.Loud - 40) + 12 * Math.Abs(t - near) / Reach);
        return (best, sound.Loud - sound.Level(best));
    }

    public static (double Time, double Quieter) PastStop(IAudioFileSource source, double from, (double Time, double Quieter) to)
    {
        var sound = new Sound(source, from, to.Time + 0.7);
        if (sound.Islands(from, to.Time).Count(i => i.To - i.From >= 0.04) != 1 || !Steps(to.Time - 0.012, to.Time + 0.012).Any(sound.Quiet)) return to;
        if (sound.Islands(to.Time, to.Time + 0.6).FirstOrDefault(i => i.To - i.From >= 0.03) is not { To: > 0 } rest || rest.From - to.Time > 0.2) return to;
        if (rest.To - rest.From > 0.3) return (to.Time, 0);
        var best = Steps(rest.To, rest.To + 0.06).TakeWhile(sound.Quiet).DefaultIfEmpty(rest.To).MinBy(sound.Level);
        return (best, sound.Loud - sound.Level(best));
    }

    static IEnumerable<double> Steps(double from, double to) => Enumerable.Range(0, (int)Math.Round((to - from) / Hop) + 1).Select(i => from + i * Hop).Where(t => t >= 0);

    sealed class Sound
    {
        const double Window = 0.016;
        readonly float[] samples;
        readonly double start;
        readonly int count, hz;

        public double Loud { get; }

        public Sound(IAudioFileSource source, double from, double to)
        {
            start = Math.Max(0, from);
            hz = source.Hz;
            source.Seek(TimeSpan.FromSeconds(start));
            samples = new float[Math.Max(1, (int)((to - start) * hz)) * 2];
            for (int n; count < samples.Length && (n = source.Read(samples, count, samples.Length - count)) > 0;) count += n;
            var levels = Enumerable.Range(0, Math.Max(1, (int)((to - start) / 0.01))).Select(i => Level(start + i * 0.01)).OrderDescending().ToList();
            Loud = levels[levels.Count / 5];
        }

        public double Level(double time)
        {
            int from = Math.Max(0, (int)((time - Window / 2 - start) * hz) * 2), to = Math.Min(count, (int)((time + Window / 2 - start) * hz) * 2);
            double sum = 0;
            for (var i = from; i < to; i++) sum += samples[i] * samples[i];
            return to <= from ? -100 : 10 * Math.Log10(sum / (to - from) + 1e-10);
        }

        public bool Quiet(double time) => Level(time) < Loud - 18;

        public List<(double From, double To)> Islands(double from, double to)
        {
            var found = new List<(double From, double To)>();
            foreach (var t in Steps(from, to).Where(t => !Quiet(t)))
                if (found.Count > 0 && t - found[^1].To < 0.018) found[^1] = (found[^1].From, t);
                else found.Add((t, t));
            return found;
        }
    }
}
