using Newtonsoft.Json.Linq;
using YukkuriMovieMaker.Player.Audio;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;
using YukkuriMovieMaker.Settings;

namespace YMM4AIChatEdit.Core;

sealed class AudioTools(EditorHost host, EditEngine engine, Func<CancellationToken> cancel)
{
    const int WindowsPerSecond = AudioLevels.PerSecond;

    async Task<(IItem Item, int Fps, float[] Levels)> MeasureAsync(string id)
    {
        var (item, fps, seconds, source) = await EditorHost.OnUi(() =>
        {
            var info = host.RequireInfo();
            var item = host.Find(id);
            var scene = info.Scenes.AllScenes.First(s => s.ID == info.Timeline.ID);
            AudioStreamBase? source = item switch
            {
                VideoItem v => v.CreateAudioSource(scene),
                AudioItem a => a.CreateAudioSource(scene),
                VoiceItem v => v.CreateAudioSource(scene),
                _ => throw new EditException("音のあるアイテム（動画・音声・ボイス）を指定してください。"),
            };
            return Task.FromResult((item, scene.FPS, (double)item.Length / scene.FPS, source));
        });
        if (source is null) throw new EditException("音声を読み込めませんでした。素材ファイルがあるか確認してください。");
        var token = cancel();
        var levels = await Task.Run(() =>
        {
            using (source)
            {
                source.Seek(TimeSpan.Zero);
                return AudioLevels.Measure(source.Read, source.Hz, seconds, token);
            }
        }, token);
        if (levels.Length == 0) throw new EditException("音声を読み込めませんでした。素材ファイルがあるか確認してください。");
        return (item, fps, levels);
    }

    public async Task<JObject> FindSilenceAsync(JObject a)
    {
        var (item, fps, levels) = await MeasureAsync((string)a["id"]!);
        var sorted = levels.Order().ToArray();
        float floor = sorted[sorted.Length / 10], loud = sorted[sorted.Length * 95 / 100];
        var threshold = (float?)a["thresholdDb"] ?? Math.Clamp(floor + (loud - floor) * 0.3f, -60f, -25f);
        var minimum = (int)(((double?)a["minSeconds"] ?? 0.5) * WindowsPerSecond);
        var pad = (int)(((double?)a["padSeconds"] ?? 0.1) * WindowsPerSecond);
        var found = new JArray();
        double total = 0;
        for (int i = 0, start = -1; i <= levels.Length; i++)
        {
            var quiet = i < levels.Length && levels[i] < threshold;
            if (quiet && start < 0) start = i;
            if (quiet || start < 0) continue;
            if (i - start >= minimum)
            {
                int from = start == 0 ? 0 : start + pad, to = i == levels.Length ? i : i - pad;
                int f0 = item.Frame + from * fps / WindowsPerSecond, f1 = Math.Min(item.Frame + item.Length, item.Frame + to * fps / WindowsPerSecond);
                if (f1 > f0) { found.Add(new JObject { ["from"] = f0, ["to"] = f1 }); total += (double)(f1 - f0) / fps; }
            }
            start = -1;
        }
        return new JObject { ["thresholdDb"] = Math.Round(threshold, 1), ["quietDb"] = Math.Round(floor, 1), ["loudDb"] = Math.Round(loud, 1), ["count"] = found.Count, ["totalSeconds"] = Math.Round(total, 2), ["ranges"] = found };
    }

    sealed record CutPlan(List<(int From, int To)> Ranges, HashSet<int>? Layers, bool CloseGap, WorkRange? Allowed)
    {
        public bool InScope(IItem i) => (Layers is null || Layers.Contains(i.Layer)) && Allowed?.LayerOk(i.Layer) != false;
    }

