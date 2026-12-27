using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;

namespace YMM4AIChatEdit.Core;

static class PreviewRenderer
{
    public static List<byte[]> Render(EditorHost host, IEnumerable<int> frames, int maxWidth)
    {
        var info = host.RequireInfo();
        var scene = info.Scenes.AllScenes.First(s => s.ID == info.Timeline.ID);
        if (!scene.TryCreateVideoSource(out ITimelineSourceAndDevices? source) || source is null) throw new EditException("プレビューを作れませんでした。");
        using (source)
        {
            return [.. frames.Select(frame =>
            {
                source.Update(TimeSpan.FromTicks(TimeSpan.TicksPerSecond * frame / scene.FPS), TimelineSourceUsage.Exporting);
                BitmapSource bitmap = source.RenderBitmapSource();
                var scale = Math.Min(1.0, (double)maxWidth / bitmap.PixelWidth);
                var encoder = new JpegBitmapEncoder { QualityLevel = 85 };
                encoder.Frames.Add(BitmapFrame.Create(new TransformedBitmap(bitmap, new ScaleTransform(scale, scale))));
                using var stream = new MemoryStream();
                encoder.Save(stream);
                return stream.ToArray();
            })];
        }
    }
}
