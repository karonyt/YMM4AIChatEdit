using Newtonsoft.Json.Linq;
using YukkuriMovieMaker.Plugin;

namespace YMM4AIChatEdit.Core;

static class EffectCatalog
{
    static IEnumerable<IEffectInfo> Video => PluginLoader.VideoEffects.Select(t => new VideoEffectFactory(t)).Where(f => !f.IsObsolete);
    static IEnumerable<IEffectInfo> Audio => PluginLoader.AudioEffects.Select(t => new AudioEffectFactory(t)).Where(f => !f.IsObsolete);

    public static JArray List(string? kind, string? search) => new(
        (kind == "audio" ? Audio : kind == "video" ? Video : Video.Concat(Audio))
        .Select(f => f switch
        {
            VideoEffectFactory v => (Kind: "video", Type: v.EffectType.Name, v.Name, v.Categories),
            AudioEffectFactory a => (Kind: "audio", Type: a.EffectType.Name, a.Name, a.Categories),
            _ => default,
        })
        .Where(x => x.Type is not null && (search is null || $"{x.Type} {x.Name} {string.Join(' ', x.Categories)}".Contains(search, StringComparison.OrdinalIgnoreCase)))
        .Select(x => new JObject { ["kind"] = x.Kind, ["type"] = x.Type, ["name"] = x.Name, ["categories"] = new JArray(x.Categories) }));

    public static JObject Describe(string type) => ItemJson.ToJson(New(type));

    public static T Create<T>(JObject spec) where T : class
    {
        var effect = New((string?)spec["type"] ?? throw new EditException("エフェクトの type がありません。")) as T
            ?? throw new EditException($"{spec["type"]} はこの場所には使えません（映像用と音声用を確認してください）。");
        if (spec["set"] is JObject set) ItemJson.Patch(effect, set);
        return effect;
    }

    static object New(string type)
    {
        if (PluginLoader.VideoEffects.FirstOrDefault(t => t.Name == type) is { } v) return new VideoEffectFactory(v).Create();
        if (PluginLoader.AudioEffects.FirstOrDefault(t => t.Name == type) is { } a) return new AudioEffectFactory(a).Create();
        throw new EditException($"{type} というエフェクトはありません。list_effects で確認してください。");
    }
}
