using System.Diagnostics;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YMM4AIChatEdit.Core;

namespace YMM4AIChatEdit.Chat;

public abstract record ChatEvent;
public sealed record TextStarted : ChatEvent;
public sealed record TextDelta(string Text) : ChatEvent;
public sealed record ToolStarted(string Id, string Name, JObject Input) : ChatEvent;
public sealed record ToolFinished(string Id, bool IsError, string Text) : ChatEvent;
public sealed record SessionStarted(string SessionId) : ChatEvent;
public sealed record FollowUpReceived(string Id) : ChatEvent;
public sealed record UsageReported(List<UsageWindow> Windows) : ChatEvent;
public sealed record PermissionRequest(string Tool, string Title, string Detail, JArray Suggestions, CancellationToken Withdrawn);
public enum PermissionAnswer { Deny, Allow, AllowFromNow }
public sealed record TurnFinished(string? SessionId, string? Error) : ChatEvent;

public sealed class ClaudeSession(McpServer server, AiSettings settings)
{
    public Func<PermissionRequest, Task<PermissionAnswer>> Permit { get; set; } = _ => Task.FromResult(PermissionAnswer.Deny);
    public List<JObject> Grants { get; init; } = [];

    const string Unusable = "AskUserQuestion,EnterPlanMode,ExitPlanMode,ScheduleWakeup,CronCreate,CronDelete,CronList";

    readonly SemaphoreSlim writing = new(1, 1);
    readonly Dictionary<string, CancellationTokenSource> asking = [];

    static readonly string[] ImageTypes = [".png", ".jpg", ".jpeg", ".gif", ".webp"];
    const long InlineImageLimit = 4L * 1024 * 1024;

    StreamWriter? input;
    Action? kill;
    string folder = "";
    readonly HashSet<string> unread = [];

    public void Kill() => kill?.Invoke();

    public async Task SendMoreAsync(string id, string text, IReadOnlyList<string> files)
    {
        if (input is not { } writer) return;
        unread.Add(id);
        var message = UserMessage(text, files, folder);
        message["uuid"] = id;
        if (!await WriteAsync(writer, message)) unread.Remove(id);
    }

    static string Prompt
    {
        get
        {
            using var reader = new StreamReader(typeof(ClaudeSession).Assembly.GetManifestResourceStream("Prompt.md")!, Encoding.UTF8);
            return reader.ReadToEnd();
        }
    }

