using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Newtonsoft.Json.Linq;
using YMM4AIChatEdit.Chat;
using YMM4AIChatEdit.Core;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project.Items;

namespace YMM4AIChatEdit.UI;

public sealed partial class PanelViewModel : Bindable, IToolViewModel, ITimelineToolViewModel
{
    static readonly EditorHost Host = EditorHost.Instance;
    static readonly EditorTools Tools = new(Host);
    static readonly Lazy<McpServer> Server = new(() => new McpServer(Tools.All()));

    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    ChatStore? store;
    Guid projectId;
    ChatLog chat = new();
    CancellationTokenSource? running;
    DateTime startedAt;
    string step = "";
    int? rangeStart;

    public string Title => "AIチャット編集";
    public bool CanSuspend => false;
    public event EventHandler<CreateNewToolViewRequestedEventArgs>? CreateNewToolViewRequested { add { } remove { } }

    public ObservableCollection<EntryViewModel> Entries { get; } = [];
    public ObservableCollection<AttachmentViewModel> Attachments { get; } = [];
    public ObservableCollection<ChatLog> Chats { get; } = [];
    public ObservableCollection<FolderRow> Folders { get; } = [];
    public ObservableCollection<FolderRow> SuggestedFolders { get; } = [];
    public ObservableCollection<StyleCard> StyleCards { get; } = [];
    public ICollectionView ChatsView { get; }
    public string[] QuickActions { get; } = ["選択中をめっちゃ凝った演出にして", "字幕の見た目と動きを整えて", "セリフの間を自然に詰めて", "ここに場面転換を入れて", "地味な区間を探して盛って", "声を文字起こしして字幕を付けて", "言い直しと「えーっと」をカットして"];

    public Command SendCommand { get; }
    public Command StopCommand { get; }
    public Command NewChatCommand { get; }
    public Command OpenChatCommand { get; }
    public Command DeleteChatCommand { get; }
    public Command QuickCommand { get; }
    public Command UndoCommand { get; }
    public Command AllowCommand { get; }
    public Command DenyCommand { get; }
    public Command AlwaysCommand { get; }
    public Command RangeStartCommand { get; }
    public Command RangeEndCommand { get; }
    public Command RangeSelectionCommand { get; }
    public Command RangeClearCommand { get; }
    public Command RangeLayerCommand { get; }
    public Command RemoveAttachmentCommand { get; }
    public Command AddFolderCommand { get; }
    public Command RemoveFolderCommand { get; }
    public Command CopyCreditsCommand { get; }
    public bool UseOnline { get => Tools.Online.Enabled; set => Tools.Online.Enabled = value; }
    public string CreditsText { get => creditsText; set => Set(ref creditsText, value); }
    string creditsText = "";
    public Command SaveStyleCommand { get; }
    public Command PlaceStyleCommand { get; }
    public Command DeleteStyleCommand { get; }
    public Command InspectCommand { get; }
    public Command JumpCommand { get; }
    public Command FixCommand { get; }
    public Command SetupCommand { get; }
    public Command RecheckCommand { get; }
    public Command GuideCommand { get; }

