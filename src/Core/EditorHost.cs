using System.Runtime.CompilerServices;
using System.Windows;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace YMM4AIChatEdit.Core;

public sealed record WorkRange(int StartFrame, int EndFrame, int? MinLayer = null, int? MaxLayer = null)
{
    [Newtonsoft.Json.JsonIgnore] public bool IsWholeTime => StartFrame == 0 && EndFrame == int.MaxValue;
    public bool LayerOk(int layer) => (MinLayer is null || layer >= MinLayer) && (MaxLayer is null || layer <= MaxLayer);
    public bool Overlaps(IItem i) => LayerOk(i.Layer) && i.Frame < EndFrame && i.Frame + i.Length > StartFrame;
    public bool Contains(IItem i) => LayerOk(i.Layer) && i.Frame >= StartFrame && i.Frame + i.Length <= EndFrame;
}

public sealed class EditorHost
{
    public static EditorHost Instance { get; } = new();

    readonly ConditionalWeakTable<IItem, string> ids = [];
    int nextId;

    public TimelineToolInfo? Info { get; set; }
    public WorkRange? Range { get; set; }

    public TimelineToolInfo RequireInfo() => Info ?? throw new EditException("プロジェクトが開かれていません。");
    public Timeline Timeline => RequireInfo().Timeline;

    public string IdOf(IItem item) => ids.GetValue(item, _ => "i" + Interlocked.Increment(ref nextId));

    public IItem Find(string id) =>
        Timeline.Items.FirstOrDefault(i => ids.TryGetValue(i, out var x) && x == id)
        ?? throw new EditException($"アイテム {id} は今のシーンにありません。query_items で取り直してください。");

    public string? HiddenWarning(IEnumerable<IItem> items)
    {
        var hidden = Timeline.LayerSettings.Items.Where(s => s.IsHidden).Select(s => s.Layer).ToHashSet();
        var layers = items.Select(i => i.Layer).Where(hidden.Contains).Distinct().Order().ToList();
        return layers.Count == 0 ? null : $"レイヤー{string.Join("・", layers)}は非表示に設定されているため、画面に映りません。別のレイヤーへ移してください。";
    }

    public static Task<T> OnUi<T>(Func<Task<T>> action) =>
        Application.Current.Dispatcher.InvokeAsync(action).Task.Unwrap();
}

public sealed class EditException(string message) : Exception(message);
