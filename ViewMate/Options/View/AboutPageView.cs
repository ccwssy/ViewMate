using Emby.Web.GenericEdit.Elements.List;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Plugins.UI.Views;
using ViewMate.Options.Store;
using ViewMate.Options.UIBaseClasses.Views;
using ViewMate.Properties;
using System;
using System.Threading.Tasks;

namespace ViewMate.Options.View
{
    /// <summary>
    /// 关于 tab。ContentData 是扁平化后的 AboutTabOptions；保存时会重新加载
    /// 整个 JSON 容器，只写回版本检查开关（唯一配置真源 = 观影助手.json；
    /// 不再双写旧 PluginConfiguration XML）。VersionInfoList / TriggerManualCheck
    /// 是一次性渲染态字段：展示值视图构造时重建，保存时不落盘（由 PluginOptionsStore 统一清理）。
    /// 后台检查结果由注入脚本轮询隐藏按钮 AboutRefreshStatus 重建列表（read-only，不触发检查）。
    /// </summary>
    internal class AboutPageView : PluginPageView
    {
        private const string RefreshCommandPlaceholder = "__VM_ABOUT_REFRESH_COMMAND_ID__";

        private readonly PluginOptionsStore _store;

        public AboutPageView(PluginInfo pluginInfo, PluginOptionsStore store)
            : base(pluginInfo.Id)
        {
            _store = store;

            var options = store.GetOptions();

            // 打开「关于」页即在后台触发一次版本检查（已启用 + 冷却外 + 无在途）；
            // 触发同步部分先把状态置为「检查中…」，随后的列表构建读到该状态，
            // 后台结果由注入脚本轮询刷新按钮重建列表来显示。
            _ = Plugin.TriggerAboutVersionCheck();

            ContentData = new AboutTabOptions
            {
                EnableVersionCheck = options.VersionCheckOptions?.EnableVersionCheck ?? false,
                // 一次性触发不落盘：页面每次打开都从未勾选开始（旧 json 残留的 true 在下次保存时清掉）。
                TriggerManualCheck = false,
                VersionInfoList = BuildVersionInfoList(),
            };
        }

        private AboutTabOptions Options => (AboutTabOptions)ContentData;

        public override string SubCaption =>
            Resources.About_PageInjectHtml.Replace(RefreshCommandPlaceholder, AboutOptions.AboutRefreshStatusCommandId);

        private static GenericItemList BuildVersionInfoList()
        {
            var about = new AboutOptions();
            about.Initialize();
            return about.VersionInfoList;
        }

        public override Task<IPluginUIView> RunCommand(string itemId, string commandId, string data)
        {
            if (string.Equals(commandId, AboutOptions.AboutRefreshStatusCommandId, StringComparison.Ordinal))
            {
                // 只重建展示列表（读当前静态状态），不触发版本检查、不写配置；
                // 表单里未保存的 EnableVersionCheck / TriggerManualCheck 原值保留。
                Options.VersionInfoList = BuildVersionInfoList();
                return Task.FromResult<IPluginUIView>(this);
            }

            return base.RunCommand(itemId, commandId, data);
        }

        public override Task<IPluginUIView> OnSaveCommand(string itemId, string commandId, string data)
        {
            var options = _store.ReloadOptions();
            var versionCheck = options.VersionCheckOptions ?? (options.VersionCheckOptions = new VersionCheckSubOptions());
            versionCheck.EnableVersionCheck = Options.EnableVersionCheck;
            // AboutOptions.VersionInfoList（关于列表）与 TriggerManualCheck 是渲染态/一次性字段，
            // 不写回配置；PluginOptionsStore 保存前统一清理。
            _store.SetOptions(options);

            // ── 手动版本检查 ──
            if (Options.TriggerManualCheck)
            {
                Options.TriggerManualCheck = false;
                Plugin.Instance.Logger.Info("[VersionCheck] Manual check triggered");
                Task.Run(async () =>
                {
                    await Plugin.CheckForUpdatesAsync();
                    Plugin.Instance.Logger.Info("[VersionCheck] Manual check complete");
                });
            }

            return base.OnSaveCommand(itemId, commandId, data);
        }
    }
}
