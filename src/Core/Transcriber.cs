using System.IO;
using Newtonsoft.Json.Linq;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Project.Items;

namespace YMM4AIChatEdit.Core;

sealed class Transcriber(EditorHost host, MediaLibrary library, SpeechReader reader)
{
    sealed record Clip(string? Id, string Path, int Track, int Frame, int Length, double Offset, double Rate, int Fps);

    public async Task<JObject> RunAsync(JObject a)
    {
        var language = (string?)a["language"] ?? "ja";
        var vocabulary = (string?)a["vocabulary"] ?? "";
        var limit = (int?)a["limit"] ?? 300;
        var skip = (int?)a["offset"] ?? 0;
        var lines = new JArray();
        var total = 0;
        if ((string?)a["path"] is { } given)
        {
            var path = await library.RequireAsync(given);
            var length = await Task.Run(() => { using var s = AudioLevels.Open(path); return s?.Duration.TotalSeconds; }) ?? throw new EditException("音声の入っていないファイルです。");
            foreach (var p in await reader.ReadAsync(path, 0, Math.Max(0, (double?)a["from"] ?? 0), Math.Min(length, (double?)a["to"] ?? length), language, vocabulary))
                if (total++ >= skip && lines.Count < limit) lines.Add(new JArray(Math.Round(p.From, 2), Math.Round(p.To, 2), p.Text));
            return new JObject { ["unit"] = "seconds", ["total"] = total, ["phrases"] = lines };
        }
        if (a["ids"] is not JArray ids || ids.Count == 0) throw new EditException("ids（タイムラインの動画・音声）か path を指定してください。");
        foreach (var clip in await EditorHost.OnUi(() => Task.FromResult(ids.Select(x => ClipOf((string)x!)).OrderBy(c => c.Frame).ToList())))
        {
            var end = clip.Offset + (double)clip.Length / clip.Fps * clip.Rate;
            foreach (var p in await reader.ReadAsync(clip.Path, clip.Track, clip.Offset, end, language, vocabulary))
            {
                var heard = Math.Min(p.To, end) - Math.Max(p.From, clip.Offset);
                if (heard < 0.25 && heard < (p.To - p.From) * 0.5) continue;
                int Frame(double t) => clip.Frame + (int)Math.Round((Math.Clamp(t, clip.Offset, end) - clip.Offset) / clip.Rate * clip.Fps);
                if (total++ >= skip && lines.Count < limit) lines.Add(new JArray(Frame(p.From), Frame(p.To), p.Text));
            }
        }
        return new JObject { ["unit"] = "timeline frames", ["total"] = total, ["phrases"] = lines };
    }

    public async Task<JObject> FindWordsAsync(JObject a)
    {
        var language = (string?)a["language"] ?? "ja";
        var vocabulary = (string?)a["vocabulary"] ?? "";
        var words = ((JArray)a["words"]!).Select(w => ((string)w!).Trim()).Where(w => w.Length > 0).Distinct().OrderByDescending(w => w.Length).ToList();
        if (words.Count == 0) throw new EditException("words に探す言葉を指定してください。");
        var clips = await EditorHost.OnUi(() => Task.FromResult(((JArray)a["ids"]!).Select(x => ClipOf((string)x!)).OrderBy(c => c.Frame).ToList()));
        var found = new JArray();
        foreach (var clip in clips)
        {
            var end = clip.Offset + (double)clip.Length / clip.Fps * clip.Rate;
            var phrases = await reader.ReadAsync(clip.Path, clip.Track, clip.Offset, end, language, vocabulary);
            foreach (var hit in await Task.Run(() => Locate(clip, phrases, words)))
            {
                int Frame(double t) => clip.Frame + (int)Math.Round((Math.Clamp(t, clip.Offset, end) - clip.Offset) / clip.Rate * clip.Fps);
                int from = Frame(hit.From), to = Frame(hit.To);
                if (to - from < 2) continue;
                found.Add(new JObject { ["from"] = from, ["to"] = to, ["text"] = hit.Word, ["context"] = hit.Context, ["clean"] = hit.Clean });
            }
        }
        return new JObject { ["count"] = found.Count, ["found"] = found };
    }

    static List<(double From, double To, string Word, string Context, bool Clean)> Locate(Clip clip, List<Phrase> phrases, List<string> words)
    {
        var result = new List<(double, double, string, string, bool)>();
        using var source = AudioLevels.Open(clip.Path, clip.Track) ?? throw new EditException("音声を読み込めませんでした。");
        foreach (var p in phrases.Where(p => p.Times.Length == p.Text.Length + 1))
            for (var i = 0; i < p.Text.Length;)
            {
                if (words.FirstOrDefault(w => string.CompareOrdinal(p.Text, i, w, 0, w.Length) == 0) is not { } word) { i++; continue; }
                var next = i + word.Length;
                var from = i == 0 ? (p.From, 40.0) : CutPoint.Find(source, p.Times[i]);
                var to = next >= p.Text.TrimEnd('、', '。').Length ? (p.To, 40.0) : CutPoint.Find(source, p.Times[next]);
                if (next < p.Text.Length && word.LastIndexOf('っ') is > 0 and var stop && stop < word.Length - 1) to = CutPoint.PastStop(source, from.Item1, to);
                var context = p.Text[Math.Max(0, i - 8)..i] + "【" + word + "】" + p.Text[next..Math.Min(p.Text.Length, next + 8)];
                if (to.Item1 - from.Item1 > 0.06) result.Add((from.Item1, to.Item1, word, context, Math.Min(from.Item2, to.Item2) >= 10));
                i = next;
            }
        return result;
    }

    Clip ClipOf(string id)
    {
        var item = host.Find(id);
        var (path, track, offset, rate) = item switch
        {
            VideoItem v => (v.FilePath, v.AudioTrackIndex, v.ContentOffset, v.PlaybackRate2),
            AudioItem s => (s.FilePath, s.AudioTrackIndex, s.ContentOffset, s.PlaybackRate2),
            VoiceItem => throw new EditException("ボイスのセリフは query_items の text でわかります。文字起こしは録音した声（動画・音声アイテム）に使ってください。"),
            _ => throw new EditException("動画か音声のアイテムを指定してください。"),
        };
        if (!File.Exists(path)) throw new EditException($"素材ファイルが見つかりません: {path}");
        if (rate.AnimationType != AnimationType.なし) throw new EditException("再生速度が途中で変わるアイテムの文字起こしには対応していません。");
        var speed = rate.GetValue(0, Math.Max(1, item.Length), host.Timeline.VideoInfo.FPS) / 100;
        if (speed <= 0) throw new EditException("再生速度が0以下のアイテムは文字起こしできません。");
        return new Clip(id, path, track, item.Frame, item.Length, offset.TotalSeconds, speed, host.Timeline.VideoInfo.FPS);
    }
}
