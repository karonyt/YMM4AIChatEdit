using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace YMM4AIChatEdit.Core;

public sealed record OnlineItem(string Site, string Kind, string Title, string Creator, string License, string LicenseUrl, string Page, string Url, string Extension)
{
    public double? Seconds { get; init; }
    public string? Size { get; init; }
    public string? Thumbnail { get; init; }
    public string? Note { get; init; }
    public string? FileName { get; init; }
    public bool Manual => FileName is not null;
    public bool NeedsCredit => License.StartsWith("CC BY", StringComparison.Ordinal);
}

public sealed partial class OnlineMaterials(EditorHost host)
{
    public const string Openverse = "Openverse", Commons = "Wikimedia Commons", Irasutoya = "いらすとや", SoundLab = "効果音ラボ", Maou = "魔王魂";
    public const int IrasutoyaLimit = 20;

    static readonly string[] Hosts = ["cdn.freesound.org", "live.staticflickr.com", "upload.wikimedia.org", "thumb.wikimedia.org", "blogger.googleusercontent.com", "api.openverse.org"];
    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All }) { Timeout = Timeout.InfiniteTimeSpan };
    static readonly Dictionary<string, string> KindFolders = new() { ["sound"] = "効果音", ["music"] = "BGM", ["illustration"] = "イラスト", ["photo"] = "写真", ["video"] = "動画" };

    static OnlineMaterials() => Http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "material-search/1.0 (desktop video editing helper)");

    public static string Folder { get; } = Path.Combine(AppFolder.TestFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "YMM4ネット素材");
    static string CreditFile => Path.Combine(Folder, "credits.json");
    static string OffFile => Path.Combine(AppFolder.Root, "online-off");

    readonly Dictionary<string, OnlineItem> found = [];
    readonly object gate = new();

    public Func<string, string, string?, string?, CancellationToken, Task<bool>> Ask { get; set; } = (_, _, _, _, _) => Task.FromResult(false);
    public Func<CancellationToken> Cancel { get; set; } = () => default;
    public Func<bool> SkipAsking { get; set; } = () => false;
    public Action<string> Progress { get; set; } = _ => { };

    public bool Enabled
    {
        get => !File.Exists(OffFile);
        set { if (value) File.Delete(OffFile); else { AppFolder.Sub(); File.WriteAllText(OffFile, ""); } }
    }


    public async Task<JArray> SearchAsync(JObject a)
    {
        if (!Enabled) throw new EditException("ユーザーが「ネットの素材も使う」をオフにしています。");
        var kind = (string)a["kind"]!;
        if (!KindFolders.ContainsKey(kind)) throw new EditException("kind は sound, music, illustration, photo, video のどれかです。");
        string ja = ((string?)a["ja"] ?? "").Trim(), en = ((string?)a["en"] ?? "").Trim();
        if (ja.Length == 0 && en.Length == 0) throw new EditException("ja（日本語）と en（英語）で探す言葉を指定してください。");
        var token = Cancel();
        List<(string Site, Func<Task<List<OnlineItem>>> Run)> sites = [];
        if (ja.Length > 0 && kind == "sound") sites.Add((SoundLab, () => SoundLabAsync(ja, token)));
        if (ja.Length > 0 && kind is "sound" or "music") sites.Add((Maou, () => MaouAsync(kind, ja, token)));
        if (ja.Length > 0 && kind == "illustration") sites.Add((Irasutoya, () => IrasutoyaAsync(ja, token)));
        if (en.Length > 0 && kind != "video") sites.Add((Openverse, () => OpenverseAsync(kind, en, token)));
        if (en.Length > 0 && kind is "photo" or "video") sites.Add((Commons, () => CommonsAsync(kind, en, token)));

        var problems = new JObject();
        async Task<List<OnlineItem>> Ask((string Site, Func<Task<List<OnlineItem>>> Run) s)
        {
            try { return await CachedAsync($"{s.Site}|{kind}|{(s.Site is Openverse or Commons ? en : ja)}", s.Run); }
            catch (Exception e) when (e is EditException or HttpRequestException or JsonException || e is OperationCanceledException && !token.IsCancellationRequested)
            {
                lock (problems) problems[s.Site] = e is OperationCanceledException ? "時間内に返事がありませんでした。" : e.Message;
                return [];
            }
        }
        List<List<OnlineItem>> lists = [.. await Task.WhenAll(sites.Select(Ask))];
        if (en.Length > 0 && kind is "sound" or "music" && lists.Sum(l => l.Count(i => !i.Manual)) < 3) lists.Add(await Ask((Commons, () => CommonsAsync(kind, en, token))));
        var limit = Math.Clamp((int?)a["limit"] ?? 8, 1, 12);
        List<(string Id, OnlineItem Item)> hits;
        lock (gate) hits = [.. lists.SelectMany(l => l.Take(limit)).Select(i =>
        {
            var known = found.FirstOrDefault(x => x.Value.Url == i.Url).Key;
            var id = known ?? $"n{found.Count + 1}";
            found[id] = i;
            return (id, i);
        })];
        var content = new JArray();
        if (kind is "illustration" or "photo" or "video" && hits.Count > 0 && await ThumbnailsAsync(hits, token) is { } sheet)
            content.Add(new JObject { ["type"] = "image", ["mimeType"] = "image/jpeg", ["data"] = Convert.ToBase64String(sheet) });
        var result = new JObject
        {
            ["results"] = new JArray(hits.Select(h =>
            {
                var o = new JObject { ["id"] = h.Id, ["site"] = h.Item.Site, ["title"] = h.Item.Title, ["by"] = h.Item.Creator, ["license"] = h.Item.License };
                if (h.Item.NeedsCredit) o["creditRequired"] = true;
                if (h.Item.Manual) o["userMustClickDownload"] = true;
                if (h.Item.Seconds is { } s) o["seconds"] = Math.Round(s, 1);
                if (h.Item.Size is { } size) o["size"] = size;
                if (h.Item.Note is { Length: > 0 } note) o["note"] = note;
                return o;
            })),
        };
        if (problems.Count > 0) result["unavailable"] = problems;
        content.Add(new JObject { ["type"] = "text", ["text"] = result.ToString(Formatting.None) });
        return content;
    }

    static async Task<List<OnlineItem>> CachedAsync(string key, Func<Task<List<OnlineItem>>> run)
    {
        var file = Path.Combine(AppFolder.Sub("online"), Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("v1|" + key.ToLowerInvariant())))[..24] + ".json");
        try
        {
            if (File.Exists(file) && DateTime.Now - File.GetLastWriteTime(file) < TimeSpan.FromDays(7) && JsonConvert.DeserializeObject<List<OnlineItem>>(await File.ReadAllTextAsync(file)) is { } old) return old;
        }
        catch (JsonException) { }
        var items = await run();
        AppFolder.WriteText(file, JsonConvert.SerializeObject(items));
        return items;
    }

    static async Task<string> TextAsync(string url, string site, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await Http.GetAsync(url, limit.Token);
        if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new EditException(site == Openverse ? "今日の検索回数の上限（登録なしで1日10回）に達しました。" : "混み合っているため、今は検索できません。");
        if (!response.IsSuccessStatusCode) throw new EditException($"検索できませんでした（{(int)response.StatusCode}）。");
        return Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync(limit.Token));
    }

    static async Task<List<OnlineItem>> OpenverseAsync(string kind, string words, CancellationToken token)
    {
        var audio = kind is "sound" or "music";
        var filter = kind switch { "music" => "&length=medium,long", "illustration" => "&category=illustration", "photo" => "&category=photograph", _ => "" };
        var json = JObject.Parse(await TextAsync($"https://api.openverse.org/v1/{(audio ? "audio" : "images")}/?q={Uri.EscapeDataString(words)}&license=cc0,pdm,by&page_size=20{filter}", Openverse, token));
        var items = new List<OnlineItem>();
        foreach (var r in (JArray?)json["results"] ?? [])
        {
            var url = (string?)r["url"] ?? "";
            if (!Allowed(url)) continue;
            var license = (string?)r["license"] switch { "cc0" => "CC0", "pdm" => "パブリックドメイン", "by" => $"CC BY {(string?)r["license_version"]}".Trim(), _ => null };
            if (license is null) continue;
            var extension = Path.GetExtension(new Uri(url).AbsolutePath).ToLowerInvariant();
            items.Add(new OnlineItem(Openverse, kind, Plain((string?)r["title"]), Plain((string?)r["creator"]), license, (string?)r["license_url"] ?? "", (string?)r["foreign_landing_url"] ?? "", url, extension)
            {
                Seconds = audio && (double?)r["duration"] is { } ms ? ms / 1000 : null,
                Size = audio ? null : $"{r["width"]}x{r["height"]}",
                Thumbnail = audio ? null : (string?)r["thumbnail"],
                Note = string.Join(", ", (r["tags"] as JArray ?? []).Take(8).Select(t => (string?)t["name"])),
            });
        }
        return items;
    }

    static async Task<List<OnlineItem>> CommonsAsync(string kind, string words, CancellationToken token)
    {
        var type = kind switch { "photo" => "bitmap", "video" => "video", _ => "audio" };
        var url = "https://commons.wikimedia.org/w/api.php?action=query&format=json&generator=search&gsrnamespace=6&gsrlimit=30&prop=videoinfo&viprop=url%7Csize%7Cmime%7Cextmetadata%7Cderivatives&viurlwidth=400"
            + "&viextmetadatafilter=LicenseShortName%7CLicense%7CArtist%7CLicenseUrl%7CRestrictions&gsrsearch=" + Uri.EscapeDataString($"filetype:{type} {words}");
        JObject json;
        for (var attempt = 0; ; attempt++)
        {
            json = JObject.Parse(await TextAsync(url, Commons, token));
            if (json["error"] is not { } error) break;
            if (attempt >= 2 || (string?)error["code"] != "cirrussearch-too-busy-error") throw new EditException("混み合っているため、今は検索できません。");
            await Task.Delay(TimeSpan.FromSeconds(4 * (attempt + 1)), token);
        }
        var items = new List<OnlineItem>();
        foreach (var p in (json["query"]?["pages"] as JObject)?.Properties().Select(x => x.Value).OrderBy(p => (int?)p["index"] ?? 0) ?? Enumerable.Empty<JToken>())
        {
            if (p["videoinfo"]?[0] is not JObject info) continue;
            string Meta(string name) => info["extmetadata"]?[name]?["value"]?.ToString() ?? "";
            var code = Meta("License").ToLowerInvariant();
            var license = code.StartsWith("cc0") ? "CC0" : code.StartsWith("pd") || Meta("LicenseShortName") == "Public domain" ? "パブリックドメイン"
                : code.StartsWith("cc-by-") && !code.Contains("sa") && !code.Contains("nc") && !code.Contains("nd") ? Meta("LicenseShortName") : null;
            if (license is null) continue;
            var (source, size) = Pick(kind, info);
            if (source is null || !Allowed(source)) continue;
            items.Add(new OnlineItem(Commons, kind, Path.GetFileNameWithoutExtension(((string?)p["title"] ?? "").Replace("File:", "")), Plain(Meta("Artist")), license, Meta("LicenseUrl"),
                (string?)info["descriptionurl"] ?? "", source, Path.GetExtension(new Uri(source).AbsolutePath).ToLowerInvariant())
            {
                Seconds = kind == "photo" ? null : (double?)info["duration"], Size = size, Thumbnail = kind is "sound" or "music" ? null : (string?)info["thumburl"],
                Note = Meta("Restrictions") is { Length: > 0 } r ? "別の権利に注意: " + r : null,
            });
        }
        return items;
    }

    static (string? Url, string? Size) Pick(string kind, JObject info)
    {
        var original = ((string?)info["url"])?.Split('?')[0];
        var made = (info["derivatives"] as JArray ?? []).OfType<JObject>().Select(d => (Url: ((string?)d["src"] ?? "").Split('?')[0], Height: (int?)d["height"] ?? 0, Width: (int?)d["width"] ?? 0)).ToList();
        if (kind == "video")
        {
            var best = made.Where(d => d.Url.EndsWith(".webm") && Math.Min(d.Height, d.Width) <= 1080).OrderByDescending(d => d.Height * d.Width).FirstOrDefault();
            return best.Url is { Length: > 0 } ? (best.Url, $"{best.Width}x{best.Height}") : original?.EndsWith(".webm") == true ? (original, $"{info["width"]}x{info["height"]}") : (null, null);
        }
        if (kind is "sound" or "music") return (made.Select(d => d.Url).FirstOrDefault(u => u.EndsWith(".mp3")) ?? original, null);
        return (original, $"{info["width"]}x{info["height"]}");
    }

    static async Task<List<OnlineItem>> IrasutoyaAsync(string words, CancellationToken token)
    {
        var json = JObject.Parse(await TextAsync("https://www.irasutoya.com/feeds/posts/default?alt=json&max-results=10&q=" + Uri.EscapeDataString(words), Irasutoya, token));
        var items = new List<OnlineItem>();
        foreach (var e in json["feed"]?["entry"] as JArray ?? [])
        {
            var page = (string?)(e["link"] as JArray ?? []).FirstOrDefault(l => (string?)l["rel"] == "alternate")?["href"] ?? "";
            var body = (string?)e["content"]?["$t"] ?? "";
            var pictures = IrasutoyaPicture().Matches(body).Where(m => Allowed(m.Groups[1].Value)).ToList();
            foreach (var m in pictures.Take(4))
            {
                var alt = WebUtility.HtmlDecode(m.Groups[2].Value);
                items.Add(new OnlineItem(Irasutoya, "illustration", alt.Length > 0 ? alt : Plain((string?)e["title"]?["$t"]), Irasutoya, "いらすとや利用規約", "https://www.irasutoya.com/p/terms.html", page, m.Groups[1].Value, Path.GetExtension(new Uri(m.Groups[1].Value).AbsolutePath).ToLowerInvariant())
                { Thumbnail = m.Groups[3].Value });
            }
        }
        return items;
    }

    static async Task<List<OnlineItem>> SoundLabAsync(string words, CancellationToken token)
    {
        var page = "https://soundeffect-lab.info/sound/search.php?s=" + Uri.EscapeDataString(words);
        return [.. SoundLabRow().Matches(await TextAsync(page, SoundLab, token)).Select(m => new OnlineItem(SoundLab, "sound", Plain(m.Groups[1].Value), SoundLab, "効果音ラボ利用規約", "https://soundeffect-lab.info/agreement/", page, "https://soundeffect-lab.info" + m.Groups[3].Value, ".mp3")
        { FileName = WebUtility.HtmlDecode(m.Groups[4].Value), Note = Plain(m.Groups[2].Value) })];
    }

    static async Task<List<OnlineItem>> MaouAsync(string kind, string words, CancellationToken token)
    {
        var html = await TextAsync("https://maou.audio/search.php?q=" + Uri.EscapeDataString(words), Maou, token);
        var items = new List<OnlineItem>();
        foreach (var row in html.Split("<li class=\"brow\"").Skip(1))
        {
            var file = MaouFile().Match(row);
            var title = MaouTitle().Match(row);
            if (!file.Success || !title.Success || file.Groups[1].Value.StartsWith("se_") != (kind == "sound")) continue;
            var length = MaouLength().Match(row);
            items.Add(new OnlineItem(Maou, kind, Plain(title.Groups[1].Value), "魔王魂 / 森田交一", "魔王魂利用規約", "https://maou.audio/rule/", $"https://maou.audio/{file.Groups[1].Value}/", "https://maou.audio" + file.Value, ".mp3")
            { FileName = file.Groups[2].Value, Seconds = length.Success ? int.Parse(length.Groups[1].Value) * 60 + int.Parse(length.Groups[2].Value) : null });
        }
        return items;
    }

    async Task<byte[]?> ThumbnailsAsync(List<(string Id, OnlineItem Item)> hits, CancellationToken token)
    {
        var cells = await Task.WhenAll(hits.Where(h => Allowed(h.Item.Thumbnail)).Take(24).Select(async h =>
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(20));
                using var response = await Http.GetAsync(h.Item.Thumbnail, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 8_000_000) return null;
                using var stream = new MemoryStream(await response.Content.ReadAsByteArrayAsync(limit.Token));
                var image = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                image.Freeze();
                return new MediaReader.Cell(image, $"{h.Id}  {h.Item.Title}");
            }
            catch (Exception e) when (e is HttpRequestException or NotSupportedException or FileFormatException or COMException || e is OperationCanceledException && !token.IsCancellationRequested) { return null; }
        }));
        var ok = cells.OfType<MediaReader.Cell>().ToList();
        return ok.Count == 0 ? null : await EditorHost.OnUi(() => Task.FromResult(MediaReader.Sheet(ok)));
    }


    public async Task<JObject> GetAsync(JObject a)
    {
        if (!Enabled) throw new EditException("ユーザーが「ネットの素材も使う」をオフにしています。");
        List<(string Id, OnlineItem Item)> items;
        lock (gate) items = [.. ((JArray)a["ids"]!).Select(x => (string)x!).Distinct().Select(id => (id, found.GetValueOrDefault(id) ?? throw new EditException($"{id} が見つかりません。search_online で探し直してください。")))];
        if (items.Count is 0 or > 20) throw new EditException("1回に取り込めるのは1〜20個です。");
        var token = Cancel();
        var files = new JArray();
        var failed = new JObject();
        var done = 0;
        foreach (var (id, item) in items.Where(i => !i.Item.Manual))
        {
            Progress($"素材を取り込んでいます {++done}/{items.Count}");
            try { files.Add(Describe(id, item, await DownloadAsync(item, token))); }
            catch (Exception e) when (e is EditException or HttpRequestException or IOException) { failed[id] = e.Message; }
        }
        var manual = items.Where(i => i.Item.Manual).ToList();
        if (manual.Count > 0) await ReceiveAsync(manual, files, failed, token);
        var result = new JObject { ["files"] = files };
        if (failed.Count > 0) result["failed"] = failed;
        if (items.Any(i => i.Item.Site == Irasutoya))
        {
            var used = (await UsedAsync()).Count(c => c.Site == Irasutoya);
            result["irasutoya"] = $"このプロジェクトで使用中のいらすとやは{used}点。収益化する動画は、サムネイルも含めて1本20点まで。";
        }
        return result;
    }

    static JObject Describe(string id, OnlineItem item, string path) => new() { ["id"] = id, ["path"] = path, ["title"] = item.Title, ["creditRequired"] = item.NeedsCredit };

    static string TargetPath(OnlineItem item)
    {
        var name = string.Concat(item.Title.Select(c => Path.GetInvalidFileNameChars().Contains(c) || char.IsControl(c) ? '_' : c)).Trim(' ', '.');
        if (name.Length == 0) name = "素材";
        if (name.Length > 60) name = name[..60].Trim();
        var mark = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(item.Url)))[..6].ToLowerInvariant();
        var folder = Directory.CreateDirectory(Path.Combine(Folder, KindFolders[item.Kind])).FullName;
        return Path.Combine(folder, $"{name}_{mark}{item.Extension}");
    }

    async Task<string> DownloadAsync(OnlineItem item, CancellationToken token)
    {
        if (!Allowed(item.Url)) throw new EditException("この場所からは取り込めません。");
        if (MediaLibrary.KindOf("x" + item.Extension) is null) throw new EditException($"{item.Extension} は扱えない形式です。");
        var path = TargetPath(item);
        if (File.Exists(path)) { Remember(item, path); return path; }
        var limit = (item.Kind == "video" ? 400L : 60L) << 20;
        var part = path + ".part";
        try
        {
            using var response = await Http.GetAsync(item.Url, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode) throw new EditException($"ダウンロードできませんでした（{(int)response.StatusCode}）。");
            if (response.Content.Headers.ContentLength > limit) throw new EditException($"大きすぎます（{response.Content.Headers.ContentLength >> 20}MB）。");
            await using (var input = await response.Content.ReadAsStreamAsync(token))
            await using (var output = File.Create(part))
            {
                var buffer = new byte[1 << 16];
                long done = 0;
                for (int n; (n = await input.ReadAsync(buffer, token)) > 0;)
                {
                    if (done == 0 && !LooksRight(buffer.AsSpan(0, n), item.Extension)) throw new EditException("中身が素材のファイルではありませんでした。");
                    if ((done += n) > limit) throw new EditException("大きすぎるため中止しました。");
                    await output.WriteAsync(buffer.AsMemory(0, n), token);
                }
                if (done == 0) throw new EditException("中身が空でした。");
            }
            File.Move(part, path, true);
        }
        finally { File.Delete(part); }
        Remember(item, path);
        return path;
    }

    async Task ReceiveAsync(List<(string Id, OnlineItem Item)> items, JArray files, JObject failed, CancellationToken token)
    {
        var waiting = new List<(string Id, OnlineItem Item)>();
        foreach (var (id, item) in items)
            if (File.Exists(TargetPath(item))) files.Add(Describe(id, item, TargetPath(item)));
            else waiting.Add((id, item));
        if (waiting.Count == 0) return;
        var list = string.Join("\n", waiting.Select(w => $"・{w.Item.Site}「{w.Item.Title}」{(w.Item.Note is { Length: > 0 } n ? $"（{n}）" : "")}"));
        if (!SkipAsking() && !await Ask($"{waiting.Count}つの素材のページを開きます", $"{list}\n\nこのサイトはAIによるダウンロードを断っているため、開いたページで上の素材のダウンロードボタンを押してください。届いたファイルは自動で受け取ります。", "ページを開く", "使わない", token))
        {
            foreach (var (id, _) in waiting) failed[id] = "ユーザーが見送りました。";
            return;
        }
        var inbox = AppFolder.TestFolder is { } test ? Directory.CreateDirectory(Path.Combine(test, "downloads")).FullName : DownloadsFolder();
        foreach (var page in waiting.Select(w => w.Item.Page).Distinct()) OpenPage(page);
        var until = DateTime.Now.AddMinutes(10);
        var total = waiting.Count;
        var reason = "10分以内に届きませんでした。ダウンロードした場所が違う時は、そのファイルをチャットに渡してもらってください。";
        using var received = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<bool> Guide() => Ask("ブラウザーでダウンロードボタンを押してください", $"{list}\n\n届くと自動で先へ進みます。別の場所に保存した時は「待たずに進む」を押して、後でファイルをここに渡してください。", "ページをもう一度開く", "待たずに進む", received.Token);
        var guide = Guide();
        while (waiting.Count > 0 && DateTime.Now < until)
        {
            if (guide.IsCompleted)
            {
                if (!await guide) { reason = "ユーザーが待たずに進むことを選びました。"; break; }
                foreach (var page in waiting.Select(w => w.Item.Page).Distinct()) OpenPage(page);
                guide = Guide();
            }
            Progress($"ダウンロードを待っています {total - waiting.Count}/{total}　次：{waiting[0].Item.Site}「{waiting[0].Item.Title}」");
            foreach (var w in waiting.ToList())
            {
                if (Arrived(inbox, w.Item) is not { } file) continue;
                var path = TargetPath(w.Item);
                try { File.Copy(file, path, true); }
                catch (IOException) { continue; }
                Remember(w.Item, path);
                files.Add(Describe(w.Id, w.Item, path));
                waiting.Remove(w);
            }
            await Task.Delay(700, token);
        }
        received.Cancel();
        await guide;
        foreach (var (id, _) in waiting) failed[id] = reason;
    }

    static string? Arrived(string inbox, OnlineItem item)
    {
        var name = Path.GetFileNameWithoutExtension(item.FileName!);
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !Directory.Exists(inbox)) return null;
        return new DirectoryInfo(inbox).EnumerateFiles("*" + item.Extension)
            .Where(f => Regex.IsMatch(Path.GetFileNameWithoutExtension(f.Name), "^" + Regex.Escape(name) + @"( ?\(\d+\))?$") && f.Length > 500)
            .OrderByDescending(f => f.LastWriteTime).FirstOrDefault(f => IsComplete(f.FullName, item.Extension))?.FullName;
    }

    static bool IsComplete(string path, string extension)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var head = new byte[64];
            return LooksRight(head.AsSpan(0, stream.Read(head)), extension);
        }
        catch (IOException) { return false; }
    }

    static void OpenPage(string url)
    {
        var uri = new Uri(url);
        if (uri.Scheme != "https" || uri.Host is not ("soundeffect-lab.info" or "maou.audio")) throw new EditException("このページは開けません。");
        if (AppFolder.TestFolder is { } test) { File.AppendAllText(Path.Combine(test, "opened.txt"), url + "\n"); return; }
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
    }

    static string DownloadsFolder()
    {
        var hr = SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out var p);
        try { return hr == 0 ? Marshal.PtrToStringUni(p)! : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"); }
        finally { Marshal.FreeCoTaskMem(p); }
    }

    [DllImport("shell32.dll")]
    static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);


    public sealed record Credit(string File, string Site, string Title, string Creator, string License, string LicenseUrl, string Page);

    static List<Credit> LoadCredits()
    {
        try { return File.Exists(CreditFile) ? JsonConvert.DeserializeObject<List<Credit>>(File.ReadAllText(CreditFile)) ?? [] : []; }
        catch (JsonException) { return []; }
    }

    void Remember(OnlineItem item, string path)
    {
        lock (gate)
        {
            var name = Path.GetFileName(path);
            var all = LoadCredits().Where(c => c.File != name).Append(new Credit(name, item.Site, item.Title, item.Creator, item.License, item.LicenseUrl, item.Page)).ToList();
            AppFolder.WriteText(CreditFile, JsonConvert.SerializeObject(all, Formatting.Indented));
        }
    }

    async Task<List<Credit>> UsedAsync()
    {
        var names = await EditorHost.OnUi(() => Task.FromResult(host.RequireInfo().Scenes.Timelines.SelectMany(t => t.Items).SelectMany(i => i.GetFiles())
            .Where(f => !string.IsNullOrEmpty(f)).Select(f => Path.GetFileName(f)).ToHashSet(StringComparer.OrdinalIgnoreCase)));
        lock (gate) return [.. LoadCredits().Where(c => names.Contains(c.File))];
    }

    public async Task<JObject> CreditsAsync()
    {
        var used = await UsedAsync();
        var required = used.Where(c => c.License.StartsWith("CC BY", StringComparison.Ordinal)).ToList();
        var text = new StringBuilder();
        if (required.Count > 0)
        {
            text.AppendLine("■ 使用素材");
            foreach (var c in required) text.AppendLine($"「{c.Title}」 {c.Creator}（{c.License}）").AppendLine(c.Page).AppendLine($"ライセンス：{c.LicenseUrl}");
            text.AppendLine("※長さ・音量・色などを加工して使用しています。");
        }
        if (used.Any(c => c.Site == Maou)) text.AppendLine("音楽：魔王魂");
        var illustrations = used.Count(c => c.Site == Irasutoya);
        var result = new JObject { ["online"] = used.Count, ["required"] = required.Count, ["text"] = text.ToString().TrimEnd(), ["irasutoya"] = illustrations };
        if (illustrations > IrasutoyaLimit) result["warning"] = $"いらすとやを{illustrations}点使っています。収益化する動画で無料なのは、サムネイルも含めて1本{IrasutoyaLimit}点までです。";
        return result;
    }


    static bool Allowed(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https" && u.IsDefaultPort && Hosts.Contains(u.Host, StringComparer.OrdinalIgnoreCase);

    static bool LooksRight(ReadOnlySpan<byte> b, string extension)
    {
        bool At(ReadOnlySpan<byte> data, int at, string text) => data.Length >= at + text.Length && Encoding.Latin1.GetString(data.Slice(at, text.Length)) == text;
        return extension switch
        {
            ".png" => At(b, 0, "\u0089PNG"),
            ".jpg" or ".jpeg" => At(b, 0, "\u00FF\u00D8\u00FF"),
            ".gif" => At(b, 0, "GIF8"),
            ".webp" => At(b, 0, "RIFF") && At(b, 8, "WEBP"),
            ".tif" or ".tiff" => At(b, 0, "II*") || At(b, 0, "MM"),
            ".mp3" => At(b, 0, "ID3") || b.Length > 1 && b[0] == 0xFF && (b[1] & 0xE0) == 0xE0,
            ".ogg" or ".opus" => At(b, 0, "OggS"),
            ".flac" => At(b, 0, "fLaC"),
            ".wav" => At(b, 0, "RIFF") && At(b, 8, "WAVE"),
            ".webm" or ".mkv" => b.Length > 3 && b[0] == 0x1A && b[1] == 0x45 && b[2] == 0xDF && b[3] == 0xA3,
            ".mp4" or ".m4a" or ".mov" => At(b, 4, "ftyp"),
            _ => false,
        };
    }

    static string Plain(string? html)
    {
        var text = Spaces().Replace(WebUtility.HtmlDecode(Tag().Replace(html ?? "", " ")), " ").Trim();
        return text.Length > 120 ? text[..120] + "…" : text;
    }

    [GeneratedRegex("<[^>]+>")] private static partial Regex Tag();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex("<a href=\"([^\"]+\\.(?:png|jpg|jpeg|gif))\"[^>]*><img alt=\"([^\"]*)\"[^>]*src=\"([^\"]+)\"", RegexOptions.IgnoreCase)] private static partial Regex IrasutoyaPicture();
    [GeneratedRegex("<li><span>([^<]+)</span>([^<]*)<a href=\"(/sound/[^\"]+\\.mp3)\" download=\"([^\"]+)\"")] private static partial Regex SoundLabRow();
    [GeneratedRegex("/dl/([A-Za-z0-9_-]+)/([A-Za-z0-9_-]+\\.mp3)")] private static partial Regex MaouFile();
    [GeneratedRegex("data-share-title=\"([^\"]+)\"")] private static partial Regex MaouTitle();
    [GeneratedRegex("brow__len[^>]*>(\\d+):(\\d+)<")] private static partial Regex MaouLength();
}
