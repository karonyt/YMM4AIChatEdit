using System.Collections.Immutable;
using Newtonsoft.Json.Linq;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project.Items;
using YukkuriMovieMaker.Settings;
using YukkuriMovieMaker.UndoRedo;

namespace YMM4AIChatEdit.Core;

sealed class EditEngine(EditorHost host)
{
    UndoRedoManager? watched;
    bool working, recorded;
    readonly List<Guid> aiEdits = [];

    public Guid Turn { get; set; } = Guid.NewGuid();

    public Action? BeforeFirstEdit { get; set; }
    Guid backedUp;

    UndoRedoManager Watch()
    {
        var manager = host.RequireInfo().UndoRedoManager;
        if (ReferenceEquals(manager, watched)) return manager;
        watched = manager;
        aiEdits.Clear();
        void UserActed() { if (!working) aiEdits.Clear(); }
        manager.UndoRedoCommandCreated += (_, _) => { if (working) recorded = true; else UserActed(); };
        manager.Undoed += (_, _) => UserActed();
        manager.Redoed += (_, _) => UserActed();
        return manager;
    }

    public bool CanUndoTurn(Guid turn) => aiEdits.Count > 0 && aiEdits[^1] == turn;

    public Task<JObject> UndoLastAsync() => UndoAsync(1, Turn);

    public Task<JObject> UndoTurnAsync(Guid turn) => UndoAsync(int.MaxValue, turn);

    Task<JObject> UndoAsync(int max, Guid turn) => EditorHost.OnUi(async () =>
    {
        var manager = Watch();
        if (!CanUndoTurn(turn)) throw new EditException("この変更の後に別の編集があるため、自動では戻せません。Ctrl+Zで順に戻してください。");
        var count = 0;
        working = true;
        try
        {
            for (; count < max && CanUndoTurn(turn); count++)
            {
                await manager.UndoAsync();
                aiEdits.RemoveAt(aiEdits.Count - 1);
            }
        }
        finally { working = false; }
        return new JObject { ["undone"] = count };
    });

    public Task<T> TransactAsync<T>(Func<Task<T>> body) => EditorHost.OnUi(async () =>
    {
        var info = host.RequireInfo();
        if (info.AsyncAwaitStatus.IsBusy) throw new EditException("YMM4が処理中です。少し待ってからもう一度実行してください。");
        if (backedUp != Turn)
        {
            BeforeFirstEdit?.Invoke();
            backedUp = Turn;
        }
        var manager = Watch();
        manager.Record();
        (working, recorded) = (true, false);
        try
        {
            var result = await body();
            info.Timeline.RefreshTimelineLengthAndMaxLayer();
            manager.Record();
            if (recorded) aiEdits.Add(Turn);
            return result;
        }
        catch
        {
            if (recorded)
            {
                manager.Record();
                await manager.UndoAsync();
            }
            throw;
        }
        finally { working = false; }
    });

    public Task<JObject> ApplyAsync(JArray operations) => TransactAsync(async () =>
    {
        var refs = new Dictionary<string, IItem>();
        var touched = new HashSet<IItem>();
        var deleted = 0;
        foreach (var (op, index) in operations.OfType<JObject>().Select((o, i) => (o, i)))
        {
            try
            {
                var spoken = new List<(VoiceItem Item, JObject Set)>();
                deleted += Execute(op, refs, touched, spoken);
                foreach (var (voice, set) in spoken) await Voices.RefreshAsync(voice, set, host.Timeline.VideoInfo.FPS);
            }
            catch (Exception e) { throw new EditException($"{index + 1}番目の操作（{op["op"]}）で失敗したため、全部元に戻しました: {e.Message}"); }
        }
        var alive = touched.Where(host.Timeline.Items.Contains).ToList();
        var result = new JObject
        {
            ["changed"] = alive.Count,
            ["deleted"] = deleted,
            ["refs"] = JObject.FromObject(refs.ToDictionary(x => x.Key, x => host.IdOf(x.Value))),
            ["ids"] = new JArray(alive.Take(300).Select(host.IdOf)),
        };
        if (host.HiddenWarning(alive) is { } warning) result["warning"] = warning;
        return result;
    });

    public Task<JObject> ApplyToAsync(JObject targets, Action<IItem> action) => TransactAsync(() =>
    {
        var items = Targets(targets, []);
        foreach (var item in items) action(item);
        return Task.FromResult(new JObject { ["changed"] = items.Count });
    });

