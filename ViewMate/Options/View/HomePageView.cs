using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Plugins.UI.Views;
using ViewMate.Options.Store;
using ViewMate.Options.UIBaseClasses.Views;
using ViewMate.Pinyin;
using System.Threading.Tasks;

namespace ViewMate.Options.View
{
    /// <summary>
    /// 拼音搜索 tab. ContentData carries only the PinyinOptions section; save
    /// reloads the whole JSON container, replaces its own section, writes it back
    /// and then syncs the matching PluginConfiguration (XML) fields.
    /// </summary>
    internal class HomePageView : PluginPageView
    {
        private readonly PluginOptionsStore _store;

        public HomePageView(PluginInfo pluginInfo, PluginOptionsStore store)
            : base(pluginInfo.Id)
        {
            _store = store;

            var options = store.GetOptions();
            // PluginConfiguration (XML) is authoritative for the runtime switches.
            var config = Plugin.Instance.Configuration as PluginConfiguration ?? new PluginConfiguration();
            options.PinyinOptions.EnablePinyinSearch = config.EnablePinyinSearch;
            options.PinyinOptions.EnablePinyinSortName = config.EnablePinyinSortName;

            ContentData = options.PinyinOptions;
        }

        private PinyinOptions Options => (PinyinOptions)ContentData;

        public override Task<IPluginUIView> OnSaveCommand(string itemId, string commandId, string data)
        {
            var options = _store.ReloadOptions();
            options.PinyinOptions = Options;
            _store.SetOptions(options);

            // Sync values to PluginConfiguration
            var config = Plugin.Instance.Configuration as PluginConfiguration ?? new PluginConfiguration();
            config.EnablePinyinSearch = Options.EnablePinyinSearch;
            config.EnablePinyinSortName = Options.EnablePinyinSortName;
            Plugin.Instance.UpdateConfiguration(config);

            // ── Runtime toggle for PinyinSortName ──
            Plugin.SetPinyinSortNameEnabled(config.EnablePinyinSortName);

            return base.OnSaveCommand(itemId, commandId, data);
        }
    }
}
