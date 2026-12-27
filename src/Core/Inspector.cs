using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;
using FrameTime = YukkuriMovieMaker.Player.Video.FrameTime;

namespace YMM4AIChatEdit.Core;

public sealed record Issue(string Kind, int Frame, int Length, string Text);

sealed class Inspector(EditorHost host)
{
    public Task<List<Issue>> RunAsync(int from, int to, double quietSeconds, CancellationToken token) => EditorHost.OnUi(async () =>
    {
        var t = host.Timeline;
        var fps = t.VideoInfo.FPS;
        to = Math.Min(to, t.Length);
        var items = t.Items.Where(i => !i.IsHidden && i.Frame < to && i.Frame + i.Length > from && t.LayerSettings.Items.FirstOrDefault(s => s.Layer == i.Layer)?.IsHidden != true).ToList();
        var issues = new List<Issue>();
        issues.AddRange(MissingFiles(items));
        issues.AddRange(MissingFonts(items));
        issues.AddRange(await OutsideAsync(items, t.VideoInfo, token));
        issues.AddRange(Blank(items, from, to, fps));
        issues.AddRange(Flicker(items));
        issues.AddRange(Voices(items, fps));
        issues.AddRange(TooFast(items, fps));
        issues.AddRange(Quiet(items, from, to, fps, quietSeconds));
        return issues;
    });

    static IEnumerable<Issue> MissingFiles(List<IItem> items) => items.Where(i => i is not VoiceItem)
        .SelectMany(i => i.GetFiles().Select(f => (Item: i, File: f))).Where(x => !string.IsNullOrEmpty(x.File) && !File.Exists(x.File) && !Directory.Exists(x.File))
        .GroupBy(x => x.File).Select(g => new Issue("素材なし", g.Min(x => x.Item.Frame), 0, $"素材が見つかりません：{Path.GetFileName(g.Key)}（{g.Count()}か所）"));