    CutPlan Plan(JObject a)
    {
        var timeline = host.Timeline;
        var plan = new CutPlan(Merge(((JArray)a["ranges"]!).Select(r => ((int)r["from"]!, (int)r["to"]!))),
            (a["layers"] as JArray)?.Select(x => (int)x).ToHashSet(), (bool?)a["closeGap"] ?? true, host.Range);
        var ranges = plan.Ranges;
        if (ranges.Count == 0) throw new EditException("切る区間がありません。");
        if (host.Range is { } w)
        {
            if (plan.CloseGap && !w.IsWholeTime) throw new EditException("範囲指定中に詰めると、範囲の外まで動いてしまいます。closeGap を false にするか、範囲指定を外してもらってください。");
            if (ranges.Any(r => r.From < w.StartFrame || r.To > w.EndFrame)) throw new EditException("指定範囲の外は切れません。");
        }
        var first = ranges[0].From;
        if (timeline.Items.FirstOrDefault(i => i.IsLocked && plan.InScope(i) && i.Frame + i.Length > first
            && (plan.CloseGap || ranges.Any(r => i.Frame < r.To && i.Frame + i.Length > r.From))) is { } locked)
            throw new EditException($"レイヤー{locked.Layer}にロックされたアイテムがあるため切れません。ロックを外すか、layers で対象を絞ってください。");
        return plan;
    }

    public Task<(int Count, double Seconds, string Places)> DescribeCutAsync(JObject a) => EditorHost.OnUi(() =>
    {
        var ranges = Plan(a).Ranges;
        double fps = host.Timeline.VideoInfo.FPS;
        string At(int frame) => TimeSpan.FromSeconds(frame / fps).ToString(@"m\:ss\.f");
        var spoken = ((JArray)a["ranges"]!).Where(r => !string.IsNullOrWhiteSpace((string?)r["text"])).OrderBy(r => (int)r["from"]!).ToList();
        if (spoken.Count > 0)
            return Task.FromResult((ranges.Count, ranges.Sum(r => r.To - r.From) / fps, "\n" + string.Join("\n", spoken.Take(60).Select(r => $"{At((int)r["from"]!)}　{(string)r["text"]!}")) + (spoken.Count > 60 ? $"\nほか{spoken.Count - 60}件" : "")));
        var places = string.Join("、", ranges.Take(12).Select(r => At(r.From))) + (ranges.Count > 12 ? " ほか" : "");
        return Task.FromResult((ranges.Count, ranges.Sum(r => r.To - r.From) / fps, places));
    });

    public Task<JObject> CutAsync(JObject a) => engine.TransactAsync(() =>
    {
        var timeline = host.Timeline;
        var plan = Plan(a);
        var (ranges, closeGap) = (plan.Ranges, plan.CloseGap);
        var removed = 0;
        foreach (var (from, to) in Enumerable.Reverse(ranges))
        {
            foreach (var edge in new[] { to, from })
            {
                var crossing = timeline.Items.Where(i => plan.InScope(i) && i.Frame < edge && i.Frame + i.Length > edge).ToList();
                if (crossing.Count > 0) _ = timeline.SplitItems(crossing, edge, ItemSplitSelectionMode.None).ToList();
            }
            var inside = timeline.Items.Where(i => plan.InScope(i) && i.Frame >= from && i.Frame + i.Length <= to).ToList();
            timeline.DeleteItems(inside);
            removed += inside.Count;
            if (!closeGap) continue;
            foreach (var i in timeline.Items.Where(i => plan.InScope(i) && i.Frame >= to).OrderBy(i => i.Frame).ToList()) i.Frame -= to - from;
        }
        return Task.FromResult(new JObject { ["cuts"] = ranges.Count, ["removedItems"] = removed, ["removedSeconds"] = Math.Round((double)ranges.Sum(r => r.To - r.From) / timeline.VideoInfo.FPS, 2) });
    });

    static List<(int From, int To)> Merge(IEnumerable<(int From, int To)> ranges)
    {
        var result = new List<(int From, int To)>();
        foreach (var r in ranges.Where(r => r.To > r.From).OrderBy(r => r.From))
        {
            if (result.Count > 0 && r.From <= result[^1].To) result[^1] = (result[^1].From, Math.Max(result[^1].To, r.To));
            else result.Add(r);
        }
        return result;
    }
}
