using System.Collections;
using Newtonsoft.Json.Linq;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace YMM4AIChatEdit.Core;

static class Voices
{
    static readonly string[] Spoken = ["Serif", "Hatsuon", "VoiceParameter", "CharacterName"];

    public static IEnumerable<Character> Characters()
    {
        var settings = PluginLoader.Settings.FirstOrDefault(s => s.GetType().Name == "CharacterSettings");
        return (settings?.GetType().GetProperty("Characters")?.GetValue(settings) as IEnumerable)?.OfType<Character>() ?? [];
    }

    public static Character Find(string name) => Characters().FirstOrDefault(c => c.Name == name)
        ?? throw new EditException($"{name} は登録されていません。使えるキャラ: {string.Join(", ", Characters().Select(c => c.Name))}");

    public static bool Changes(JObject patch) => patch.Properties().Any(p => Spoken.Contains(p.Name));

    public static async Task RecordAsync(VoiceItem item, int fps)
    {
        await item.CreateVoiceFileAsync();
        if (item.VoiceLength <= TimeSpan.Zero) throw new EditException($"「{item.Serif}」の音声を作れませんでした。{item.CharacterName} の声は {item.Character?.Voice?.API} を使っています。その音声ソフトが起動しているか、YMM4で普通に声を作れるかを確認してもらってください。");
        var rate = Math.Max(1, item.PlaybackRate2.GetValue(0, 1, fps)) / 100;
        item.Length = Math.Max(1, (int)Math.Ceiling((item.VoiceLength.TotalSeconds / rate + item.AdditionalTime) * fps));
    }

    public static async Task RefreshAsync(VoiceItem item, JObject patch, int fps)
    {
        if (patch.ContainsKey("Serif") && !patch.ContainsKey("Hatsuon")) await item.SerifToHatsuonAsync();
        item.ClearVoiceCache();
        var length = item.Length;
        await RecordAsync(item, fps);
        if (patch.ContainsKey("Length")) item.Length = length;
    }
}
