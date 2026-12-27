using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using YMM4AIChatEdit.Core;

namespace YMM4AIChatEdit.UI;

static class ClipText
{
    public static bool Set(string text)
    {
        if (text.Length == 0) return false;
        if (AppFolder.TestFolder is { } test && !File.Exists(Path.Combine(test, "realclip"))) { File.WriteAllText(Path.Combine(test, "clipboard.txt"), text); return true; }
        try { Clipboard.SetDataObject(text, true); return true; }
        catch (ExternalException) { return false; }
    }

    public static T? Read<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception e) when (e is ExternalException or OutOfMemoryException) { return default; }
    }
}

static class Selectable
{
    static readonly ControlTemplate Template = MakeTemplate();

    static ControlTemplate MakeTemplate()
    {
        var template = new ControlTemplate(typeof(TextBoxBase)) { VisualTree = new FrameworkElementFactory(typeof(AdornerDecorator), "PART_ContentHost") };
        template.Seal();
        return template;
    }

    public static void Setup(TextBoxBase box, Func<string> selected)
    {
        box.Template = Template;
        box.IsReadOnly = true;
        box.IsUndoEnabled = false;
        box.IsTabStop = false;
        box.AllowDrop = false;
        box.FocusVisualStyle = null;
        box.Padding = box.BorderThickness = default;
        box.SetBinding(Control.ForegroundProperty, new Binding { Path = new PropertyPath(TextElement.ForegroundProperty), RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Border), 1) });
        DataObject.AddCopyingHandler(box, (_, e) => { e.CancelCommand(); if (!e.IsDragDrop) ClipText.Set(selected()); });
        box.RequestBringIntoView += (_, e) => { if (e.TargetRect.IsEmpty) e.Handled = true; };
    }
}

public sealed class PlainText : TextBox
{
    public PlainText()
    {
        TextWrapping = TextWrapping.Wrap;
        AcceptsReturn = true;
        Margin = new Thickness(-2, 0, -2, 0);
        Selectable.Setup(this, () => SelectedText);
    }
}

public sealed class MarkdownText : RichTextBox
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(string), typeof(MarkdownText), new PropertyMetadata("", (d, _) => ((MarkdownText)d).Render()));
    public string Source { get => (string)GetValue(SourceProperty); set => SetValue(SourceProperty, value); }
    public double LineHeight { get; set; } = 19.5;

    const double Side = 5, Spare = Side * 2 + 2;
    readonly TextBlock ruler = new() { TextWrapping = TextWrapping.Wrap };
    readonly Paragraph paragraph = new() { Margin = default };

    public MarkdownText()
    {
        Document = new FlowDocument(paragraph) { PagePadding = default };
        Margin = new Thickness(-Side, 0, -Side, 0);
        Selectable.Setup(this, () => Selection.Text.TrimEnd('\r', '\n'));
    }

    void Render()
    {
        paragraph.LineHeight = LineHeight;
        Markdown.Fill(paragraph.Inlines, Source, FontSize);
        Markdown.Fill(ruler.Inlines, Source, FontSize);
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size constraint)
    {
        (ruler.FontFamily, ruler.FontSize, ruler.FontWeight, ruler.FontStretch, ruler.Language) = (FontFamily, FontSize, FontWeight, FontStretch, Language);
        ruler.Measure(new Size(Math.Max(0, constraint.Width - Spare), double.PositiveInfinity));
        var width = Math.Min(constraint.Width, Math.Ceiling(ruler.DesiredSize.Width) + Spare);
        return new Size(width, base.MeasureOverride(new Size(width, constraint.Height)).Height);
    }
}