    public async Task RunAsync(string text, IReadOnlyList<string> files, string folder, string? sessionId, Action<ChatEvent> emit, CancellationToken token)
    {
        var config = Path.Combine(folder, $"connect-{Guid.NewGuid():N}.json");
        foreach (var old in Directory.GetFiles(folder, "connect-*.json")) File.Delete(old);
        await File.WriteAllTextAsync(config, new JObject
        {
            ["mcpServers"] = new JObject { ["ymm4"] = new JObject { ["type"] = "http", ["url"] = server.Url, ["headers"] = new JObject { ["Authorization"] = "Bearer " + server.Token } } },
        }.ToString(), token);
        try
        {
            var info = new ProcessStartInfo(ClaudeSetup.Find() ?? throw new EditException("Claude Codeが見つかりません。"))
            {
                WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var a in new[] { "-p", "--input-format=stream-json", "--output-format=stream-json", "--replay-user-messages", "--verbose", "--include-partial-messages",
                "--mcp-config=" + config, "--disallowedTools=" + Unusable, "--permission-prompts=host", "--permission-prompt-tool=stdio", "--permission-mode=" + Mode(),
                "--add-dir=" + Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "--settings=" + Settings().ToString(Formatting.None),
                "--system-prompt-snapshot=off", "--append-system-prompt=" + Prompt }) info.ArgumentList.Add(a);
            if (settings.Model.Length > 0) info.ArgumentList.Add("--model=" + settings.Model);
            if (settings.Effort.Length > 0) info.ArgumentList.Add("--effort=" + settings.Effort);
            info.Environment["CLAUDE_CODE_DISABLE_BACKGROUND_TASKS"] = "1";
            if (sessionId is not null) info.ArgumentList.Add("--resume=" + sessionId);

            using var process = Process.Start(info) ?? throw new EditException("Claude Codeを起動できませんでした。");
            kill = () => { try { process.Kill(true); } catch (InvalidOperationException) { } };
            using var stop = token.Register(kill);
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            this.folder = folder;
            await WriteAsync(process.StandardInput, UserMessage(text, files, folder));
            input = process.StandardInput;

            var finished = false;
            while (await process.StandardOutput.ReadLineAsync(CancellationToken.None) is { } line)
            {
                JObject e;
                try { e = (JObject)ItemJson.Parse(line); } catch (JsonException) { continue; }
                if ((bool?)e["isReplay"] == true && (string?)e["uuid"] is { } id && unread.Remove(id)) emit(new FollowUpReceived(id));
                if ((string?)e["type"] == "control_request") { _ = AnswerAsync(e, process.StandardInput); continue; }
                if ((string?)e["type"] == "control_cancel_request") { if (asking.TryGetValue((string?)e["request_id"] ?? "", out var withdrawn)) withdrawn.Cancel(); continue; }
                if (!Translate(e, emit)) continue;
                finished = true;
                if (unread.Count > 0 || input is null) continue;
                input = null;
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(CancellationToken.None);
            token.ThrowIfCancellationRequested();
            if (finished) return;
            var reason = (await errors).Trim();
            throw new EditException(reason.Contains("unknown option") ? "入っているClaude Codeが古いため、このパネルから使えません。ターミナルで「claude update」を実行して新しくしてから、もう一度送ってください。" : "Claude Codeが途中で終了しました。" + reason);
        }
        finally { input = null; kill = null; File.Delete(config); }
    }

    async Task<bool> WriteAsync(StreamWriter writer, JObject message)
    {
        await writing.WaitAsync();
        try
        {
            await writer.WriteLineAsync(message.ToString(Formatting.None));
            await writer.FlushAsync();
            return true;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { return false; }
        finally { writing.Release(); }
    }

    string Mode() => settings.Permission == AiSettings.Ask && (string?)Grants.LastOrDefault(g => (string?)g["type"] == "setMode")?["mode"] is "acceptEdits" ? "acceptEdits" : settings.Permission;

    JObject Settings() => new()
    {
        ["permissions"] = new JObject
        {
            ["allow"] = new JArray(Grants.Where(g => (string?)g["type"] == "addRules" && (string?)g["behavior"] == "allow").SelectMany(g => g["rules"] as JArray ?? []).OfType<JObject>()
                .Select(r => (string?)r["ruleContent"] is { Length: > 0 } c ? $"{r["toolName"]}({c})" : (string)r["toolName"]!).Prepend("mcp__ymm4").Distinct()),
            ["additionalDirectories"] = new JArray(Grants.Where(g => (string?)g["type"] == "addDirectories").SelectMany(g => g["directories"] as JArray ?? []).Select(d => (string)d!).Distinct()),
        },
    };

    async Task AnswerAsync(JObject e, StreamWriter writer)
    {
        var id = (string?)e["request_id"] ?? "";
        var request = e["request"] as JObject ?? [];
        JObject reply;
        if ((string?)request["subtype"] != "can_use_tool")
            reply = new JObject { ["subtype"] = "error", ["request_id"] = id, ["error"] = "このパネルでは対応していません。" };
        else
        {
            using var withdrawn = asking[id] = new CancellationTokenSource();
            var input = request["input"] as JObject ?? [];
            var suggestions = request["permission_suggestions"] as JArray ?? [];
            var tool = (string?)request["tool_name"] ?? "";
            var answer = await Permit(new PermissionRequest(tool, Ask(tool, (string?)request["display_name"] ?? tool), Explain(tool, input), suggestions, withdrawn.Token));
            asking.Remove(id);
            if (withdrawn.IsCancellationRequested) return;
            var body = answer == PermissionAnswer.Deny
                ? new JObject { ["behavior"] = "deny", ["message"] = "ユーザーがこの操作を断りました。別の方法で同じことをしようとせず、できる範囲で続けるか、理由を聞いてください。" }
                : new JObject { ["behavior"] = "allow", ["updatedInput"] = input };
            if (answer == PermissionAnswer.AllowFromNow)
            {
                body["updatedPermissions"] = suggestions;
                Grants.AddRange(suggestions.OfType<JObject>());
            }
            reply = new JObject { ["subtype"] = "success", ["request_id"] = id, ["response"] = body };
        }
        await WriteAsync(writer, new JObject { ["type"] = "control_response", ["response"] = reply });
    }

    static string Ask(string tool, string name) => tool switch
    {
        "Bash" or "PowerShell" => "コマンドを実行してもいいですか？",
        "Write" => "ファイルを書き込んでもいいですか？",
        "Edit" or "NotebookEdit" => "ファイルを書き換えてもいいですか？",
        "Read" or "Glob" or "Grep" => "ファイルを見てもいいですか？",
        "WebSearch" or "WebFetch" => "ネットで調べてもいいですか？",
        _ => $"「{name}」を使ってもいいですか？",
    };

    static string Explain(string tool, JObject input)
    {
        string Text(string key) => (string?)input[key] ?? "";
        var text = tool switch
        {
            "Bash" or "PowerShell" => (Text("description") is { Length: > 0 } d ? d + "\n\n" : "") + Text("command"),
            "Write" => Text("file_path") + "\n\n" + Text("content"),
            "Edit" => $"{Text("file_path")}\n\n【変更前】\n{Text("old_string")}\n\n【変更後】\n{Text("new_string")}",
            _ => string.Join("\n", input.Properties().Select(p => $"{p.Name}: {p.Value}")),
        };
        return text.Length > 4000 ? text[..4000] + $"\n…（あと{text.Length - 4000}文字）" : text;
    }

    static JObject UserMessage(string text, IReadOnlyList<string> files, string folder)
    {
        var content = new JArray();
        var notes = new StringBuilder(text);
        foreach (var file in files)
        {
            var hint = MediaLibrary.KindOf(file) switch
            {
                MediaKind.Video => "（look_media で映像と音の様子、transcribe で話している内容がわかります）",
                MediaKind.Audio => "（look_media で長さや音の大きさ、transcribe で話している内容がわかります）",
                _ when !file.StartsWith(folder, StringComparison.OrdinalIgnoreCase) => "（大きいため中身は直接読めません。素材としてタイムラインに置けます）",
                _ => "",
            };
            notes.Append($"\n\n[渡されたファイル] {file}").Append(hint);
            var ext = Path.GetExtension(file).ToLowerInvariant();
            if (!ImageTypes.Contains(ext) || new FileInfo(file).Length > InlineImageLimit) continue;
            content.Add(new JObject
            {
                ["type"] = "image",
                ["source"] = new JObject { ["type"] = "base64", ["media_type"] = "image/" + (ext is ".jpg" ? "jpeg" : ext[1..]), ["data"] = Convert.ToBase64String(File.ReadAllBytes(file)) },
            });
        }
        content.Add(new JObject { ["type"] = "text", ["text"] = notes.ToString() });
        return new JObject { ["type"] = "user", ["message"] = new JObject { ["role"] = "user", ["content"] = content } };
    }

    static bool Translate(JObject e, Action<ChatEvent> emit)
    {
        switch ((string?)e["type"])
        {
            case "system" when (string?)e["subtype"] == "init" && (string?)e["session_id"] is { } id:
                emit(new SessionStarted(id));
                return false;
            case "rate_limit_event":
                var windows = (e["rate_limit_info"]?["unifiedWindows"] as JObject)?.Properties().Where(p => p.Value is JObject && (double?)p.Value["utilization"] is not null && (long?)p.Value["resetsAt"] is not null)
                    .Select(p => new UsageWindow(p.Name switch { "five_hour" => "5時間", "seven_day" => "今週", "seven_day_opus" => "今週（Opus）", "seven_day_sonnet" => "今週（Sonnet）", _ => p.Name },
                        (double)p.Value["utilization"]!, DateTimeOffset.FromUnixTimeSeconds((long)p.Value["resetsAt"]!).LocalDateTime)).ToList();
                if (windows is { Count: > 0 }) emit(new UsageReported(windows));
                return false;
            case "stream_event":
                var inner = e["event"];
                if ((string?)inner?["type"] == "content_block_start" && (string?)inner["content_block"]?["type"] == "text") emit(new TextStarted());
                else if ((string?)inner?["delta"]?["type"] == "text_delta") emit(new TextDelta((string)inner["delta"]!["text"]!));
                return false;
            case "assistant":
                foreach (var b in e["message"]?["content"]?.OfType<JObject>().Where(b => (string?)b["type"] == "tool_use") ?? [])
                    emit(new ToolStarted((string)b["id"]!, ((string)b["name"]!).Replace("mcp__ymm4__", ""), b["input"] as JObject ?? []));
                return false;
            case "user":
                foreach (var b in (e["message"]?["content"] as JArray)?.OfType<JObject>().Where(b => (string?)b["type"] == "tool_result") ?? [])
                    emit(new ToolFinished((string)b["tool_use_id"]!, (bool?)b["is_error"] ?? false,
                        b["content"] is JArray c ? string.Concat(c.OfType<JObject>().Select(x => (string?)x["text"])) : (string?)b["content"] ?? ""));
                return false;
            case "result":
                emit(new TurnFinished((string?)e["session_id"], (bool?)e["is_error"] == true ? (string?)e["result"] ?? (string?)e["subtype"] : null));
                return true;
            default:
                return false;
        }
    }
}
