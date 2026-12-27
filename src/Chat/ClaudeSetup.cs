using System.Diagnostics;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YMM4AIChatEdit.Core;

namespace YMM4AIChatEdit.Chat;

public enum SetupState { Ready, Missing, LoggedOut }

static class ClaudeSetup
{
    const string Guide = "https://code.claude.com/docs/ja/setup";

    public static string? Find()
    {
        if (AppFolder.TestFolder is { } test && File.Exists(Path.Combine(test, "claude-path.txt"))) return File.ReadAllText(Path.Combine(test, "claude-path.txt")) is { } p && File.Exists(p) ? p : null;
        var path = new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine }.SelectMany(t => (Environment.GetEnvironmentVariable("PATH", t) ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries));
        return path.Prepend(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links"))
            .Prepend(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"))
            .Select(f => Path.Combine(f.Trim().Trim('"'), "claude.exe")).FirstOrDefault(File.Exists);
    }

    public static async Task<SetupState> CheckAsync()
    {
        if (Find() is not { } claude) return SetupState.Missing;
        var info = new ProcessStartInfo(claude) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, StandardOutputEncoding = Encoding.UTF8 };
        foreach (var a in new[] { "auth", "status", "--json" }) info.ArgumentList.Add(a);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Process? process = null;
        try
        {
            process = Process.Start(info);
            if (process is null) return SetupState.Ready;
            process.StandardInput.Close();
            _ = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var status = JObject.Parse(await process.StandardOutput.ReadToEndAsync(limit.Token));
            return (bool?)status["loggedIn"] == false ? SetupState.LoggedOut : SetupState.Ready;
        }
        catch (Exception e) when (e is JsonException or OperationCanceledException or System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            try { process?.Kill(true); } catch (InvalidOperationException) { }
            return SetupState.Ready;
        }
        finally { process?.Dispose(); }
    }

    public static void Install() => Open("powershell.exe", "-NoProfile -Command \"irm https://claude.ai/install.ps1 | iex; if (-not (Test-Path (Join-Path $env:USERPROFILE '.local\\bin\\claude.exe'))) { Read-Host 'うまく入りませんでした。上のメッセージを確認してください。Enterで閉じます' }\"");

    public static void Login()
    {
        if (Find() is { } claude) Open("cmd.exe", $"/d /s /c \"\"{claude}\" auth login || pause\"");
    }

    public static void OpenGuide() => Open(Guide, "");

    static void Open(string file, string arguments)
    {
        if (AppFolder.TestFolder is { } test) { File.AppendAllText(Path.Combine(test, "opened.txt"), $"{file} {arguments}\n"); return; }
        Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = true, WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) })?.Dispose();
    }
}
