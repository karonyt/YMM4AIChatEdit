using Newtonsoft.Json.Linq;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4AIChatEdit.Core;

static class AudioLevels
{
    public const int PerSecond = 100;

    public static float[] Measure(Func<float[], int, int, int> read, int hz, double seconds, CancellationToken token)
    {
        var buffer = new float[Math.Max(2, hz / PerSecond * 2)];
        var result = new List<float>((int)(seconds * PerSecond) + 1);
        while (result.Count < seconds * PerSecond)
        {
            token.ThrowIfCancellationRequested();
            var count = read(buffer, 0, buffer.Length);
            if (count <= 0) break;
            double sum = 0;
            for (var i = 0; i < count; i++) sum += buffer[i] * buffer[i];
            result.Add((float)(10 * Math.Log10(sum / count + 1e-10)));
        }
        return [.. result];
    }

    public static IAudioFileSource? Open(string path, int track = 0)
    {
        try { return AudioFileSourceFactory.Create(path, track); }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    public static JObject? Summarize(string path, double from, double? to, CancellationToken token)
    {
        using var source = Open(path);
        if (source is null || source.Duration <= TimeSpan.Zero) return null;
        var end = Math.Min(to ?? from + 1800, source.Duration.TotalSeconds);
        if (from > 0) source.Seek(TimeSpan.FromSeconds(from));
        var levels = Measure(source.Read, source.Hz, end - from, token);
        if (levels.Length == 0 || levels.Max() < -80) return null;
        double Sec(int i) => Math.Round(from + (double)i / PerSecond, 2);

        var peak = Array.IndexOf(levels, levels.Max());
        var step = Math.Max(1, (levels.Length + 59) / 60);
        const int block = PerSecond / 2;
        var blocks = levels.Chunk(block).Select((x, i) => (Index: i * block, Db: x.Average())).OrderByDescending(x => x.Db);
        var loud = new List<(int Index, float Db)>();
        foreach (var b in blocks)
        {
            if (loud.Count == 8) break;
            if (loud.All(x => Math.Abs(x.Index - b.Index) >= 3 * PerSecond)) loud.Add(b);
        }
        return new JObject
        {
            ["duration"] = Math.Round(source.Duration.TotalSeconds, 2), ["analyzed"] = new JArray(Math.Round(from, 2), Math.Round(end, 2)),
            ["firstSound"] = Sec(Math.Max(0, Array.FindIndex(levels, l => l > levels[peak] - 35))),
            ["peak"] = new JObject { ["at"] = Sec(peak), ["db"] = Math.Round(levels[peak], 1) },
            ["loudMoments"] = new JArray(loud.OrderBy(x => x.Index).Select(x => Sec(x.Index))),
            ["curveStep"] = (double)step / PerSecond, ["curveDb"] = new JArray(levels.Chunk(step).Select(x => (int)Math.Round(x.Max()))),
        };
    }
}
