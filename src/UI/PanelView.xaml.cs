using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace YMM4AIChatEdit.UI;

public partial class PanelView : UserControl
{
    PanelViewModel? Vm => DataContext as PanelViewModel;

    public PanelView()
    {
        InitializeComponent();
        CommandManager.AddPreviewExecutedHandler(InputText, OnPreviewPaste);
        CommandManager.AddPreviewCanExecuteHandler(InputText, (_, e) =>
        {
            if (e.Command == ApplicationCommands.Paste && ClipText.Read(() => Clipboard.ContainsImage() || Clipboard.ContainsFileDropList())) { e.CanExecute = true; e.Handled = true; }
        });
    }

    void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        e.Handled = true;
        if (Vm is { } vm && vm.SendCommand.CanExecute(null)) vm.SendCommand.Execute(null);
    }

    void OnPreviewPaste(object sender, ExecutedRoutedEventArgs e)
    {
        if (e.Command != ApplicationCommands.Paste || Vm is not { IsConnected: true } vm) return;
        if (ClipText.Read(Clipboard.ContainsFileDropList)) vm.Attach(ClipText.Read(Clipboard.GetFileDropList)?.Cast<string>() ?? []);
        else if (!ClipText.Read(Clipboard.ContainsText) && ClipText.Read(CopiedImage) is { } image)
        {
            var path = vm.NewImagePath();
            var encoder = new PngBitmapEncoder { Frames = { BitmapFrame.Create(image) } };
            using (var stream = File.Create(path)) encoder.Save(stream);
            vm.AttachSaved(path);
        }
        else return;
        e.Handled = true;
    }

    static BitmapSource? CopiedImage()
    {
        if (Clipboard.GetData("PNG") is MemoryStream png && png.Length > 0) return BitmapFrame.Create(png, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        return Clipboard.GetImage() is { } image ? new FormatConvertedBitmap(image, PixelFormats.Bgr24, null, 0) : null;
    }

    static EntryViewModel? EntryOf(object sender) => ((sender as MenuItem)?.Parent is ContextMenu m ? m.PlacementTarget as FrameworkElement : sender as FrameworkElement)?.DataContext as EntryViewModel;
    void OnCopyMessage(object sender, RoutedEventArgs e) => _ = EntryOf(sender)?.CopyAsync();
    void OnCopyChat(object sender, RoutedEventArgs e) { if (Vm is { } vm) ClipText.Set(vm.PlainChat); }

    void OnChatKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is not TextBoxBase) return;
        var ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        if (ctrl && e.Key == Key.V) { InputText.Focus(); ApplicationCommands.Paste.Execute(null, InputText); }
        else if (e.Key is not (Key.Delete or Key.Back) && !(ctrl && e.Key is Key.X or Key.D)) return;
        e.Handled = true;
    }

    void OnAttachClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Multiselect = true, Title = "渡すファイルを選ぶ" };
        if (dialog.ShowDialog() == true) Vm?.Attach(dialog.FileNames);
    }

    void OnDragOver(object sender, DragEventArgs e)
    {
        var ok = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        DropHint.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    void OnDragLeave(object sender, DragEventArgs e) => DropHint.Visibility = Visibility.Collapsed;

    void OnDrop(object sender, DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) Vm?.Attach(files);
        e.Handled = true;
    }

    void OnMaterialsClick(object sender, RoutedEventArgs e) { if (Vm is { } vm) vm.IsMaterialsOpen = !vm.IsMaterialsOpen; }
    void OnAiClick(object sender, RoutedEventArgs e) { if (Vm is { } vm) vm.IsAiOpen = !vm.IsAiOpen; }
    void OnStylesClick(object sender, RoutedEventArgs e) { if (Vm is { } vm) vm.IsStylesOpen = !vm.IsStylesOpen; }

    void OnAddFolderClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Multiselect = true, Title = "AIに使わせる素材のフォルダを選ぶ" };
        if (dialog.ShowDialog() != true || Vm is not { } vm) return;
        foreach (var f in dialog.FolderNames) vm.AddFolder(f);
        vm.IsMaterialsOpen = true;
    }

    void OnHistoryClick(object sender, RoutedEventArgs e) { if (Vm is { } vm) vm.IsHistoryOpen = !vm.IsHistoryOpen; }

    void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange != 0 && e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - e.ExtentHeightChange - 40) Scroller.ScrollToEnd();
    }

    void OnChipsWheel(object sender, MouseWheelEventArgs e)
    {
        var s = (ScrollViewer)sender;
        s.ScrollToHorizontalOffset(s.HorizontalOffset - e.Delta);
        e.Handled = true;
    }
}
