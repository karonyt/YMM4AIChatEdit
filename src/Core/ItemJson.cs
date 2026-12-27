using System.Collections.Immutable;
using System.IO;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project.Items;
using YukkuriMovieMaker.UndoRedo;
using YmmJson = YukkuriMovieMaker.Json.Json;

namespace YMM4AIChatEdit.Core;

static class ItemJson
{
    static readonly DefaultContractResolver Resolver = new();
    static readonly MethodInfo LoadMethod = typeof(YmmJson).GetMethods(BindingFlags.Public | BindingFlags.Static)
        .First(m => m.Name == "LoadFromText" && m.IsGenericMethodDefinition);
    static readonly Lazy<HashSet<string>> AllowedAssemblies = new(() =>
        PluginLoader.VideoEffects.Concat(PluginLoader.AudioEffects)
            .Concat(PluginLoader.Plugins.Select(p => p.GetType()))
            .Append(typeof(IItem)).Append(typeof(Animation))
            .Select(t => t.Assembly.GetName().Name!).ToHashSet());

    public static JObject ToJson<T>(T value) where T : class =>
        (JObject)((JArray)Parse(YmmJson.GetJsonText(new[] { value })))[0];

    public static JObject ToReadable(IItem item)
    {
        var json = ToJson(item);
        json.Remove("VoiceCache");
        json.Remove("LipSyncFrames");
        return json;
    }

    public static T FromJson<T>(JObject json) where T : class
    {
        ValidateTypes(json);
        return ((T[]?)Load(typeof(T[]), new JArray(json)))?.FirstOrDefault()
            ?? throw new EditException("JSONからアイテムを作れませんでした。$type を確認してください。");
    }

    public static T Build<T>(JObject spec) where T : class
    {
        var item = FromJson<T>(new JObject { ["$type"] = spec["$type"] ?? throw new EditException("$type がありません。item_template で確認してください。") });
        if (item is TachieItem or TachieFaceItem && string.IsNullOrEmpty((string?)spec["CharacterName"])) throw new EditException("CharacterName を指定してください。キャラは get_state で確認できます。");
        Patch(item, spec);
        return item;
    }

    static JToken Expand(JToken value) => value switch
    {
        JObject o when o.ContainsKey("$type") => ToJson(Build<object>(o)),
        JArray a => new JArray(a.Select(Expand)),
        _ => value,
    };