    static IEnumerable<Issue> MissingFonts(List<IItem> items)
    {
        var installed = Fonts.SystemFontFamilies.SelectMany(f => f.FamilyNames.Values.Append(f.Source)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return items.Select(i => (Item: i, Font: i switch { TextItem x => x.Font, VoiceItem { JimakuVisibility: JimakuVisibility.Custom } v => v.Font, _ => null }))
            .Where(x => !string.IsNullOrEmpty(x.Font) && !installed.Contains(x.Font))
            .GroupBy(x => x.Font).Select(g => new Issue("フォントなし", g.Min(x => x.Item.Frame), 0, $"このPCに無いフォント：{g.Key}（{g.Count()}か所）"));
    }

    async Task<List<Issue>> OutsideAsync(List<IItem> items, VideoInfo video, CancellationToken token)
    {
        var issues = new List<Issue>();
        var info = host.RequireInfo();
        var scene = info.Scenes.AllScenes.First(s => s.ID == info.Timeline.ID);
        var clock = Stopwatch.StartNew();
        using var devices = new GraphicsDevices();
        using var context = devices.CreateContext();
        var texts = items.Where(i => i is TextItem || i is VoiceItem { JimakuVisibility: not JimakuVisibility.Hidden } v && (v.JimakuVisibility != JimakuVisibility.UseCharacterSetting || v.Character?.IsJimakuVisible == true)).ToList();
        foreach (var (item, n) in texts.Select((x, i) => (x, i)))
        {
            token.ThrowIfCancellationRequested();
            if (clock.Elapsed.TotalSeconds > 20) { issues.Add(new Issue("未確認", item.Frame, 0, $"時間がかかるため、はみ出しの確認は最初の{n}個までで止めました")); break; }
            if (n % 10 == 9) await Dispatcher.Yield(DispatcherPriority.Background);
            var text = item as TextItem ?? new TextItem((VoiceItem)item);
            var middle = item.Length / 2;
            double Value(Animation a) => a.GetValue(middle, Math.Max(1, item.Length), video.FPS);
            if (Value(text.Opacity) <= 1) continue;
            float left, top, right, bottom;
            try
            {
                using var source = text.CreateVideoSource(context, scene);
                var position = new FrameTime(item.Frame + middle, video.FPS);
                source.Update(new TimelineItemSourceDescription(new TimelineSourceDescription(new System.Drawing.Size(video.Width, video.Height), position, new FrameTime(host.Timeline.Length, video.FPS), video.FPS, TimelineSourceUsage.Exporting, scene.ID, info.Scenes.AllScenes), middle, item.Length, item.Layer));
                var bounds = source.Outputs.Where(o => o.Output is not null).Select(o => (B: context.DeviceContext.GetImageLocalBounds(o.Output), O: o.DrawingOffset)).Where(x => x.B.Right > x.B.Left).ToList();
                if (bounds.Count == 0) continue;
                (left, top) = (bounds.Min(x => x.B.Left + x.O.X), bounds.Min(x => x.B.Top + x.O.Y));
                (right, bottom) = (bounds.Max(x => x.B.Right + x.O.X), bounds.Max(x => x.B.Bottom + x.O.Y));
            }
            catch (Exception e) when (e is not OperationCanceledException) { continue; }
            double zoom = Value(text.Zoom) / 100, x = Value(text.X), y = Value(text.Y), halfW = video.Width / 2.0, halfH = video.Height / 2.0;
            var over = new[] { ("左", -halfW - (x + left * zoom)), ("右", x + right * zoom - halfW), ("上", -halfH - (y + top * zoom)), ("下", y + bottom * zoom - halfH) }
                .Where(s => s.Item2 > Math.Max(8, video.Width * 0.01)).ToList();
            if (over.Count == 0 || (bottom - top) * zoom > video.Height * 0.45 || Value(text.Opacity) < 40) continue;
            issues.Add(new Issue("はみ出し", item.Frame, item.Length, $"「{Short(text.Text)}」が{string.Join("と", over.Select(s => $"{s.Item1}に約{s.Item2:0}px"))}はみ出しています"));
        }
        return issues;
    }

    static string Short(string s) => (s = s.ReplaceLineEndings(" ")).Length > 16 ? s[..16] + "…" : s;

    static IEnumerable<Issue> Blank(List<IItem> items, int from, int to, int fps) =>
        Gaps(items.Where(i => i is VideoItem or ImageItem or ShapeItem or SceneItem or TachieItem or TextItem).Select(i => (i.Frame, i.Frame + i.Length)), from, to)
            .Where(g => g.To - g.From >= 2).Select(g => new Issue("真っ黒", g.From, g.To - g.From, $"何も映らない時間が{(double)(g.To - g.From) / fps:0.0#}秒あります"));

    static IEnumerable<Issue> Flicker(List<IItem> items) => items.Where(i => i is VideoItem or ImageItem or TachieItem).GroupBy(i => i.Layer)
        .SelectMany(g => g.OrderBy(i => i.Frame).Zip(g.OrderBy(i => i.Frame).Skip(1)))
        .Where(p => p.Second.Frame - (p.First.Frame + p.First.Length) is > 0 and <= 5)
        .Select(p => new Issue("ちらつき", p.First.Frame + p.First.Length, p.Second.Frame - p.First.Frame - p.First.Length, $"レイヤー{p.First.Layer}の映像の間に{p.Second.Frame - p.First.Frame - p.First.Length}フレームの隙間があり、一瞬ちらつきます"));

    static IEnumerable<Issue> Voices(List<IItem> items, int fps)
    {
        var voices = items.OfType<VoiceItem>().OrderBy(v => v.Frame).ToList();
        foreach (var (a, b) in voices.Zip(voices.Skip(1)))
        {
            var gap = b.Frame - (a.Frame + a.Length);
            if (gap < -fps / 5) yield return new Issue("声の重なり", b.Frame, -gap, $"「{Short(b.Serif)}」が前のセリフと{-(double)gap / fps:0.0}秒重なっています");
            else if (gap > fps * 4) yield return new Issue("長い間", a.Frame + a.Length, gap, $"「{Short(a.Serif)}」の後、{(double)gap / fps:0.0}秒セリフがありません");
        }
    }

    static IEnumerable<Issue> TooFast(List<IItem> items, int fps) => items.OfType<TextItem>()
        .Where(x => x.Text.Count(c => !char.IsWhiteSpace(c)) is >= 8 and var n && n / ((double)x.Length / fps) > 12)
        .Select(x => new Issue("読み切れない", x.Frame, x.Length, $"「{Short(x.Text)}」は{(double)x.Length / fps:0.0}秒しか出ず、読み切れない可能性があります"));

    static IEnumerable<Issue> Quiet(List<IItem> items, int from, int to, int fps, double seconds)
    {
        var busy = new List<(int, int)>();
        foreach (var i in items)
        {
            if (i is VoiceItem || i is AudioItem && i.Length > 10 * fps) continue;
            void Mark(int frame) => busy.Add((frame, frame + 1));
            Mark(i.Frame);
            if (i is AudioItem) continue;
            Mark(i.Frame + i.Length);
            foreach (var f in i.KeyFrames.Frames) Mark(i.Frame + f);
            if (i is VisualItem v && new[] { v.X, v.Y, v.Zoom, v.Rotation, v.Opacity }.Any(a => a.AnimationType != AnimationType.なし)) busy.Add((i.Frame, i.Frame + i.Length));
        }
        return Gaps(busy, from, to).Where(g => g.To - g.From > seconds * fps).OrderByDescending(g => g.To - g.From).Take(20).OrderBy(g => g.From)
            .Select(g => new Issue("地味", g.From, g.To - g.From, $"{(double)(g.To - g.From) / fps:0.0}秒間、演出が何も入っていません"));
    }

    static IEnumerable<(int From, int To)> Gaps(IEnumerable<(int From, int To)> covered, int from, int to)
    {
        var at = from;
        foreach (var (a, b) in covered.OrderBy(x => x.From))
        {
            if (a >= to) break;
            if (a > at) yield return (at, a);
            at = Math.Max(at, b);
        }
        if (at < to) yield return (at, to);
    }
}
