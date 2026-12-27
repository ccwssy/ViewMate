using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Plugins.UI.Views;
using System.Threading.Tasks;
using ViewMate.Options.Store;
using ViewMate.Options.UIBaseClasses;
using ViewMate.Properties;

namespace ViewMate.Options.View
{
    /// <summary>「STRM 媒体信息」tab 控制器。</summary>
    internal class StrmProbePageController : ControllerBase
    {
        private readonly PluginInfo _pluginInfo;
        private readonly PluginOptionsStore _mainOptionsStore;

        public StrmProbePageController(PluginInfo pluginInfo, PluginOptionsStore mainOptionsStore)
            : base(pluginInfo.Id)
        {
            _pluginInfo = pluginInfo;
            _mainOptionsStore = mainOptionsStore;

            PageInfo = new PluginPageInfo
            {
                Name = "StrmProbe",
                EnableInMainMenu = false,
                DisplayName = Resources.ResourceManager.GetString(
                    "StrmProbe_EditorTitle", Plugin.Instance.DefaultUICulture),
                MenuIcon = "movie_filter",
                IsMainConfigPage = false,
            };
        }

        public override PluginPageInfo PageInfo { get; }

        public override Task<IPluginUIView> CreateDefaultPageView()
        {
            IPluginUIView view = new StrmProbePageView(_pluginInfo, _mainOptionsStore);
            return Task.FromResult(view);
        }
    }
}
