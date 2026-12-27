using System.IO;

namespace YMM4AIChatEdit.Core;

static partial class AppFolder
{
    public static string? TestFolder { get; } = FindTestFolder();
    static string? FindTestFolder()
    {
        string? folder = null;
        UseTestFolder(ref folder);
        return folder;
    }
    static partial void UseTestFolder(ref string? folder);

    public static string Root { get; } = Path.Combine(TestFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YMM4AIChatEdit");
    public static string Sub(params string[] names) => Directory.CreateDirectory(Path.Combine([Root, .. names])).FullName;

    public static void WriteText(string path, string text)
    {
        File.WriteAllText(path + ".tmp", text);
        File.Move(path + ".tmp", path, true);
    }
}
