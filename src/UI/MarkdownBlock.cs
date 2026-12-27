using System.Text.RegularExpressions;
using System.Windows.Documents;
using System.Windows.Media;

namespace YMM4AIChatEdit.UI;

static partial class Markdown
{
    static readonly FontFamily Mono = new("Consolas, Yu Gothic UI");

    public static void Fill(InlineCollection target, string source, double fontSize)
    {
        target.Clear();
        foreach (var (line, code) in Lines(source))
        {
            if (target.Count > 0) target.Add(new LineBreak());
            if (code) { target.Add(new Run(line) { FontFamily = Mono }); continue; }
            var heading = Heading().Match(line);
            var span = heading.Success ? new Bold { FontSize = fontSize + 1.5 } : new Span();
            foreach (var part in Marks().Split(heading.Success ? line[heading.Length..] : Bullet().Replace(line, "$1•  ")).Where(p => p.Length > 0))
                span.Inlines.Add(part switch
                {
                    ['*', '*', .. var b, '*', '*'] => new Bold(new Run(b)),
                    ['`', .. var c, '`'] => new Run(c) { FontFamily = Mono, Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)) },
                    _ => new Run(part),
                });
            target.Add(span);
        }
    }

    public static string Plain(string source) => string.Join("\r\n", Lines(source).Select(l => l.Code ? l.Text
        : Marks().Replace(Bullet().Replace(Heading().Replace(l.Text, ""), "$1• "), m => m.Value.Trim('*', '`'))));

    static IEnumerable<(string Text, bool Code)> Lines(string source)
    {
        var code = false;
        foreach (var raw in (source ?? "").TrimEnd().Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.TrimStart().StartsWith("```")) code = !code;
            else yield return (line, code);
        }
    }

    [GeneratedRegex(@"^#{1,6}\s+")] private static partial Regex Heading();
    [GeneratedRegex(@"^(\s*)[-*]\s+")] private static partial Regex Bullet();
    [GeneratedRegex(@"(\*\*.+?\*\*|`[^`]+`)")] private static partial Regex Marks();
}
