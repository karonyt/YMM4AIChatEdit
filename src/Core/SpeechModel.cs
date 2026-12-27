using System.IO;
using System.Net.Http;
using System.Security.Cryptography;

namespace YMM4AIChatEdit.Core;

static class SpeechModel
{
    const string Url = "https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-large-v3-turbo-q5_0.bin";
    const string Sha256 = "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2";
    const long Size = 574041195;

    public static string FilePath => Path.Combine(AppFolder.Sub("models"), "ggml-large-v3-turbo-q5_0.bin");
    public static bool IsReady => File.Exists(FilePath) && new FileInfo(FilePath).Length == Size;

    public static async Task DownloadAsync(Action<string> progress, CancellationToken token)
    {
        var part = FilePath + ".part";
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var response = await http.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = await response.Content.ReadAsStreamAsync(token))
            await using (var output = File.Create(part))
            {
                var buffer = new byte[1 << 20];
                long done = 0;
                for (int n; (n = await input.ReadAsync(buffer, token)) > 0;)
                {
                    await output.WriteAsync(buffer.AsMemory(0, n), token);
                    hash.AppendData(buffer, 0, n);
                    done += n;
                    progress($"音声認識モデルをダウンロード中 {done * 100 / Size}%");
                }
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(Sha256, StringComparison.OrdinalIgnoreCase)) throw new EditException("ダウンロードした音声認識モデルが壊れていました。もう一度試してください。");
            File.Move(part, FilePath, true);
        }
        catch (Exception e) when (e is HttpRequestException or IOException) { throw new EditException("音声認識モデルをダウンロードできませんでした: " + e.Message); }
        finally { File.Delete(part); }
    }
}
