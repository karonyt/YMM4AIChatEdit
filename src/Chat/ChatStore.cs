using System.IO;
using Newtonsoft.Json;

namespace YMM4AIChatEdit.Chat;

public enum EntryKind { User, Assistant, Edit, Error, Check }

public sealed class ChatEntry
{
    public EntryKind Kind { get; set; }
    public string Text { get; set; } = "";
    public DateTime Time { get; set; } = DateTime.Now;
    public List<string> Attachments { get; set; } = [];
    public List<YMM4AIChatEdit.Core.Issue> Issues { get; set; } = [];
}

public sealed class ChatLog
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Title { get; set; } = "新しいチャット";
    public DateTime Updated { get; set; } = DateTime.Now;
    public string? SessionId { get; set; }
    public List<ChatEntry> Entries { get; set; } = [];
}

public sealed class ChatStore(Guid projectId)
{
    const long CopyLimit = 30L * 1024 * 1024;

    readonly string root = Path.Combine(YMM4AIChatEdit.Core.AppFolder.Root, "chats", projectId.ToString("N"));

    public string FolderOf(ChatLog chat) => Directory.CreateDirectory(Path.Combine(root, chat.Id)).FullName;

    public List<ChatLog> LoadAll()
    {
        if (!Directory.Exists(root)) return [];
        var chats = new List<ChatLog>();
        foreach (var file in Directory.EnumerateFiles(root, "chat.json", SearchOption.AllDirectories))
        {
            try { if (JsonConvert.DeserializeObject<ChatLog>(File.ReadAllText(file)) is { } c) chats.Add(c); }
            catch (Exception e) when (e is JsonException or IOException) { }
        }
        return [.. chats.OrderByDescending(c => c.Updated)];
    }

    public void Save(ChatLog chat)
    {
        chat.Updated = DateTime.Now;
        var path = Path.Combine(FolderOf(chat), "chat.json");
        YMM4AIChatEdit.Core.AppFolder.WriteText(path, JsonConvert.SerializeObject(chat, Formatting.Indented));
    }

    public void Delete(ChatLog chat)
    {
        var folder = Path.Combine(root, chat.Id);
        if (Guid.TryParse(chat.Id, out _) && Directory.Exists(folder)) Directory.Delete(folder, true);
    }

    public string Attach(ChatLog chat, string source)
    {
        if (new FileInfo(source).Length > CopyLimit) return source;
        var folder = Directory.CreateDirectory(Path.Combine(FolderOf(chat), "files")).FullName;
        var name = Path.GetFileNameWithoutExtension(source);
        var ext = Path.GetExtension(source);
        var target = Path.Combine(folder, name + ext);
        for (var n = 2; File.Exists(target); n++) target = Path.Combine(folder, $"{name} ({n}){ext}");
        File.Copy(source, target);
        return target;
    }
}
