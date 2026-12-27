using System.IO;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;
using YmmJson = YukkuriMovieMaker.Json.Json;

namespace YMM4AIChatEdit.Core;

static class ProjectBackup
{
    const int Keep = 30;

    public static string Folder { get; } = Path.Combine(AppFolder.Root, "backups");

    public static void Save(TimelineToolInfo info, IEnumerable<Character> characters)
    {
        var id = info.Scenes.Timelines.FirstOrDefault()?.ID ?? info.Timeline.ID;
        var folder = Directory.CreateDirectory(Path.Combine(Folder, id.ToString("N"))).FullName;
        var selected = Math.Max(0, info.Scenes.Timelines.IndexOf(info.Timeline));
        var project = new Project(selected, info.Scenes, "", "", []) { Characters = [.. characters] };
        YmmJson.Save(project, Path.Combine(folder, $"{DateTime.Now:yyyy-MM-dd HH-mm-ss-fff}.ymmp"));
        foreach (var old in new DirectoryInfo(folder).GetFiles("*.ymmp").OrderByDescending(f => f.Name).Skip(Keep)) old.Delete();
    }
}
