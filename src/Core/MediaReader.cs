using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using DxgiFormat = Vortice.DXGI.Format;
using FlowDirection = System.Windows.FlowDirection;
using PixelFormat = Vortice.DCommon.PixelFormat;

namespace YMM4AIChatEdit.Core;

sealed class MediaReader(MediaLibrary library, Func<CancellationToken> cancel)
{
    const int MaxFiles = 12;
    internal sealed record Cell(BitmapSource Image, string Label);

    public async Task<JArray> LookAsync(JObject a)
    {
        var token = cancel();
        var paths = new List<string>();
        foreach (var p in ((JArray)a["paths"]!).Take(MaxFiles)) paths.Add(await library.RequireAsync((string)p!));
        if (paths.Count == 0) throw new EditException("paths に1つ以上のファイルを指定してください。");
        double from = (double?)a["from"] ?? 0;
        var to = (double?)a["to"];
        var cells = new List<Cell>();
        var notes = new JArray();
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            var note = new JObject { ["path"] = path };
            try
            {
                switch (MediaLibrary.KindOf(path))
                {
                    case MediaKind.Image:
                        var image = await Task.Run(() => LoadImage(path, 1000), token);
                        note["size"] = $"{image.Width}x{image.Height}";
                        cells.Add(new Cell(image.Bitmap, Path.GetFileName(path)));
                        break;
                    case MediaKind.Video:
                        var count = paths.Count > 1 ? 1 : Math.Clamp((int?)a["count"] ?? 9, 1, 16);
                        cells.AddRange(await VideoAsync(path, a["times"] as JArray, from, to, count, paths.Count > 1, note, token));
                        break;
                }
                if (MediaLibrary.KindOf(path) != MediaKind.Image && await Task.Run(() => AudioLevels.Summarize(path, from, to, token), token) is { } audio) note["audio"] = audio;
            }
            catch (Exception e) when (e is not OperationCanceledException && paths.Count > 1) { note["error"] = e.Message; }
            notes.Add(note);
        }
        var content = new JArray();
        if (cells.Count > 0)
        {
            var sheet = await EditorHost.OnUi(() => Task.FromResult(Sheet(cells)));
            content.Add(new JObject { ["type"] = "image", ["mimeType"] = "image/jpeg", ["data"] = Convert.ToBase64String(sheet) });
        }
        content.Add(new JObject { ["type"] = "text", ["text"] = notes.ToString(Formatting.None) });
        return content;
    }

    static (BitmapSource Bitmap, int Width, int Height) LoadImage(string path, int maxWidth)
    {
        int width, height;
        using (var stream = File.OpenRead(path))
        {
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            (width, height) = (frame.PixelWidth, frame.PixelHeight);
        }
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.UriSource = new Uri(path);
        if (width > maxWidth) image.DecodePixelWidth = maxWidth;
        image.EndInit();
        image.Freeze();
        return (image, width, height);
    }

    static Task<List<Cell>> VideoAsync(string path, JArray? times, double from, double? to, int count, bool named, JObject note, CancellationToken token) => EditorHost.OnUi(async () =>
    {
        using var devices = new GraphicsDevices();
        using var context = devices.CreateContext();
        using var video = VideoFileSourceFactory.Create(context, path) ?? throw new EditException($"{Path.GetFileName(path)} の映像を読み込めませんでした。");
        var duration = video.Duration.TotalSeconds;
        var end = Math.Min(to ?? duration, duration);
        var at = times is { Count: > 0 } ? [.. times.Take(16).Select(t => (double)t)] : Enumerable.Range(0, count).Select(i => from + (end - from) * (i + 0.5) / count).ToList();
        note["duration"] = Math.Round(duration, 2);
        var cells = new List<Cell>();
        foreach (var t in at)
        {
            token.ThrowIfCancellationRequested();
            video.Update(TimeSpan.FromSeconds(Math.Clamp(t, 0, Math.Max(0, duration - 0.05))));
            var (bitmap, size) = Capture(context.DeviceContext, video.Output, 960);
            note["size"] = size;
            cells.Add(new Cell(bitmap, named ? Path.GetFileName(path) : $"{(int)t / 60}:{t % 60:00.00}"));
            await Dispatcher.Yield(DispatcherPriority.Background);
        }
        return cells;
    });

    static (BitmapSource Bitmap, string Size) Capture(ID2D1DeviceContext6 dc, ID2D1Image image, int maxWidth)
    {
        var bounds = dc.GetImageLocalBounds(image);
        float width = bounds.Right - bounds.Left, height = bounds.Bottom - bounds.Top;
        if (width < 1 || height < 1) throw new EditException("映像の大きさを取得できませんでした。");
        var scale = Math.Min(1f, maxWidth / width);
        var size = new SizeI(Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));
        var format = new PixelFormat(DxgiFormat.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied);
        using var target = dc.CreateBitmap(size, IntPtr.Zero, 0, new BitmapProperties1(format, 96, 96, BitmapOptions.Target));
        using var readable = dc.CreateBitmap(size, IntPtr.Zero, 0, new BitmapProperties1(format, 96, 96, BitmapOptions.CpuRead | BitmapOptions.CannotDraw));
        dc.Target = target;
        dc.BeginDraw();
        dc.Clear(new Color4(0, 0, 0, 1));
        dc.Transform = System.Numerics.Matrix3x2.CreateTranslation(-bounds.Left, -bounds.Top) * System.Numerics.Matrix3x2.CreateScale(scale);
        dc.DrawImage(image, InterpolationMode.HighQualityCubic);
        dc.Transform = System.Numerics.Matrix3x2.Identity;
        dc.EndDraw();
        dc.Target = null;
        readable.CopyFromBitmap(target);
        var map = readable.Map(MapOptions.Read);
        try
        {
            var bitmap = BitmapSource.Create(size.Width, size.Height, 96, 96, PixelFormats.Pbgra32, null, map.Bits, (int)map.Pitch * size.Height, (int)map.Pitch);
            bitmap.Freeze();
            return (bitmap, $"{(int)width}x{(int)height}");
        }
        finally { readable.Unmap(); }
    }

    internal static byte[] Sheet(List<Cell> cells)
    {
        var portrait = cells.Average(c => (double)c.Image.PixelHeight / c.Image.PixelWidth) > 1;
        var columns = Math.Min(cells.Count, cells.Count <= 2 ? 2 : portrait ? Math.Min(6, (cells.Count + 1) / 2) : cells.Count <= 4 ? 2 : cells.Count <= 9 ? 3 : 4);
        const double total = 1560, label = 22, gap = 6;
        var width = Math.Min(cells.Count == 1 ? 1100 : 760, (total - gap * (columns - 1)) / columns);
        var heights = cells.Chunk(columns).Select(row => row.Max(c => width * c.Image.PixelHeight / c.Image.PixelWidth)).ToList();
        var limit = 1500.0 / heights.Count - label - gap;
        var shrink = Math.Min(1, limit / heights.Max());
        width *= shrink;
        heights = [.. heights.Select(h => h * shrink)];
        var visual = new DrawingVisual();
        double y = 0;
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Black, null, new System.Windows.Rect(0, 0, columns * (width + gap), heights.Sum() + (label + gap) * heights.Count));
            foreach (var (row, r) in cells.Chunk(columns).Select((x, i) => (x, i)))
            {
                for (var c = 0; c < row.Length; c++)
                {
                    var x = c * (width + gap);
                    var text = new FormattedText(row[c].Label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Yu Gothic UI"), 15, Brushes.White, 1) { MaxTextWidth = width, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
                    dc.DrawText(text, new System.Windows.Point(x + 3, y + 1));
                    var place = new System.Windows.Rect(x, y + label, width, width * row[c].Image.PixelHeight / row[c].Image.PixelWidth);
                    if (row[c].Image.Format is { Masks.Count: > 3 } || row[c].Image.Palette is not null) dc.DrawRectangle(Brushes.Gray, null, place);
                    dc.DrawImage(row[c].Image, place);
                }
                y += heights[r] + label + gap;
            }
        }
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(columns * (width + gap) - gap), (int)Math.Ceiling(y), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new JpegBitmapEncoder { QualityLevel = 82, Frames = { BitmapFrame.Create(bitmap) } };
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