    int Execute(JObject op, Dictionary<string, IItem> refs, HashSet<IItem> touched, List<(VoiceItem Item, JObject Set)> spoken)
    {
        var timeline = host.Timeline;
        switch ((string?)op["op"])
        {
            case "add":
            {
                var item = ItemJson.Build<IItem>(op["item"] as JObject ?? throw new EditException("item がありません。"));
                if (host.Range is { } r && !r.Contains(item)) throw new EditException("指定範囲の外には追加できません。");
                if (!timeline.TryAddItems([item], item.Frame, item.Layer, false))
                    throw new EditException($"フレーム{item.Frame}・レイヤー{item.Layer}には空きがありません。");
                if ((string?)op["ref"] is { } name) refs[name] = item;
                touched.Add(item);
                return 0;
            }
            case "update":
            {
                var set = op["set"] as JObject ?? throw new EditException("set がありません。");
                foreach (var item in Targets(op, refs))
                {
                    ItemJson.Patch(item, set);
                    if (item is VoiceItem voice && Voices.Changes(set)) spoken.Add((voice, set));
                    touched.Add(item);
                }
                return 0;
            }
            case "shift":
            {
                foreach (var item in Targets(op, refs))
                {
                    item.Frame = Math.Max(0, item.Frame + ((int?)op["frames"] ?? 0));
                    item.Layer = Math.Max(0, item.Layer + ((int?)op["layers"] ?? 0));
                    touched.Add(item);
                }
                return 0;
            }
            case "delete":
            {
                var items = Targets(op, refs, whole: true);
                timeline.DeleteItems(items);
                return items.Count;
            }
            case "split":
            {
                var frame = (int?)op["frame"] ?? throw new EditException("frame がありません。");
                foreach (var item in timeline.SplitItems(Targets(op, refs), frame, ItemSplitSelectionMode.None).ToList()) touched.Add(item);
                return 0;
            }
            case "effects":
            {
                foreach (var item in Targets(op, refs))
                {
                    EditEffects(item, op);
                    touched.Add(item);
                }
                return 0;
            }
            default:
                throw new EditException("op は add / update / shift / delete / split / effects のどれかです。");
        }
    }

    List<IItem> Targets(JObject op, Dictionary<string, IItem> refs, bool whole = false)
    {
        List<IItem> items;
        if (op["ids"] is JArray ids) items = [.. ids.Select(x => (string)x!).Select(x => refs.TryGetValue(x, out var r) ? r : host.Find(x))];
        else if (op["where"] is JObject where) items = [.. ItemQuery.Filter(host, where).Where(i => !i.IsLocked && (host.Range is not { } r || (whole ? r.Contains(i) : r.Overlaps(i))))];
        else throw new EditException("ids か where で対象を指定してください。");
        if (items.Count == 0) throw new EditException("条件に合う変更可能なアイテムがありません。");
        foreach (var i in items)
        {
            if (i.IsLocked) throw new EditException($"{host.IdOf(i)} はロックされています。");
            if (host.Range is { } r && !(whole ? r.Contains(i) : r.Overlaps(i))) throw new EditException($"{host.IdOf(i)} は指定範囲の外です。");
        }
        return items;
    }

    static void EditEffects(IItem item, JObject op)
    {
        var slot = (string?)op["slot"] ?? (item is VoiceItem ? "JimakuVideoEffects" : "VideoEffects");
        var prop = item.GetType().GetProperty(slot) ?? throw new EditException($"{item.GetType().Name} に {slot} はありません。");
        switch (prop.GetValue(item))
        {
            case ImmutableList<IVideoEffect> v: prop.SetValue(item, Edit(v, op)); break;
            case ImmutableList<IAudioEffect> a: prop.SetValue(item, Edit(a, op)); break;
            default: throw new EditException($"{slot} はエフェクトの一覧ではありません。");
        }
    }

    static ImmutableList<T> Edit<T>(ImmutableList<T> list, JObject op) where T : class
    {
        if ((bool?)op["clear"] == true) list = list.Clear();
        if ((string?)op["remove"] is { } name) list = list.RemoveAll(e => e.GetType().Name == name);
        if (op["update"] is JObject update)
        {
            var type = (string?)update["type"];
            foreach (var e in list.Where(e => e.GetType().Name == type)) ItemJson.Patch(e, (JObject)update["set"]!);
        }
        if (op["add"] is JArray add) list = list.AddRange(add.OfType<JObject>().Select(EffectCatalog.Create<T>));
        return list;
    }
}
