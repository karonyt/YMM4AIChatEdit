using Newtonsoft.Json.Linq;
using YukkuriMovieMaker.Project.Items;

namespace YMM4AIChatEdit.Core;

static class ItemQuery
{
    static readonly string[] Keys = ["type", "character", "layer", "minLayer", "maxLayer", "from", "to", "text", "remark", "selected"];

    public static IEnumerable<IItem> Filter(EditorHost host, JObject where)
    {
        if (where.Properties().FirstOrDefault(p => !Keys.Contains(p.Name)) is { } unknown)
            throw new EditException($"where に {unknown.Name} は使えません。使える条件: {string.Join(", ", Keys)}");
        var timeline = host.Timeline;
        IEnumerable<IItem> items = timeline.Items;
        if ((string?)where["type"] is { } type) items = items.Where(i => i.GetType().Name == type);
        if ((string?)where["character"] is { } name) items = items.Where(i => CharacterOf(i) == name);
        if ((int?)where["layer"] is { } layer) items = items.Where(i => i.Layer == layer);
        if ((int?)where["minLayer"] is { } min) items = items.Where(i => i.Layer >= min);
        if ((int?)where["maxLayer"] is { } max) items = items.Where(i => i.Layer <= max);
        if ((int?)where["from"] is { } from) items = items.Where(i => i.Frame + i.Length > from);
        if ((int?)where["to"] is { } to) items = items.Where(i => i.Frame < to);
        if ((string?)where["text"] is { } text) items = items.Where(i => TextOf(i)?.Contains(text, StringComparison.OrdinalIgnoreCase) == true);
        if ((string?)where["remark"] is { } remark) items = items.Where(i => i.Remark?.Contains(remark, StringComparison.OrdinalIgnoreCase) == true);
        if ((bool?)where["selected"] == true) items = items.Where(timeline.SelectedItems.Contains);
        return items.OrderBy(i => i.Frame).ThenBy(i => i.Layer);
    }

    public static string? CharacterOf(IItem i) => i.GetType().GetProperty("CharacterName")?.GetValue(i) as string;

    public static string? TextOf(IItem i) => i switch
    {
        VoiceItem v => v.Serif,
        TextItem t => t.Text,
        _ => i.GetType().GetProperty("FilePath")?.GetValue(i) as string,
    };

    public static JObject Summary(EditorHost host, IItem i)
    {
        var o = new JObject { ["id"] = host.IdOf(i), ["type"] = i.GetType().Name, ["frame"] = i.Frame, ["length"] = i.Length, ["layer"] = i.Layer };
        if (CharacterOf(i) is { Length: > 0 } c) o["character"] = c;
        if (TextOf(i) is { Length: > 0 } t) o["text"] = t;
        if (!string.IsNullOrWhiteSpace(i.Remark)) o["remark"] = i.Remark;
        if (i.Group != 0) o["group"] = i.Group;
        if (i.IsLocked) o["locked"] = true;
        if (i.IsHidden) o["hidden"] = true;
        return o;
    }
}
