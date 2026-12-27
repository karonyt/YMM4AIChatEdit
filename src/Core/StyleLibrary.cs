using System.IO;
using System.Windows.Media;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace YMM4AIChatEdit.Core;

public sealed class SavedStyle
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public DateTime Created { get; set; } = DateTime.Now;
    public int Fps { get; set; }
    public int Length { get; set; }
    public JArray Items { get; set; } = [];
    public Dictionary<int, (string Label, string Color)> Layers { get; set; } = [];

    [JsonIgnore] public string? Thumbnail { get; set; }
    [JsonIgnore] public string Summary => $"{Items.Count}アイテム・{(double)Length / Math.Max(1, Fps):0.0}秒";
}

public sealed class StyleLibrary(EditorHost host)
{
    static readonly (string Text, string Voice)[] Look = [("Font", "Font"), ("FontSize", "FontSize"), ("LineHeight2", "LineHeight2"), ("LetterSpacing2", "LetterSpacing2"), ("FontColor", "FontColor"),
        ("Style", "Style"), ("StyleColor", "StyleColor"), ("Bold", "Bold"), ("Italic", "Italic"), ("VideoEffects", "JimakuVideoEffects")];
    static readonly (string Text, string Voice)[] Position = [("BasePoint", "BasePoint"), ("X", "JimakuX"), ("Y", "JimakuY"), ("Zoom", "JimakuZoom"), ("Rotation", "JimakuRotation")];

    static string Root => AppFolder.Sub("styles");

    public List<SavedStyle> List()
    {
        var styles = new List<SavedStyle>();
        foreach (var file in Directory.EnumerateFiles(Root, "style.json", SearchOption.AllDirectories))
        {
            try
            {
                if (JsonConvert.DeserializeObject<SavedStyle>(File.ReadAllText(file), new JsonSerializerSettings { DateParseHandling = DateParseHandling.None }) is not { } s) continue;
                var picture = Path.Combine(Path.GetDirectoryName(file)!, "thumb.jpg");
                s.Thumbnail = File.Exists(picture) ? picture : null;
                styles.Add(s);
            }
            catch (Exception e) when (e is JsonException or IOException) { }
        }
        return [.. styles.OrderByDescending(s => s.Created)];
    }

    public SavedStyle Find(string key)
    {
        var all = List();
        return all.FirstOrDefault(s => s.Id == key) ?? all.FirstOrDefault(s => s.Name == key)
            ?? throw new EditException($"「{key}」という保存した演出はありません。あるもの: {(all.Count == 0 ? "なし" : string.Join("、", all.Select(s => s.Name)))}");
    }

    public void Delete(string id)
    {
        if (Guid.TryParse(id, out _) && Directory.Exists(Path.Combine(Root, id))) Directory.Delete(Path.Combine(Root, id), true);
    }

