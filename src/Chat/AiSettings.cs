using System.IO;
using Newtonsoft.Json;
using YMM4AIChatEdit.Core;

namespace YMM4AIChatEdit.Chat;

public sealed record Choice(string Value, string Name, string Detail);

public sealed record UsageWindow(string Name, double Used, DateTime ResetsAt);

public sealed class AiSettings
{
    public const string Bypass = "bypassPermissions", Auto = "auto", Ask = "manual";

    public string Model { get; set; } = "";
    public string Effort { get; set; } = "";
    public string Permission { get; set; } = Ask;
    public string Density { get; set; } = "全力";
    public List<UsageWindow> Usage { get; set; } = [];
    public DateTime UsageAt { get; set; }

    public static Choice[] Models { get; } =
    [
        new("", "標準", "Claude Codeの設定どおり"), new("fable", "Fable", "一番賢い。使用量も一番多い"), new("opus", "Opus", "賢くて、凝った編集向き"),
        new("sonnet", "Sonnet", "速さと賢さのバランス型"), new("haiku", "Haiku", "一番速くて軽い。簡単な直しに"),
    ];
    public static Choice[] Efforts { get; } =
    [
        new("", "標準", "Claude Codeの設定どおり"), new("low", "低", "すぐ動く"), new("medium", "中", "ほどほどに考える"), new("high", "高", "よく考える"),
        new("xhigh", "最高", "かなり深く考える"), new("max", "限界", "時間も使用量も気にせず考える"),
    ];
    public static Choice[] Permissions { get; } =
    [
        new(Bypass, "バイパス", "何も聞かずに全部進めます。ファイルの削除やコマンドの実行も確認しません"),
        new(Auto, "おまかせ", "安全かどうかをClaude Codeが判断し、危ないものは止めます"),
        new(Ask, "毎回聞く", "ファイルの変更やコマンドの前に、パネルで確認します"),
    ];

    static string FilePath => Path.Combine(AppFolder.Root, "settings.json");

    public static AiSettings Load()
    {
        AiSettings? s = null;
        try { if (File.Exists(FilePath)) s = JsonConvert.DeserializeObject<AiSettings>(File.ReadAllText(FilePath)); }
        catch (JsonException) { }
        s ??= new AiSettings();
        if (!Models.Any(c => c.Value == s.Model)) s.Model = "";
        if (!Efforts.Any(c => c.Value == s.Effort)) s.Effort = "";
        if (!Permissions.Any(c => c.Value == s.Permission)) s.Permission = Ask;
        return s;
    }

    public void Save()
    {
        AppFolder.Sub();
        AppFolder.WriteText(FilePath, JsonConvert.SerializeObject(this, Formatting.Indented));
    }
}
