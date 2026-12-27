using System.IO;
using System.Security.Cryptography;
using System.Text;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Newtonsoft.Json;
using Whisper.net;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;
using YukkuriMovieMaker.Plugin.VoiceActivityDetector;

namespace YMM4AIChatEdit.Core;

public sealed record Phrase(double From, double To, string Text, double[] Times);

sealed class SpeechReader(Func<string, string, Task<bool>> confirm, Action<string> progress, Func<CancellationToken> cancel)
{
    const int Hz = 16000;
    const double BlockSeconds = 27;
    const double PhraseGap = 0.28;

    sealed class Cached { public double From, To; public List<Phrase> Phrases = []; }
    sealed record Span(double From, double To);

    readonly SemaphoreSlim gate = new(1, 1);
    WhisperFactory? factory;
    int uses;

    public async Task<List<Phrase>> ReadAsync(string path, int track, double from, double to, string language, string vocabulary)
    {
        var token = cancel();
        var info = new FileInfo(path);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"v3|{path.ToLowerInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{track}|{language}|{vocabulary}")))[..24];
        var file = Path.Combine(AppFolder.Sub("transcripts"), key + ".json");
        await gate.WaitAsync(token);
        try
        {
            var cache = LoadCache(file);
            if (cache.FirstOrDefault(c => c.From <= from + 0.05 && c.To >= to - 0.05) is not { } hit)
            {
                if (!SpeechModel.IsReady)
                {
                    if (!await confirm("文字起こしの準備", "初回だけ、音声認識モデル（574MB）をダウンロードします。配布元は huggingface.co の whisper.cpp です。\n声の認識はこのPCの中で行い、音声は外に送りません。")) throw new EditException("ユーザーがダウンロードを見送ったため、文字起こしはできません。");
                    await SpeechModel.DownloadAsync(progress, token);
                }
                hit = new Cached { From = from, To = to, Phrases = await Task.Run(() => RecognizeAsync(path, track, from, to, language, vocabulary, token), token) };
                cache.Add(hit);
                AppFolder.WriteText(file, JsonConvert.SerializeObject(cache));
            }
            return [.. hit.Phrases.Where(p => p.To > from && p.From < to)];
        }
        finally
        {
            gate.Release();
            ReleaseLater();
        }
    }

    static List<Cached> LoadCache(string file)
    {
        try { return File.Exists(file) ? JsonConvert.DeserializeObject<List<Cached>>(File.ReadAllText(file)) ?? [] : []; }
        catch (JsonException) { return []; }
    }

    async void ReleaseLater()
    {
        var mine = ++uses;
        await Task.Delay(TimeSpan.FromMinutes(3));
        if (mine != uses || !await gate.WaitAsync(0)) return;
        try { factory?.Dispose(); factory = null; }
        finally { gate.Release(); }
    }

    async Task<List<Phrase>> RecognizeAsync(string path, int track, double from, double to, string language, string vocabulary, CancellationToken token)
    {
        using var source = AudioLevels.Open(path, track) ?? throw new EditException("音声を読み込めませんでした。音の入った動画か音声ファイルを指定してください。");
        to = Math.Min(to, source.Duration.TotalSeconds);
        if (to <= from) return [];
        progress("音声認識を準備しています");
        factory ??= WhisperFactory.FromPath(SpeechModel.FilePath, new WhisperFactoryOptions { UseGpu = true, UseFlashAttention = false, UseDtwTimeStamps = true, HeadsPreset = WhisperAlignmentHeadsPreset.LargeV3Turbo });
        await using var processor = factory.CreateBuilder().WithLanguage(language).WithNoContext().WithTokenTimestamps().WithThreads(Math.Max(1, Environment.ProcessorCount / 2))
            .WithPrompt((language == "ja" ? "えーっと、あの、えっと、その、まあ。" : "") + vocabulary).Build();
        using var detector = await CreateDetectorAsync(token);

        source.Seek(TimeSpan.FromSeconds(from));
        var samples = new WdlResamplingSampleProvider(new MonoSource(source), Hz);
        var result = new List<Phrase>();
        var held = Array.Empty<float>();
        var start = from;
        for (var ended = false; !ended;)
        {
            token.ThrowIfCancellationRequested();
            var want = (int)Math.Min(120 * Hz, (to - start) * Hz - held.Length);
            var buffer = new float[held.Length + Math.Max(0, want)];
            held.CopyTo(buffer, 0);
            var filled = held.Length;
            for (int n; filled < buffer.Length && (n = samples.Read(buffer.AsSpan(filled, Math.Min(Hz, buffer.Length - filled)))) > 0;) filled += n;
            ended = filled < buffer.Length || start + (double)filled / Hz >= to - 0.01;
            if (filled < Hz / 10) break;
            var audio = buffer.AsMemory(0, filled);
            var speech = await SpeechSpansAsync(detector, audio, token);
            var consumed = filled;
            if (!ended && speech.Count > 1 && speech[^1].To > (double)filled / Hz - 0.5)
            {
                consumed = (int)(speech[^1].From * Hz);
                speech.RemoveAt(speech.Count - 1);
            }
            foreach (var block in Blocks(speech))
            {
                token.ThrowIfCancellationRequested();
                progress($"文字起こし中 {(int)Math.Clamp((start + block[0].From - from) / (to - from) * 100, 0, 99)}%");
                result.AddRange(await ReadBlockAsync(processor, audio, block, start, token));
            }
            held = audio[consumed..].ToArray();
            start += (double)consumed / Hz;
        }
        return result;
    }

    static async Task<IVoiceActivityDetector?> CreateDetectorAsync(CancellationToken token)
    {
        var plugin = PluginLoader.Plugins.OfType<IVoiceActivityDetectorPlugin>().FirstOrDefault(p => p.GetType().Name.Contains("Silero"));
        if (plugin is null) return null;
        var parameter = plugin.CreateParameter();
        void Set(string name, int value) => parameter.GetType().GetProperty(name)?.SetValue(parameter, value);
        Set("SpeechPadMs", 60);
        Set("MinSilenceDurationMs", 150);
        var detector = parameter.CreateDetector();
        await detector.DownloadResourcesAsync(new ProgressMessage(), token);
        await detector.InitializeAsync(token);
        return detector;
    }

    static async Task<List<Span>> SpeechSpansAsync(IVoiceActivityDetector? detector, ReadOnlyMemory<float> audio, CancellationToken token)
    {
        if (detector is null) return [new Span(0, (double)audio.Length / Hz)];
        var spans = new List<Span>();
        await foreach (var s in detector.ProcessAsync(audio, token))
        {
            double a = Math.Max(0, (double)s.Start / Hz), b = Math.Min(audio.Length, s.End) / (double)Hz;
            if (b <= a) continue;
            if (spans.Count > 0 && a - spans[^1].To < PhraseGap) spans[^1] = new Span(spans[^1].From, b);
            else spans.Add(new Span(a, b));
        }
        return spans;
    }

    static IEnumerable<List<Span>> Blocks(List<Span> speech)
    {
        var block = new List<Span>();
        foreach (var s in speech)
        {
            if (block.Count > 0 && (s.To - block[0].From > BlockSeconds || s.From - block[^1].To > 4)) { yield return block; block = []; }
            block.Add(s);
        }
        if (block.Count > 0) yield return block;
    }

    static async Task<List<Phrase>> ReadBlockAsync(WhisperProcessor processor, ReadOnlyMemory<float> audio, List<Span> block, double offset, CancellationToken token)
    {
        const double margin = 0.2;
        var from = Math.Max(0, block[0].From - margin);
        var to = Math.Min((double)audio.Length / Hz, block[^1].To + margin);
        var clip = new float[Math.Max((int)(1.2 * Hz), (int)((to - from) * Hz))];
        audio.Span.Slice((int)(from * Hz), Math.Min((int)((to - from) * Hz), audio.Length - (int)(from * Hz))).CopyTo(clip);
        var letters = new List<Letter>();
        await foreach (var s in processor.ProcessAsync(clip, token)) letters.AddRange(Letters(s, from));
        return [.. Split(letters, block).Select(p => new Phrase(Math.Round(p.From + offset, 3), Math.Round(p.To + offset, 3), p.Text, [.. p.Times.Select(t => Math.Round(t + offset, 3))]))];
    }

    sealed record Letter(char Char, double From, double To, bool StartsSentence);

    const string Marks = "、。！？!?,.…・「」 　";

    static IEnumerable<Letter> Letters(SegmentData segment, double offset)
    {
        var text = segment.Text;
        var marks = new List<(int Index, double Time)> { (0, segment.Start.TotalSeconds) };
        var pos = 0;
        foreach (var t in segment.Tokens ?? [])
        {
            if (string.IsNullOrEmpty(t.Text) || t.Text.StartsWith("[_") || t.Text.StartsWith("<|") || t.Text.Contains('\uFFFD')) continue;
            var index = text.IndexOf(t.Text, pos, StringComparison.Ordinal);
            if (index < 0 || index - pos > 8) continue;
            pos = index + t.Text.Length;
            var time = t.Text.All(Marks.Contains) ? marks[^1].Time : Math.Max(marks[^1].Time, (t.DtwTimestamp > 0 ? t.DtwTimestamp : t.End) / 100.0);
            if (pos > marks[^1].Index) marks.Add((pos, time));
        }
        if (marks[^1].Index < text.Length) marks.Add((text.Length, Math.Max(segment.End.TotalSeconds, marks[^1].Time)));
        double At(int position)
        {
            var m = marks.FindIndex(x => x.Index >= position);
            if (m <= 0 || marks[m].Index == position) return marks[Math.Max(0, m)].Time;
            var (a, b) = (marks[m - 1], marks[m]);
            return a.Time + (b.Time - a.Time) * (position - a.Index) / (b.Index - a.Index);
        }
        for (var i = 0; i < text.Length; i++) yield return new Letter(text[i], At(i) + offset, At(i + 1) + offset, i == 0);
    }

    static IEnumerable<Phrase> Split(List<Letter> letters, List<Span> spans)
    {
        var cut = 0;
        for (var s = 0; s < spans.Count; s++)
        {
            var next = letters.Count;
            if (s < spans.Count - 1)
            {
                var middle = (spans[s].To + spans[s + 1].From) / 2;
                next = letters.FindIndex(cut, l => l.To >= middle);
                if (next < 0) next = letters.Count;
                var near = Enumerable.Range(Math.Max(cut, next - 6), Math.Max(0, Math.Min(letters.Count, next + 7) - Math.Max(cut, next - 6)))
                    .Where(i => i > 0 && letters[i].To > spans[s].To - 0.6 && letters[i].To < spans[s + 1].From + 0.6 && (letters[i].StartsSentence || Marks.Contains(letters[i - 1].Char)) && !Marks.Contains(letters[i].Char))
                    .OrderBy(i => Math.Abs(letters[i].To - middle)).ToList();
                if (near.Count > 0) next = near[0];
            }
            foreach (var p in Sentences(letters.GetRange(cut, next - cut), spans[s])) yield return p;
            cut = next;
        }
    }

    static IEnumerable<Phrase> Sentences(List<Letter> letters, Span span)
    {
        var from = span.From;
        var begin = 0;
        for (var i = 1; i < letters.Count; i++)
        {
            if (!letters[i].StartsSentence && !"。！？".Contains(letters[i - 1].Char)) continue;
            var time = Math.Clamp(letters[i].From, from, span.To);
            if (time - from < 1.5 || span.To - time < 0.8) continue;
            yield return Make(letters.GetRange(begin, i - begin), from, time);
            (begin, from) = (i, time);
        }
        yield return Make(letters.GetRange(begin, letters.Count - begin), from, span.To);
    }

    static Phrase Make(List<Letter> letters, double from, double to)
    {
        var kept = letters.SkipWhile(l => char.IsWhiteSpace(l.Char)).Reverse().SkipWhile(l => char.IsWhiteSpace(l.Char)).Reverse().ToList();
        return new Phrase(from, to, string.Concat(kept.Select(l => l.Char)), kept.Count == 0 ? [] : [.. kept.Select(l => l.From).Append(kept[^1].To).Select(t => Math.Clamp(t, from, to))]);
    }

    sealed class MonoSource(IAudioFileSource source) : ISampleProvider
    {
        float[] stereo = [];
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.Hz, 1);

        public int Read(Span<float> buffer)
        {
            if (stereo.Length < buffer.Length * 2) stereo = new float[buffer.Length * 2];
            var count = source.Read(stereo, 0, buffer.Length * 2) / 2;
            for (var i = 0; i < count; i++) buffer[i] = (stereo[i * 2] + stereo[i * 2 + 1]) / 2;
            return count;
        }
    }
}