    public SavedStyle Save(string name, string description, IReadOnlyList<IItem> items)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new EditException("名前を付けてください。");
        if (items.Count == 0) throw new EditException("保存するアイテムを選んでください。");
        var timeline = host.Timeline;
        int frame = items.Min(i => i.Frame), layer = items.Min(i => i.Layer), end = items.Max(i => i.Frame + i.Length);
        var style = new SavedStyle { Name = name.Trim(), Description = description.Trim(), Fps = timeline.VideoInfo.FPS, Length = end - frame };
        foreach (var item in items.OrderBy(i => i.Layer).ThenBy(i => i.Frame))
        {
            var json = ItemJson.ToJson(item);
            json["Frame"] = item.Frame - frame;
            json["Layer"] = item.Layer - layer;
            foreach (var p in new[] { "VoiceCache", "LipSyncFrames" }) json.Remove(p);
            style.Items.Add(json);
        }
        foreach (var s in timeline.LayerSettings.Items.Where(s => items.Any(i => i.Layer == s.Layer) && !string.IsNullOrEmpty(s.Label)))
            style.Layers[s.Layer - layer] = (s.Label, s.Color.ToString());
        var folder = AppFolder.Sub("styles", style.Id);
        AppFolder.WriteText(Path.Combine(folder, "style.json"), JsonConvert.SerializeObject(style, Formatting.Indented));
        try { File.WriteAllBytes(Path.Combine(folder, "thumb.jpg"), PreviewRenderer.Render(host, [frame + (end - frame) * 2 / 5], 320)[0]); }
        catch (Exception e) when (e is EditException or IOException or InvalidOperationException) { }
        return style;
    }

    internal JObject Place(SavedStyle style, int frame, int? layer, JObject texts)
    {
        var timeline = host.Timeline;
        var scale = (double)timeline.VideoInfo.FPS / Math.Max(1, style.Fps);
        var items = style.Items.OfType<JObject>().Where(j => !((string)j["$type"]!).Contains(".VoiceItem,")).Select(j => ItemJson.FromJson<IItem>(Scaled(j, scale))).ToList();
        if (items.Count == 0) throw new EditException("これは字幕の見た目だけの保存です。apply_look で文字に当ててください。");
        var bottom = layer ?? FreeLayer(frame, (int)Math.Ceiling(style.Length * scale), items.Max(i => i.Layer));
        var groups = new Dictionary<int, int>();
        var nextGroup = timeline.Items.Select(i => i.Group).DefaultIfEmpty().Max() + 1;
        var unused = texts.Properties().Select(p => p.Name).ToHashSet();
        foreach (var item in items)
        {
            item.Frame += frame;
            item.Layer += bottom;
            if (item.Group != 0) item.Group = groups.TryGetValue(item.Group, out var g) ? g : groups[item.Group] = nextGroup++;
            if (item is not TextItem text) continue;
            foreach (var p in texts.Properties().Where(p => p.Name.Length > 0 && text.Text.Contains(p.Name)).ToList())
            {
                text.Text = text.Text.Replace(p.Name, (string?)p.Value ?? "");
                if (((string?)p.Value ?? "").Length != p.Name.Length) text.Decorations = [];
                unused.Remove(p.Name);
            }
        }
        if (host.Range is { } r && items.Any(i => !r.Contains(i))) throw new EditException("指定範囲に収まりません。");
        foreach (var item in items)
            if (!timeline.TryAddItems([item], item.Frame, item.Layer, false)) throw new EditException($"レイヤー{item.Layer}に空きがありません。layer を省略すると空いている所を自動で選びます。");
        foreach (var (step, (label, color)) in style.Layers)
        {
            var n = bottom + step;
            if (timeline.LayerSettings.Items.FirstOrDefault(s => s.Layer == n) is { } old && !string.IsNullOrEmpty(old.Label)) continue;
            timeline.LayerSettings.Items = timeline.LayerSettings.Items.RemoveAll(s => s.Layer == n).Add(new LayerSetting(n) { Label = label, Color = (Color)ColorConverter.ConvertFromString(color) });
        }
        return new JObject
        {
            ["items"] = new JArray(items.Select(i => ItemQuery.Summary(host, i))), ["layer"] = bottom,
            ["unusedTexts"] = new JArray(unused),
            ["missingFiles"] = new JArray(items.OfType<IFileItem>().SelectMany(i => i.GetFiles()).Where(f => !string.IsNullOrEmpty(f) && !File.Exists(f)).Distinct()),
        };
    }

    static JObject Scaled(JObject saved, double scale)
    {
        var json = (JObject)saved.DeepClone();
        if (scale == 1) return json;
        JToken Fit(JToken t, int min) => Math.Max(min, (int)Math.Round((int)t * scale));
        json["Frame"] = Fit(json["Frame"]!, 0);
        json["Length"] = Fit(json["Length"]!, 1);
        if (json["KeyFrames"]?["Frames"] is JArray frames) json["KeyFrames"]!["Frames"] = new JArray(frames.Select(f => Fit(f, 0)));
        return json;
    }

    int FreeLayer(int frame, int length, int height)
    {
        var busy = host.Timeline.Items.Where(i => i.Frame < frame + length && i.Frame + i.Length > frame).Select(i => i.Layer).ToHashSet();
        var reserved = host.Timeline.LayerSettings.Items.Where(s => s.IsHidden || !string.IsNullOrEmpty(s.Label)).Select(s => s.Layer).ToHashSet();
        var bottom = Math.Max(busy.DefaultIfEmpty(-1).Max() + 1, 10);
        while (Enumerable.Range(bottom, height + 1).Any(reserved.Contains)) bottom++;
        return bottom;
    }

    internal static void ApplyLook(SavedStyle style, IItem target, bool position)
    {
        var source = style.Items.OfType<JObject>().FirstOrDefault(j => (string)j["$type"]! is var t && (t.Contains(".TextItem,") || t.Contains(".VoiceItem,")))
            ?? throw new EditException($"「{style.Name}」には文字がありません。");
        if (target is not (TextItem or VoiceItem)) throw new EditException("文字の見た目は、テキストかボイスにだけ当てられます。");
        var fromVoice = ((string)source["$type"]!).Contains(".VoiceItem,");
        var patch = new JObject();
        foreach (var (text, voice) in position ? [.. Look, .. Position] : Look)
            if (source[fromVoice ? voice : text] is { } value) patch[target is VoiceItem ? voice : text] = value.DeepClone();
        if (target is VoiceItem) patch["JimakuVisibility"] = nameof(JimakuVisibility.Custom);
        ItemJson.Patch(target, patch);
    }
}
