using YMM4AIChatEdit.UI;
using YukkuriMovieMaker.Plugin;

namespace YMM4AIChatEdit;

[PluginDetails(AuthorName = "Karon")]
public sealed class PanelPlugin : IToolPlugin
{
    public string Name => "AIチャット編集";
    public Type ViewModelType => typeof(PanelViewModel);
    public Type ViewType => typeof(PanelView);
}
