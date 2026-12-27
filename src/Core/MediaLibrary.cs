using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YukkuriMovieMaker.Project;

namespace YMM4AIChatEdit.Core;

public enum MediaKind { Image, Video, Audio }

public sealed class MediaLibrary(EditorHost host)
{
    sealed record Material(string Path, string Folder, string Key, MediaKind Kind, long Size);

    static readonly Dictionary<string, MediaKind> Kinds = new(StringComparer.OrdinalIgnoreCase);
    static readonly EnumerationOptions Deep = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 12, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
    const int MaxFiles = 200_000;

    static MediaLibrary()
    {
        foreach (var x in ".png .jpg .jpeg .gif .webp .bmp .tif .tiff".Split(' ')) Kinds[x] = MediaKind.Image;
        foreach (var x in ".mp4 .mov .avi .mkv .webm .wmv .m4v .flv .ts .mpg .mpeg".Split(' ')) Kinds[x] = MediaKind.Video;
        foreach (var x in ".wav .mp3 .ogg .flac .m4a .aac .wma .opus".Split(' ')) Kinds[x] = MediaKind.Audio;
    }

    readonly string settings = Path.Combine(AppFolder.Root, "materials.json");
    readonly HashSet<string> shared = new(StringComparer.OrdinalIgnoreCase);
    List<string>? folders;
    List<Material> index = [];
    DateTime indexedAt;

    public static MediaKind? KindOf(string path) => Kinds.TryGetValue(Path.GetExtension(path), out var k) ? k : null;

    public IReadOnlyList<string> Folders => folders ??= LoadFolders();

    IReadOnlyList<string> Searchable => Directory.Exists(OnlineMaterials.Folder) && !Folders.Contains(OnlineMaterials.Folder, StringComparer.OrdinalIgnoreCase) ? [.. Folders, OnlineMaterials.Folder] : Folders;

    List<string> LoadFolders()
    {
        try { return File.Exists(settings) ? JsonConvert.DeserializeObject<List<string>>(File.ReadAllText(settings)) ?? [] : []; }
        catch (JsonException) { return []; }
    }

    public void AddFolder(string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (Folders.Contains(folder, StringComparer.OrdinalIgnoreCase)) return;
        SaveFolders([.. Folders, folder]);
    }

    public JObject CreateFolder(string folder, IEnumerable<string> subfolders)
    {
        if (!Path.IsPathFullyQualified(folder)) throw new EditException("フォルダは C:\\ から始まる場所で指定してください。");
        try
        {
            var made = !Directory.Exists(folder);
            var root = Directory.CreateDirectory(folder).FullName;
            foreach (var s in subfolders)
            {
                var full = Path.GetFullPath(Path.Combine(root, s));
                if (!full.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new EditException($"「{s}」はこのフォルダの中ではありません。");
                Directory.CreateDirectory(full);
            }
            AddFolder(root);
            return new JObject { ["path"] = root, ["created"] = made, ["registered"] = new JArray(Folders) };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { throw new EditException("フォルダを作れませんでした: " + e.Message); }
    }

    public void RemoveFolder(string folder) => SaveFolders([.. Folders.Where(f => !f.Equals(folder, StringComparison.OrdinalIgnoreCase))]);

    void SaveFolders(List<string> list)
    {
        folders = list;
        indexedAt = default;
        AppFolder.Sub();
        AppFolder.WriteText(settings, JsonConvert.SerializeObject(list, Formatting.Indented));
    }

    public Func<bool> AllowAll { get; set; } = () => false;
    static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public void Share(IEnumerable<string> files) { lock (shared) shared.UnionWith(files.Select(Path.GetFullPath)); }

    public async Task<string> RequireAsync(string path)
    {
        try { path = Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { throw new EditException($"パスが正しくありません: {path}"); }
        bool known;
        lock (shared) known = shared.Contains(path);
        known = known || AllowAll() || path.StartsWith(Home + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || Searchable.Any(f => path.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            || await EditorHost.OnUi(() => Task.FromResult(host.RequireInfo().Scenes.Timelines.SelectMany(t => t.Items).OfType<IFileItem>()
                .SelectMany(i => i.GetFiles()).Any(f => path.Equals(f?.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase))));
        if (!known) throw new EditException("このファイルは見られません。見られるのは、ユーザーのフォルダの中、チャットで渡されたファイル、登録された素材フォルダの中、プロジェクトで使っている素材だけです。");
        if (!File.Exists(path)) throw new EditException($"ファイルが見つかりません: {path}");
        if (KindOf(path) is null) throw new EditException("画像・動画・音声ではないため中身を見られません。");
        return path;
    }

    static string Normalize(string s) => string.Concat(s.Normalize(NormalizationForm.FormKC).ToLowerInvariant().Select(c => c is >= 'ぁ' and <= 'ゖ' ? (char)(c + 0x60) : c));

    List<Material> Index()
    {
        if (DateTime.Now - indexedAt < TimeSpan.FromMinutes(1)) return index;
        var found = new List<Material>();
        foreach (var folder in Searchable.Where(Directory.Exists))
            foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*", Deep))
            {
                if (KindOf(f.Name) is not { } kind) continue;
                var relative = Path.GetRelativePath(folder, f.FullName);
                found.Add(new Material(f.FullName, Path.Combine(Path.GetFileName(folder), Path.GetDirectoryName(relative) ?? ""), Normalize(Path.GetFileName(folder) + "\\" + relative), kind, f.Length));
                if (found.Count >= MaxFiles) break;
            }
        (index, indexedAt) = (found, DateTime.Now);
        return found;
    }

    public Task<JObject> SearchAsync(JObject a) => Task.Run(() =>
    {
        if (Searchable.Count == 0) throw new EditException("素材フォルダがまだ登録されていません。search_online でネットから探すか、パネル上部の「素材」からフォルダを登録してもらってください。");
        var all = Index();
        var kind = (string?)a["kind"] is { } k ? Enum.Parse<MediaKind>(k, true) : (MediaKind?)null;
        var words = Normalize((string?)a["query"] ?? "").Split([' ', '　'], StringSplitOptions.RemoveEmptyEntries);
        var hits = all.Where(m => (kind is null || m.Kind == kind) && words.All(m.Key.Contains)).ToList();
        if (words.Length == 0 && a["folder"] is null)
            return new JObject
            {
                ["total"] = hits.Count, ["registered"] = new JArray(Searchable),
                ["folders"] = new JArray(hits.GroupBy(m => m.Folder).OrderBy(g => g.Key).Take(200).Select(g => new JObject
                {
                    ["folder"] = g.Key, ["path"] = Path.GetDirectoryName(g.First().Path),
                    ["count"] = JObject.FromObject(g.GroupBy(m => m.Kind).ToDictionary(x => x.Key.ToString().ToLowerInvariant(), x => x.Count())),
                })),
            };
        if ((string?)a["folder"] is { } folder) hits = [.. hits.Where(m => m.Path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))];
        var ordered = hits.OrderByDescending(m => words.Count(w => Normalize(Path.GetFileName(m.Path)).Contains(w))).ThenBy(m => m.Path);
        return new JObject
        {
            ["total"] = hits.Count,
            ["files"] = new JArray(ordered.Skip((int?)a["offset"] ?? 0).Take((int?)a["limit"] ?? 60).Select(m => new JObject { ["path"] = m.Path, ["kind"] = m.Kind.ToString().ToLowerInvariant(), ["kb"] = m.Size / 1024 })),
        };
    });

    public Task<int> CountAsync() => Task.Run(() => Index().Count);
}