    public PanelViewModel()
    {
        ChatsView = CollectionViewSource.GetDefaultView(Chats);
        ChatsView.Filter = o => o is ChatLog c && (string.IsNullOrWhiteSpace(ChatSearch) || c.Title.Contains(ChatSearch, StringComparison.OrdinalIgnoreCase)
            || c.Entries.Any(e => e.Text.Contains(ChatSearch, StringComparison.OrdinalIgnoreCase)));
        SendCommand = new(_ => _ = SendAsync(Input), () => IsConnected && HasInput);
        Attachments.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowSend));
        StopCommand = new(_ => { session?.Kill(); running?.Cancel(); }, () => IsBusy);
        NewChatCommand = new(_ => Open(new ChatLog()), () => !IsBusy);
        OpenChatCommand = new(c => { if (c is ChatLog log) Open(log); IsHistoryOpen = false; }, () => !IsBusy);
        DeleteChatCommand = new(c => { if (c is ChatLog log) DeleteChat(log); }, () => !IsBusy);
        QuickCommand = new(t => _ = SendAsync((string)t!), () => !IsBusy && IsConnected);
        UndoCommand = new(e => { if (e is EntryViewModel entry) _ = UndoAsync(entry); }, () => !IsBusy);
        AllowCommand = new(e => (e as EntryViewModel)?.Answer(true));
        DenyCommand = new(e => (e as EntryViewModel)?.Answer(false));
        AlwaysCommand = new(e => (e as EntryViewModel)?.AnswerAlways());
        RangeStartCommand = new(_ => { rangeStart = Host.Timeline.CurrentFrame; Host.Range = Host.Range?.MinLayer is null ? null : Host.Range with { StartFrame = 0, EndFrame = int.MaxValue }; Refresh(); }, () => IsConnected);
        RangeEndCommand = new(_ => SetRange(rangeStart ?? 0, Host.Timeline.CurrentFrame + 1), () => IsConnected && Host.Timeline.CurrentFrame >= (rangeStart ?? 0));
        RangeSelectionCommand = new(_ => { var s = Host.Timeline.SelectedItems; SetRange(s.Min(i => i.Frame), s.Max(i => i.Frame + i.Length)); }, () => IsConnected && Host.Timeline.SelectedItems.Count > 0);
        RangeClearCommand = new(_ => { rangeStart = null; Host.Range = null; Refresh(); });
        RangeLayerCommand = new(_ => ToggleLayerRange(), () => IsConnected && (Host.Range?.MinLayer is not null || Host.Timeline.SelectedItems.Count > 0));
        AddFolderCommand = new(f => { if (f is string folder) AddFolder(folder); });
        CopyCreditsCommand = new(_ => _ = CopyCreditsAsync());
        RemoveFolderCommand = new(f => { if (f is string folder) { Tools.Media.RemoveFolder(folder); LoadFolders(); } });
        SaveStyleCommand = new(_ => SaveStyle(), () => IsConnected && !IsBusy && !string.IsNullOrWhiteSpace(StyleName) && Host.Timeline.SelectedItems.Count > 0);
        PlaceStyleCommand = new(s => { if (s is StyleCard card) _ = PlaceStyleAsync(card); }, () => IsConnected && !IsBusy);
        DeleteStyleCommand = new(s => { if (s is StyleCard card) DeleteStyle(card); });
        InspectCommand = new(_ => _ = InspectAsync(), () => IsConnected && !IsBusy && !inspecting);
        JumpCommand = new(i => { if (i is IssueViewModel x && IsConnected) Host.Timeline.CurrentFrame = Math.Max(0, x.Issue.Frame); });
        FixCommand = new(e => { if (e is EntryViewModel x) _ = SendAsync("点検で見つかった次の所を直して。\n" + string.Join("\n", x.Issues.Select(i => $"・{i.Time}（フレーム{i.Issue.Frame}） {i.Text}"))); }, () => IsConnected && !IsBusy);
        SetupCommand = new(_ => { if (setup == SetupState.Missing) ClaudeSetup.Install(); else ClaudeSetup.Login(); watchUntil = DateTime.Now.AddMinutes(15); });
        RecheckCommand = new(_ => _ = CheckSetupAsync(), () => !checking);
        GuideCommand = new(_ => ClaudeSetup.OpenGuide());
        RemoveAttachmentCommand = new(a => { if (a is AttachmentViewModel x) Attachments.Remove(x); });
        Tools.Confirm = (title, detail) => IsBypass ? Task.FromResult(IsBusy) : ConfirmAsync(title, detail);
        Tools.Online.SkipAsking = () => IsBypass;
        Tools.Media.AllowAll = () => ai.Permission == AiSettings.Bypass;
        Tools.Online.Ask = ConfirmAsync;
        Tools.Progress = text => step = text;
        timer.Tick += (_, _) =>
        {
            Refresh();
            if (NeedsSetup && !checking && DateTime.Now < watchUntil && DateTime.Now > checkedAt.AddSeconds(4)) _ = CheckSetupAsync();
        };
        timer.Start();
        _ = CheckSetupAsync();
    }

    public string Input { get => input; set { Set(ref input, value); OnPropertyChanged(nameof(ShowSend)); } }
    bool HasInput => !string.IsNullOrWhiteSpace(Input) || Attachments.Count > 0;
    public bool ShowSend => !IsBusy || HasInput;
    public string InputHint => IsBusy ? "作業中でも、続けて伝えられます" : "やりたい編集を書く";
    string input = "";
    public bool IsBusy { get => isBusy; set { Set(ref isBusy, value); OnPropertyChanged(nameof(IsEmpty)); OnPropertyChanged(nameof(ShowSend)); OnPropertyChanged(nameof(InputHint)); System.Windows.Input.CommandManager.InvalidateRequerySuggested(); } }
    bool isBusy;
    public bool IsConnected => Host.Info is not null;
    public bool IsEmpty => Entries.Count == 0 && !IsBusy;
    public string Status { get => status; set => Set(ref status, value); }
    string status = "";
    public string SelectionText { get => selectionText; set => Set(ref selectionText, value); }
    string selectionText = "";
    public string PlayheadText { get => playheadText; set => Set(ref playheadText, value); }
    string playheadText = "";
    public string RangeText { get => rangeText; set => Set(ref rangeText, value); }
    string rangeText = "";
    public string ChatTitle => chat.Title;
    public bool IsHistoryOpen { get => isHistoryOpen; set { if (value) LoadChats(); Set(ref isHistoryOpen, value); } }
    bool isHistoryOpen;
    public string ChatSearch { get => chatSearch; set { Set(ref chatSearch, value); ChatsView.Refresh(); } }
    string chatSearch = "";
    public bool IsMaterialsOpen { get => isMaterialsOpen; set { if (value) { CreditsText = ""; LoadFolders(); } Set(ref isMaterialsOpen, value); } }
    bool isMaterialsOpen;
    public string MaterialsText { get => materialsText; set => Set(ref materialsText, value); }
    string materialsText = "";
    public bool IsStylesOpen { get => isStylesOpen; set { if (value) LoadStyles(); Set(ref isStylesOpen, value); } }
    bool isStylesOpen;
    public string StyleName { get => styleName; set => Set(ref styleName, value); }
    string styleName = "";
    public string StylesText { get => stylesText; set => Set(ref stylesText, value); }
    string stylesText = "";
    bool inspecting;
    public bool ConfirmEdits { get => Tools.ConfirmEdits; set { Tools.ConfirmEdits = value; OnPropertyChanged(nameof(ConfirmEdits)); } }
    public string[] Densities { get; } = ["控えめ", "標準", "全力"];
    public string Density { get => ai.Density; set { ai.Density = value; ai.Save(); OnPropertyChanged(nameof(Density)); } }

    SetupState setup = SetupState.Ready;
    bool checking;
    DateTime checkedAt, watchUntil;
    public bool NeedsSetup => setup != SetupState.Ready;
    public string SetupTitle => setup == SetupState.Missing ? "はじめに、Claude Codeを入れてください" : "Claude Codeにログインしてください";
    public string SetupText => setup == SetupState.Missing
        ? "このパネルは、パソコンに入っているClaude Codeを使って動きます。ボタンを押すと、公式（claude.ai）の入れ方を別の窓で実行します。Claudeの有料プラン（Proなど）か、APIの契約が必要です。"
        : "ボタンを押すと、公式のClaude Codeの窓とブラウザーが開きます。ログインはそちらで行い、このパネルにパスワードなどは渡りません。終わると、この案内は自動で消えます。";
    public string SetupAction => setup == SetupState.Missing ? "Claude Codeを入れる" : "Claude Codeでログイン";
    public string AccountText => setup switch { SetupState.Missing => "Claude Codeが入っていません", SetupState.LoggedOut => "Claude Codeにログインしていません", _ => "Claude Codeにログイン済み" };
    public string PlainChat => string.Join("\r\n\r\n", Entries.Where(e => e.Kind != "Confirm").Select(e => (e.Kind switch { "User" => "【自分】", "Assistant" => "【AI】", "Edit" => "【変更】", "Error" => "【エラー】", _ => "【点検】" }) + "\r\n" + e.Plain));

    async Task<bool> CheckSetupAsync()
    {
        checking = true;
        try { setup = await ClaudeSetup.CheckAsync(); }
        finally { (checking, checkedAt) = (false, DateTime.Now); }
        foreach (var name in new[] { nameof(NeedsSetup), nameof(SetupTitle), nameof(SetupText), nameof(SetupAction), nameof(AccountText) }) OnPropertyChanged(name);
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        return !NeedsSetup;
    }

    readonly AiSettings ai = AiSettings.Load();
    readonly Dictionary<string, List<JObject>> grants = [];
    bool IsBypass => ai.Permission == AiSettings.Bypass && !ConfirmEdits;
    public Choice[] Models => AiSettings.Models;
    public Choice[] Efforts => AiSettings.Efforts;
    public Choice[] Permissions => AiSettings.Permissions;
    public Choice Model { get => Models.First(c => c.Value == ai.Model); set => Change(() => ai.Model = value.Value, nameof(Model)); }
    public Choice Effort { get => Efforts.First(c => c.Value == ai.Effort); set => Change(() => ai.Effort = value.Value, nameof(Effort)); }
    public Choice Permission { get => Permissions.First(c => c.Value == ai.Permission); set { if (value.Value != AiSettings.Bypass || ai.Permission == AiSettings.Bypass || AcceptBypass()) Change(() => ai.Permission = value.Value, nameof(Permission)); else Application.Current.Dispatcher.BeginInvoke(() => OnPropertyChanged(nameof(Permission))); } }

    bool AcceptBypass() => MessageBox.Show("バイパスにすると、AIがファイルの変更・削除やコマンドの実行を、確認なしで行います。間違った操作で、大事なファイルが消えることもあります。\n\n録画や素材の控えを取った上で、使いますか？", Title, MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;
    public string AiSummary => $"{(ai.Model.Length == 0 ? "AI" : Model.Name)}{(ai.Effort.Length == 0 ? "" : "・" + Effort.Name)}・{Permission.Name}";
    public bool IsAiOpen { get => isAiOpen; set => Set(ref isAiOpen, value); }
    bool isAiOpen;

    void Change(Action apply, string name)
    {
        apply();
        ai.Save();
        OnPropertyChanged(name);
        OnPropertyChanged(nameof(AiSummary));
    }

    IEnumerable<UsageWindow> FreshUsage => ai.Usage.Where(w => w.ResetsAt > DateTime.Now);
    public IEnumerable<UsageRow> UsageRows => FreshUsage.Select(w => new UsageRow(w));
    public string UsageText => FreshUsage.OrderByDescending(w => w.Used).FirstOrDefault() is { } w ? $"{w.Name} 残り{new UsageRow(w).Left:0}%" : "";
    public string UsageNote => FreshUsage.Any() ? $"{ai.UsageAt:M/d H:mm} 時点。AIが動くたびに新しくなります。" : "AIを一度動かすと、ここに出ます。";

    void ShowUsage(List<UsageWindow> windows)
    {
        (ai.Usage, ai.UsageAt) = (windows, DateTime.Now);
        ai.Save();
        OnPropertyChanged(nameof(UsageRows));
        OnPropertyChanged(nameof(UsageText));
        OnPropertyChanged(nameof(UsageNote));
    }

    async Task<PermissionAnswer> PermitAsync(PermissionRequest r)
    {
        var kinds = r.Suggestions.OfType<JObject>().Select(s => (string?)s["type"]).ToList();
        var always = kinds.Contains("setMode") ? "この会話ではファイル操作を全部許可" : kinds.Count > 0 ? "この会話では同じ操作を許可" : null;
        var card = await ShowCardAsync(r.Title, r.Detail, "許可する", "断る", always, r.Withdrawn);
        return card is null ? PermissionAnswer.Deny : card.Always ? PermissionAnswer.AllowFromNow : PermissionAnswer.Allow;
    }

    public void SetTimelineToolInfo(TimelineToolInfo info)
    {
        Host.Info = info;
        var id = info.Scenes.Timelines.FirstOrDefault()?.ID ?? info.Timeline.ID;
        if (id != projectId)
        {
            running?.Cancel();
            projectId = id;
            Host.Range = null;
            store = new ChatStore(id);
            Open(store.LoadAll().FirstOrDefault() ?? new ChatLog());
        }
        OnPropertyChanged(nameof(IsConnected));
        ShareConnection();
    }

    void SetRange(int start, int end)
    {
        rangeStart = null;
        Host.Range = new WorkRange(start, end, Host.Range?.MinLayer, Host.Range?.MaxLayer);
        Refresh();
    }

    void ToggleLayerRange()
    {
        if (Host.Range is { MinLayer: not null } r) Host.Range = r.IsWholeTime ? null : r with { MinLayer = null, MaxLayer = null };
        else
        {
            var selected = Host.Timeline.SelectedItems;
            Host.Range = (Host.Range ?? new WorkRange(0, int.MaxValue)) with { MinLayer = selected.Min(i => i.Layer), MaxLayer = selected.Max(i => i.Layer) };
        }
        Refresh();
    }

    static string Describe(WorkRange r)
    {
        var time = r.IsWholeTime ? "" : $"{Time(r.StartFrame)} 〜 {Time(r.EndFrame)}";
        var layer = r.MinLayer is not { } a ? "" : a == r.MaxLayer ? $"レイヤー{a}" : $"レイヤー{a}〜{r.MaxLayer}";
        return string.Join("・", new[] { time, layer }.Where(x => x.Length > 0));
    }

    void LoadFolders()
    {
        Folders.Clear();
        foreach (var f in Tools.Media.Folders) Folders.Add(new FolderRow(f));
        SuggestedFolders.Clear();
        if (Host.Info is { } info)
            foreach (var f in info.Scenes.Timelines.SelectMany(t => t.Items).Where(i => i is not VoiceItem).SelectMany(i => i.GetFiles()).Where(f => !string.IsNullOrEmpty(f) && File.Exists(f))
                .Select(f => Path.GetDirectoryName(Path.GetFullPath(f))!).Where(d => Path.GetPathRoot(d) != d && !d.StartsWith(OnlineMaterials.Folder, StringComparison.OrdinalIgnoreCase) && !Folders.Any(x => (d + "\\").StartsWith(x.Path + "\\", StringComparison.OrdinalIgnoreCase)))
                .GroupBy(d => d).OrderByDescending(g => g.Count()).Take(4).Select(g => g.Key)) SuggestedFolders.Add(new FolderRow(f));
        _ = CountMaterialsAsync();
    }

    async Task CountMaterialsAsync()
    {
        MaterialsText = Folders.Count == 0 ? "効果音・BGM・立ち絵・画像のフォルダを登録すると、AIが中から選んで使えます。" : "数えています…";
        if (Folders.Count == 0) return;
        try { MaterialsText = $"{await Tools.Media.CountAsync():#,0}個の素材をAIが使えます。フォルダの中身は変更しません。"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { MaterialsText = "フォルダを読み込めませんでした: " + e.Message; }
    }

    async Task CopyCreditsAsync()
    {
        try
        {
            var credits = await Tools.Online.CreditsAsync();
            var text = (string)credits["text"]!;
            if (text.Length > 0 && !ClipText.Set(text)) { CreditsText = "ほかのソフトがクリップボードを使っています。もう一度押してください。"; return; }
            CreditsText = ((int)credits["online"]! == 0 ? "このプロジェクトでは、ネットの素材を使っていません。" : text.Length == 0 ? "クレジットが必要な素材はありません。" : "コピーしました。動画の概要欄に貼ってください。")
                + ((string?)credits["warning"] is { } warning ? "\n" + warning : "");
        }
        catch (EditException e) { CreditsText = e.Message; }
    }

    public void AddFolder(string folder)
    {
        if (!Directory.Exists(folder)) return;
        Tools.Media.AddFolder(folder);
        LoadFolders();
    }

    void LoadStyles()
    {
        StyleCards.Clear();
        foreach (var s in Tools.Styles.List()) StyleCards.Add(new StyleCard(s, LoadPicture(s.Thumbnail)));
        StylesText = StyleCards.Count == 0 ? "気に入った演出のアイテムを選んで名前を付けると、どのプロジェクトでも使い回せます。" : "「置く」で再生位置に入ります。AIにも「○○を使って」と頼めます。";
    }

    static ImageSource? LoadPicture(string? path)
    {
        if (path is null) return null;
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.UriSource = new Uri(path);
        image.DecodePixelWidth = 160;
        image.EndInit();
        image.Freeze();
        return image;
    }

    void SaveStyle()
    {
        try
        {
            Tools.Styles.Save(StyleName, "", [.. Host.Timeline.SelectedItems]);
            StyleName = "";
            LoadStyles();
        }
        catch (Exception e) when (e is EditException or IOException or UnauthorizedAccessException) { StylesText = "保存できませんでした: " + e.Message; }
    }

    async Task PlaceStyleAsync(StyleCard card)
    {
        var turn = Tools.BeginTurn();
        IsStylesOpen = false;
        try
        {
            var result = await Tools.PlaceStyleAsync(card.Style, Host.Timeline.CurrentFrame);
            Add(EntryKind.Edit, $"保存した演出「{card.Name}」を置きました", turn);
            if (result["missingFiles"] is JArray { Count: > 0 } missing) Add(EntryKind.Error, "見つからない素材があります：" + string.Join("、", missing.Select(f => Path.GetFileName((string)f!))));
        }
        catch (Exception e) { Add(EntryKind.Error, e.Message); }
        KeepLog("演出の配置");
    }

    void DeleteStyle(StyleCard card)
    {
        if (MessageBox.Show($"保存した演出「{card.Name}」を削除しますか？\nタイムラインに置いたものは消えませんが、保存した演出は元に戻せません。", Title, MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        Tools.Styles.Delete(card.Style.Id);
        LoadStyles();
    }

    async Task InspectAsync()
    {
        inspecting = true;
        try
        {
            var issues = await Tools.InspectAsync();
            var shown = issues.Take(40).ToList();
            Add(EntryKind.Check, issues.Count == 0 ? "点検しました。気になる所はありませんでした。" : $"点検で{issues.Count}か所見つかりました" + (issues.Count > shown.Count ? $"（最初の{shown.Count}件を表示）" : ""), issues: shown);
        }
        catch (Exception e) { Add(EntryKind.Error, "点検できませんでした: " + e.Message); }
        inspecting = false;
        KeepLog("点検");
    }

    void KeepLog(string title)
    {
        if (chat.Title == new ChatLog().Title) { chat.Title = title; OnPropertyChanged(nameof(ChatTitle)); }
        store?.Save(chat);
        Refresh();
    }

    public static string Time(int frame)
    {
        if (Host.Info is null) return "";
        var t = TimeSpan.FromSeconds((double)frame / Host.Timeline.VideoInfo.FPS);
        return $"{(int)t.TotalMinutes}:{t.Seconds:00}.{t.Milliseconds / 10:00}";
    }

    partial void RunTestAction();
    partial void ShareConnection();

    void Refresh()
    {
        if (Host.Info is null) return;
        RunTestAction();
        var t = Host.Timeline;
        SelectionText = t.SelectedItems.Count == 0 ? "選択なし" : $"{t.SelectedItems.Count}個を選択中";
        PlayheadText = Time(t.CurrentFrame);
        RangeText = Host.Range is { } r && rangeStart is null ? Describe(r) : rangeStart is { } s ? $"{Time(s)} 〜 …" : "";
        if (IsBusy) Status = $"{step}　{(int)(DateTime.Now - startedAt).TotalSeconds}秒";
        foreach (var e in Entries.Where(e => e.Kind == "Edit")) e.CanUndo = !e.IsUndone && Tools.CanUndoTurn(e.Turn);
    }

    void Open(ChatLog log)
    {
        chat = log;
        Entries.Clear();
        Attachments.Clear();
        foreach (var e in log.Entries) Entries.Add(new EntryViewModel(e));
        Tools.Media.Share(log.Entries.SelectMany(e => e.Attachments));
        OnPropertyChanged(nameof(ChatTitle));
        OnPropertyChanged(nameof(IsEmpty));
    }

    void LoadChats()
    {
        Chats.Clear();
        foreach (var c in store?.LoadAll() ?? []) Chats.Add(c);
    }

    void DeleteChat(ChatLog log)
    {
        if (MessageBox.Show($"「{log.Title}」の履歴を削除しますか？\n元には戻せません。", Title, MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        store?.Delete(log);
        Chats.Remove(log);
        if (log.Id == chat.Id) Open(new ChatLog());
    }

    EntryViewModel Add(EntryKind kind, string text, Guid turn = default, IEnumerable<string>? files = null, List<Issue>? issues = null)
    {
        var model = new ChatEntry { Kind = kind, Text = text, Attachments = [.. files ?? []], Issues = issues ?? [] };
        chat.Entries.Add(model);
        var entry = new EntryViewModel(model) { Turn = turn };
        Entries.Add(entry);
        OnPropertyChanged(nameof(IsEmpty));
        return entry;
    }

    public void Attach(IEnumerable<string> files)
    {
        foreach (var f in files.Where(File.Exists))
        {
            try { if (store is not null) Attachments.Add(new AttachmentViewModel(store.Attach(chat, f))); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Add(EntryKind.Error, $"{Path.GetFileName(f)} を読み込めませんでした: {e.Message}"); }
        }
    }

    public string NewImagePath() => Path.Combine(Directory.CreateDirectory(Path.Combine(store!.FolderOf(chat), "files")).FullName, $"貼り付け画像 {DateTime.Now:HHmmss}.png");
    public void AttachSaved(string path) => Attachments.Add(new AttachmentViewModel(path));

    async Task SendAsync(string text)
    {
        if (store is null) return;
        text = text.Trim();
        var files = Attachments.Select(a => a.Path).ToList();
        if (text.Length == 0 && files.Count == 0) return;
        if (IsBusy) { await SendMoreAsync(text, files); return; }
        if (NeedsSetup && (checking || !await CheckSetupAsync() || IsBusy)) return;
        var turn = Tools.BeginTurn();
        Input = "";
        Attachments.Clear();
        if (chat.Entries.All(e => e.Kind != EntryKind.User)) { chat.Title = text.Length == 0 ? Path.GetFileName(files[0]) : text.Length > 28 ? text[..28] + "…" : text; OnPropertyChanged(nameof(ChatTitle)); }
        var asked = Add(EntryKind.User, text, turn, files);
        Tools.Media.Share(files);
        store.Save(chat);

        var (log, owner) = (chat, store);
        var before = log.SessionId;
        var labels = new List<string>();
        var pending = new Dictionary<string, string>();
        EntryViewModel? reply = null;
        string? error = null;
        string? started = null;
        running = new CancellationTokenSource();
        Tools.Cancel = running.Token;
        startedAt = DateTime.Now;
        step = "考えています";
        IsBusy = true;
        Refresh();
        void Handle(ChatEvent e)
        {
            switch (e)
            {
                case TextStarted: reply = Add(EntryKind.Assistant, "", turn); step = "返事を書いています"; break;
                case TextDelta d: (reply ??= Add(EntryKind.Assistant, "", turn)).Text += d.Text; break;
                case ToolStarted t:
                    step = Describe(t);
                    if (t.Name is "apply_edits" or "create_voices" or "set_layers" or "cut_ranges" or "add_texts" or "place_style" or "apply_look") pending[t.Id] = (string?)t.Input["label"] ?? (t.Name == "create_voices" ? "ボイスを作成" : t.Name == "set_layers" ? "レイヤーの名前と色を設定" : step);
                    break;
                case ToolFinished f:
                    if (pending.Remove(f.Id, out var label) && !f.IsError) labels.Add(label);
                    step = "考えています";
                    break;
                case UsageReported u: ShowUsage(u.Windows); break;
                case SessionStarted s: started = s.SessionId; break;
                case FollowUpReceived m: if (followUps.FirstOrDefault(x => x.Id == m.Id) is { } hit) { hit.IsUnread = false; followUps.Remove(hit); } break;
                case TurnFinished f: log.SessionId = f.SessionId ?? log.SessionId; error = f.Error; break;
            }
            Refresh();
        }
        try
        {
            if (!grants.TryGetValue(log.Id, out var granted)) grants[log.Id] = granted = [];
            session = new ClaudeSession(Server.Value, ai) { Permit = PermitAsync, Grants = granted };
            await session.RunAsync($"[演出の凝り具合: {Density}／権限: {Permission.Name}]\n{text}", files, owner.FolderOf(log), log.SessionId, Handle, running.Token);
        }
        catch (OperationCanceledException)
        {
            error = "停止しました。ここまでの変更は残っています。";
            if (reply is not null) log.SessionId = started ?? log.SessionId;
        }
        catch (Exception e) { error = e.Message; }
        if (error is not null && !running.IsCancellationRequested && labels.Count == 0 && !await CheckSetupAsync())
        {
            error = setup == SetupState.Missing ? "Claude Codeが見つからなかったので、送れませんでした。" : "Claude Codeにログインしていないため、送れませんでした。";
            log.SessionId = before;
            foreach (var gone in new[] { asked, reply }.OfType<EntryViewModel>()) { Entries.Remove(gone); log.Entries.Remove(gone.Model); }
            Input = text;
            foreach (var f in files) Attachments.Add(new AttachmentViewModel(f));
        }
        foreach (var c in Entries.Where(e => e.Kind == "Confirm").ToList()) { c.Answer(false); Entries.Remove(c); }
        if (labels.Count > 0) Add(EntryKind.Edit, string.Join("\n", labels), turn);
        if (error is not null) Add(EntryKind.Error, error, turn);
        running = null;
        session = null;
        Tools.Cancel = CancellationToken.None;
        IsBusy = false;
        var missed = followUps.ToList();
        followUps.Clear();
        foreach (var m in missed) { Entries.Remove(m); log.Entries.Remove(m.Model); }
        owner.Save(log);
        Refresh();
        if (missed.Count == 0) return;
        var draft = Input;
        var kept = Attachments.ToList();
        Attachments.Clear();
        foreach (var f in missed.SelectMany(m => m.Model.Attachments)) Attachments.Add(new AttachmentViewModel(f));
        var rest = string.Join("\n", missed.Select(m => m.Text).Where(t => t.Length > 0));
        if (error is null) { _ = SendAsync(rest); Input = draft; }
        else Input = string.Join("\n", new[] { rest, draft }.Where(t => t.Length > 0));
        foreach (var a in kept) Attachments.Add(a);
    }

    ClaudeSession? session;
    readonly List<EntryViewModel> followUps = [];

    async Task SendMoreAsync(string text, List<string> files)
    {
        Input = "";
        Attachments.Clear();
        Tools.Media.Share(files);
        var entry = Add(EntryKind.User, text, default, files);
        entry.IsUnread = true;
        followUps.Add(entry);
        if (session is { } s) await s.SendMoreAsync(entry.Id, text, files);
    }

    static string Describe(ToolStarted t) => t.Name switch
    {
        "get_state" or "query_items" or "get_item" => "タイムラインを見ています",
        "list_effects" or "describe_effect" or "item_template" or "list_commands" or "list_fonts" => "使う部品を選んでいます",
        "apply_edits" => (string?)t.Input["label"] is { Length: > 0 } l ? $"編集中：{l}" : "編集しています",
        "render_preview" => "仕上がりを確認しています",
        "create_voices" => "ボイスを作っています",
        "find_silence" => "無音を探しています",
        "cut_ranges" => "カットしています",
        "set_layers" => "レイヤーを整理しています",
        "transcribe" => "声を文字にしています",
        "find_words" => "言葉の切れ目を探しています",
        "add_texts" => "文字を並べています",
        "search_materials" => "素材を探しています",
        "look_media" => "素材の中身を見ています",
        "search_online" => "ネットで素材を探しています",
        "get_online" => "素材を取り込んでいます",
        "material_credits" => "クレジットをまとめています",
        "inspect_timeline" => "仕上がりを点検しています",
        "list_styles" or "place_style" or "apply_look" => "保存した演出を使っています",
        "save_style" => "演出を保存しています",
        "undo_last_edit" => "変更を戻しています",
        "Read" or "Glob" or "Grep" => "ファイルを見ています",
        "Write" or "Edit" => "ファイルを書いています",
        "Bash" or "PowerShell" => (string?)t.Input["description"] is { Length: > 0 } d ? $"コマンドを実行中：{d}" : "コマンドを実行しています",
        "WebSearch" or "WebFetch" => "ネットで調べています",
        "Task" or "Agent" => "手分けして調べています",
        "add_material_folder" => "素材フォルダを用意しています",
        _ => "YMM4を操作しています",
    };

    async Task UndoAsync(EntryViewModel entry)
    {
        try { await Tools.UndoTurnAsync(entry.Turn); entry.IsUndone = true; }
        catch (EditException e) { Add(EntryKind.Error, e.Message); }
        Refresh();
    }

    async Task<bool> ConfirmAsync(string title, string detail, string? allow = null, string? deny = null, CancellationToken close = default) =>
        await ShowCardAsync(title, detail, allow, deny, null, close) is not null;

    Task<EntryViewModel?> ShowCardAsync(string title, string detail, string? allow, string? deny, string? always, CancellationToken close) => Application.Current.Dispatcher.InvokeAsync(async () =>
    {
        if (!IsBusy) return null;
        var answer = new TaskCompletionSource<bool>();
        var card = EntryViewModel.Confirm(title, detail, answer, allow, deny, always);
        using var closing = close.Register(() => answer.TrySetResult(false));
        Entries.Add(card);
        step = "確認を待っています";
        var ok = await answer.Task;
        Entries.Remove(card);
        return ok ? card : null;
    }).Task.Unwrap();

    public ToolState SaveState() => new();
    public void LoadState(ToolState stateData) { }
}
