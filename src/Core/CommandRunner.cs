using System.Reflection;
using System.Windows;
using Newtonsoft.Json.Linq;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Settings;

namespace YMM4AIChatEdit.Core;

static class CommandRunner
{
    static readonly FieldInfo[] Fields = typeof(Commands).GetFields(BindingFlags.Public | BindingFlags.Static);

    static readonly HashSet<string> Safe = [
        "Copy", "SelectAll", "SelectRightItems", "SelectLeftItems", "SelectRightItemsOfSelectedItems", "SelectLeftItemsOfSelectedItems",
        "SelectUpItem", "SelectDownItem", "SelectLeftItem", "SelectRightItem", "SelectLayerItems", "SelectCurrentPositionItems",
        "PlayPause", "Stop", "Seek", "SeekWithoutSnap", "SeekToNextFrame", "SeekToPreviousFrame", "SeekToStart", "SeekToEnd",
        "SeekToNextEditPoint", "SeekToPrevEditPoint", "SeekToNextSecond", "SeekToPreviousSecond", "ToggleRepeat", "ScrollToFrame",
        "PlaybackRateReset", "PlaybackRateDown", "PlaybackRateUp", "ReloadPlayer", "ZoomInTimeline", "ZoomOutTimeline",
        "ZoomInPreview", "ZoomOutPreview", "FitPreviewZoom", "SizeUpLayer", "SizeDownLayer", "SelectNextScene", "SelectPreviousScene"];

    public static bool NeedsConfirmation(string name) => !Safe.Contains(name);

    static Type[] ParameterTypes(FieldInfo f) => [.. f.FieldType.GetInterfaces()
        .Where(i => i.IsGenericType && i.Name.StartsWith("ICommandId")).Select(i => i.GetGenericArguments()[0])];

    public static JArray List() => new(Fields.Select(f => new JObject
    {
        ["name"] = f.Name,
        ["parameters"] = new JArray(ParameterTypes(f).Select(t => t.Name)),
        ["confirm"] = NeedsConfirmation(f.Name),
    }));

    public static void Execute(string name, JToken? parameter)
    {
        var field = Fields.FirstOrDefault(f => f.Name == name) ?? throw new EditException($"{name} というコマンドはありません。list_commands で確認してください。");
        foreach (var type in ParameterTypes(field))
        {
            if (!TryConvert(parameter, type, out var value)) continue;
            object?[] args = type.Name == "NoParameter" ? [field.GetValue(null), Target] : [field.GetValue(null), value, Target];
            if (!(bool)Method("CanExecute", type).Invoke(null, args)!) throw new EditException($"{name} は今は実行できません（選択や再生位置を確認してください）。");
            Method("Execute", type).Invoke(null, args);
            return;
        }
        throw new EditException($"{name} の引数が合いません。使える型: {string.Join(", ", ParameterTypes(field).Select(t => t.Name))}");
    }

    static IInputElement Target => Application.Current.MainWindow;

    static MethodInfo Method(string name, Type type)
    {
        var generic = type.Name != "NoParameter";
        var m = typeof(CommandRegistry).GetMethods().First(m => m.Name == name && m.IsGenericMethodDefinition == generic);
        return generic ? m.MakeGenericMethod(type) : m;
    }

    static bool TryConvert(JToken? json, Type type, out object? value)
    {
        value = null;
        if (json is null or { Type: JTokenType.Null }) return type.Name == "NoParameter";
        if (type == typeof(int) && json.Type == JTokenType.Integer) value = json.Value<int>();
        else if (type == typeof(string) && json.Type == JTokenType.String) value = json.Value<string>();
        else if (type == typeof(Guid) && Guid.TryParse(json.ToString(), out var g)) value = g;
        else if (type == typeof(AddItemCommandParameter) && json is JObject o) value = new AddItemCommandParameter((int)o["frame"]!, (int)o["layer"]!);
        return value is not null;
    }
}