    public static JToken Parse(string text)
    {
        using var reader = new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None };
        return JToken.ReadFrom(reader);
    }

    static object? Load(Type type, JToken json)
    {
        try { return LoadMethod.MakeGenericMethod(type).Invoke(null, [json.ToString(Formatting.None)]); }
        catch (TargetInvocationException e) when (e.InnerException is { } inner) { throw new EditException("値を読み取れません: " + inner.Message); }
    }

    static void ValidateTypes(JToken json)
    {
        foreach (var p in ((JContainer)json).DescendantsAndSelf().OfType<JProperty>().Where(p => p.Name == "$type"))
        {
            var parts = p.Value.ToString().Split(',');
            if (parts.Length < 2 || p.Value.ToString().Contains('[') || !AllowedAssemblies.Value.Contains(parts[1].Trim()))
                throw new EditException($"使えない型です: {p.Value}");
        }
    }

    public static void Patch(object target, JObject patch)
    {
        ValidateTypes(patch);
        var contract = Resolver.ResolveContract(target.GetType()) as JsonObjectContract
            ?? throw new EditException($"{target.GetType().Name} は項目ごとの変更に対応していません。");
        var textChanged = false;
        foreach (var entry in patch.Properties().OrderBy(p => p.Name switch { "CharacterName" => -1, "Length" => 0, "KeyFrames" => 1, "Decorations" => 3, _ => 2 }))
        {
            if (entry.Name == "$type") continue;
            if (entry.Name == "CharacterName" && SetCharacter(target, entry.Value.ToString())) continue;
            textChanged |= entry.Name is "Text" or "Serif" or "Decorations";
            var prop = contract.Properties.FirstOrDefault(x => x.PropertyName == entry.Name)
                ?? contract.Properties.FirstOrDefault(x => x.UnderlyingName == entry.Name)
                ?? throw new EditException($"{target.GetType().Name} に {entry.Name} はありません。使える項目: {string.Join(", ", contract.Properties.Select(x => x.PropertyName))}");
            if (entry.Name == "FilePath" && (string?)entry.Value is { Length: > 0 } file)
            {
                if (!File.Exists(file)) throw new EditException($"素材ファイルが見つかりません: {file}");
                entry.Value = Path.GetFullPath(file);
            }
            var current = prop.Readable ? prop.ValueProvider!.GetValue(target) : null;
            switch (current)
            {
                case Animation animation:
                    PatchAnimation(animation, entry.Value);
                    break;
                case KeyFrames frames:
                    PatchKeyFrames(frames, entry.Value);
                    break;
                case UndoRedoable child when entry.Value is JObject o && (!o.ContainsKey("$type") || SameType(child, o)):
                    Patch(child, o);
                    break;
                default:
                    if (!prop.Writable) throw new EditException($"{entry.Name} は変更できません。");
                    prop.ValueProvider!.SetValue(target, Load(prop.PropertyType!, Expand(entry.Value)));
                    break;
            }
        }
        if (!textChanged) return;
        if (target is TextItem t) t.Decorations = Complete(t.Decorations, t.Text, t.Bold, t.Italic);
        if (target is VoiceItem v) v.Decorations = Complete(v.Decorations, v.Serif, v.Bold, v.Italic);
    }

    internal static ImmutableList<TextDecoration> Complete(ImmutableList<TextDecoration> given, string text, bool bold, bool italic)
    {
        if (given.IsEmpty) return given;
        var length = (text ?? "").Length;
        var result = ImmutableList.CreateBuilder<TextDecoration>();
        var at = 0;
        void Plain(int to)
        {
            if (to > at) result.Add((TextDecoration)Load(typeof(TextDecoration), new JObject { ["Start"] = at, ["Length"] = to - at, ["Scale"] = 1.0, ["IsBold"] = bold, ["IsItalic"] = italic })!);
            at = Math.Max(at, to);
        }
        foreach (var d in given.OrderBy(d => d.Start))
        {
            int from = Math.Clamp(d.Start, at, length), to = Math.Clamp(d.Start + d.Length, from, length);
            if (to == from) continue;
            Plain(from);
            result.Add(d with { Start = from, Length = to - from, Scale = d.Scale > 0 ? d.Scale : 1 });
            at = to;
        }
        Plain(length);
        return result.ToImmutable();
    }

    static bool SetCharacter(object target, string name)
    {
        switch (target)
        {
            case TachieItem t: t.Character = Voices.Find(name); return true;
            case TachieFaceItem f: f.Character = Voices.Find(name); return true;
            case VoiceItem v: v.Character = Voices.Find(name); return true;
            default: return false;
        }
    }

    static bool SameType(object current, JObject json) => ((string)json["$type"]!).Split(',')[0].Trim() == current.GetType().FullName;

    static void PatchAnimation(Animation animation, JToken value)
    {
        if (value.Type is JTokenType.Integer or JTokenType.Float)
        {
            animation.AnimationType = AnimationType.なし;
            animation.SetFirstValue(value.Value<double>());
            return;
        }
        if (value is not JObject patch) throw new EditException("アニメーションは数値か {Values, AnimationType, Span} で指定してください。");
        var json = (JObject)Parse(YmmJson.GetJsonText(animation));
        json.Merge(patch, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
        if (json["Values"] is JArray values)
            json["Values"] = new JArray(values.Select(v => v is JObject ? v : new JObject { ["Value"] = v }));
        animation.CopyFrom((Animation)Load(typeof(Animation), json)!);
    }

    static void PatchKeyFrames(KeyFrames frames, JToken value)
    {
        var list = (value as JArray ?? value["Frames"] as JArray)?.Select(x => x.Value<int>()).Distinct().Order().ToList()
            ?? throw new EditException("KeyFrames はアイテム先頭からのフレーム番号の配列で指定してください。");
        frames.Clear();
        foreach (var f in list) frames.Insert(f);
    }
}
