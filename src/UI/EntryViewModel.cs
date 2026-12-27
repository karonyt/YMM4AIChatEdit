using System.Windows.Media;
using YMM4AIChatEdit.Chat;
using YMM4AIChatEdit.Core;
using YukkuriMovieMaker.Commons;

namespace YMM4AIChatEdit.UI;

public sealed class AttachmentViewModel(string path)
{
    public string Path { get; } = path;
    public string Name => System.IO.Path.GetFileName(Path);
}

public sealed class IssueViewModel(Issue issue)
{
    public Issue Issue { get; } = issue;
    public string Kind => Issue.Kind;
    public string Text => Issue.Text;
    public string Time => PanelViewModel.Time(Issue.Frame);
}

public sealed record UsageRow(YMM4AIChatEdit.Chat.UsageWindow Window)
{
    public double Left => Math.Clamp(Math.Floor((1 - Window.Used) * 100), 0, 100);
    public string Text => $"{Window.Name}　残り{Left:0}%";
    public string Reset => $"{Window.ResetsAt:M/d H:mm} に戻ります";
}

public sealed record FolderRow(string Path)
{
    public string Name => System.IO.Path.GetFileName(Path) is { Length: > 0 } n ? n : Path;
}

public sealed record StyleCard(SavedStyle Style, ImageSource? Picture)
{
    public string Name => Style.Name;
    public string Detail => Style.Description.Length > 0 ? $"{Style.Description}　{Style.Summary}" : Style.Summary;
}

public sealed class EntryViewModel : Bindable
{
    public ChatEntry Model { get; }
    public string Kind { get; }
    public Guid Turn { get; init; }
    public IReadOnlyList<AttachmentViewModel> Attachments { get; }
    public IReadOnlyList<IssueViewModel> Issues { get; }
    public bool HasIssues => Issues.Count > 0;

    public EntryViewModel(ChatEntry model)
    {
        Model = model;
        Kind = model.Kind.ToString();
        Issues = [.. model.Issues.Select(i => new IssueViewModel(i))];
        Attachments = [.. model.Attachments.Select(a => new AttachmentViewModel(a))];
    }

    EntryViewModel(string title, string detail, TaskCompletionSource<bool> answer) : this(new ChatEntry { Text = title })
    {
        Kind = "Confirm";
        Detail = detail;
        this.answer = answer;
    }

    readonly TaskCompletionSource<bool>? answer;
    public static EntryViewModel Confirm(string title, string detail, TaskCompletionSource<bool> answer, string? allow = null, string? deny = null, string? always = null) => new(title, detail, answer) { AllowText = allow ?? "実行する", DenyText = deny ?? "やめる", AlwaysText = always ?? "" };
    public void Answer(bool ok) => answer?.TrySetResult(ok);
    public string Detail { get; } = "";
    public string AllowText { get; init; } = "実行する";
    public string DenyText { get; init; } = "やめる";
    public string AlwaysText { get; init; } = "";
    public bool Always { get; private set; }
    public void AnswerAlways() { Always = true; Answer(true); }

    public string Text { get => Model.Text; set { Model.Text = value; OnPropertyChanged(nameof(Text)); } }

    public string Plain => Kind switch
    {
        "Assistant" => Markdown.Plain(Text),
        "Confirm" => $"{Text}\r\n{Detail}",
        "Check" => string.Join("\r\n", Issues.Select(i => $"{i.Time} {i.Kind} {i.Text}").Prepend(Text)),
        _ => Text,
    };

    public bool IsCopied { get => isCopied; set => Set(ref isCopied, value); }
    bool isCopied;

    public async Task CopyAsync()
    {
        if (!ClipText.Set(Plain)) return;
        IsCopied = true;
        await Task.Delay(1200);
        IsCopied = false;
    }

    public bool IsUnread { get => isUnread; set => Set(ref isUnread, value); }
    bool isUnread;
    public string Id { get; } = Guid.NewGuid().ToString();

    public bool CanUndo { get => canUndo; set => Set(ref canUndo, value); }
    bool canUndo;
    public bool IsUndone { get => isUndone; set => Set(ref isUndone, value); }
    bool isUndone;
}
