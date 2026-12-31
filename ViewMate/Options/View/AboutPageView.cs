using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Elements;
using Emby.Web.GenericEdit.Elements.List;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Plugins.UI.Views;
using ViewMate.Options.Store;
using ViewMate.Options.UIBaseClasses.Views;
using ViewMate.Properties;
using System;
using System.Globalization;
using System.Threading.Tasks;

namespace ViewMate.Options.View
{
    /// <summary>
    /// 关于 tab。ContentData 是扁平化后的 AboutTabOptions；保存时重新加载
    /// 整个 JSON 容器，只写回版本检查开关（唯一配置真源 = 观影助手.json；
    /// 不再双写旧 PluginConfiguration XML）。VersionInfoList 是一次性渲染态字段：
    /// 展示值视图构造时重建，保存时不落盘（由 PluginOptionsStore 统一清理）。
    /// 版本检查行右侧按钮：【立即检查】触发一次手动检查（不受自动检查冷却限制），
    /// 【现在升级】仅在 Plugin.HasUpdate 时出现，点开确认弹窗后执行在线升级。
    /// 后台检查/升级进度由注入脚本轮询隐藏按钮 AboutRefreshStatus 重建列表（read-only，不触发检查）。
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
            var enableVersionCheck = options.VersionCheckOptions?.EnableVersionCheck ?? false;

            // 打开「关于」页即在后台触发一次版本检查（已启用 + 冷却外 + 无在途）；
            // 触发同步部分先把状态置为「检查中…」，随后的列表构建读到该状态，
            // 后台结果由注入脚本轮询刷新按钮重建列表来显示。
            _ = Plugin.TriggerAboutVersionCheck();

            ContentData = new AboutTabOptions
            {
                EnableVersionCheck = enableVersionCheck,
                VersionInfoList = BuildVersionInfoList(enableVersionCheck),
            };
        }

        private AboutTabOptions Options => (AboutTabOptions)ContentData;

        public override string SubCaption =>
            Resources.About_PageInjectHtml.Replace(RefreshCommandPlaceholder, AboutOptions.AboutRefreshStatusCommandId);

        private static GenericItemList BuildVersionInfoList(bool enableVersionCheck)
        {
            var about = new AboutOptions();
            about.Initialize(enableVersionCheck);
            return about.VersionInfoList;
        }

        internal AboutPageView CreateRefreshedView()
        {
            Options.VersionInfoList = BuildVersionInfoList(Options.EnableVersionCheck);
            return this;
        }

        public override Task<IPluginUIView> RunCommand(string itemId, string commandId, string data)
        {
            if (string.Equals(commandId, AboutOptions.AboutRefreshStatusCommandId, StringComparison.Ordinal))
            {
                // 只重建展示列表（读当前静态状态），不触发版本检查、不写配置；
                // 表单里未保存的 EnableVersionCheck 原值保留。
                Options.VersionInfoList = BuildVersionInfoList(Options.EnableVersionCheck);
                return Task.FromResult<IPluginUIView>(this);
            }

            if (string.Equals(commandId, AboutOptions.AboutCheckNowCommandId, StringComparison.Ordinal))
            {
                Plugin.Instance?.Logger?.Info("[VersionCheck] Manual check triggered");
                Plugin.ClearUpgradeStatus();
                _ = Plugin.TriggerManualVersionCheck();
                Options.VersionInfoList = BuildVersionInfoList(Options.EnableVersionCheck);
                return Task.FromResult<IPluginUIView>(this);
            }

            if (string.Equals(commandId, AboutOptions.AboutUpgradeCommandId, StringComparison.Ordinal))
            {
                if (!Plugin.HasUpdate || string.IsNullOrEmpty(Plugin.LatestVersion))
                {
                    Options.VersionInfoList = BuildVersionInfoList(Options.EnableVersionCheck);
                    return Task.FromResult<IPluginUIView>(this);
                }

                return Task.FromResult<IPluginUIView>(new AboutUpgradeConfirmDialogView(PluginId, this));
            }

            return base.RunCommand(itemId, commandId, data);
        }

        public override Task<IPluginUIView> OnSaveCommand(string itemId, string commandId, string data)
        {
            var options = _store.ReloadOptions();
            var versionCheck = options.VersionCheckOptions ?? (options.VersionCheckOptions = new VersionCheckSubOptions());
            versionCheck.EnableVersionCheck = Options.EnableVersionCheck;
            // AboutOptions.VersionInfoList（关于列表）是渲染态字段，不写回配置；PluginOptionsStore 保存前统一清理。
            _store.SetOptions(options);
            Options.VersionInfoList = BuildVersionInfoList(Options.EnableVersionCheck);

            return base.OnSaveCommand(itemId, commandId, data);
        }
    }

    /// <summary>
    /// 「现在升级」确认弹窗：确认后启动升级并回到关于页（进度由既有注入轮询刷新），
    /// 取消直接回关于页、不做任何改动。
    /// </summary>
    internal class AboutUpgradeConfirmDialogView : PluginDialogView
    {
        /// <summary>确认弹窗的 ContentData：标题/说明来自资源，警示语作为 warning 状态条展示。</summary>
        public sealed class ConfirmOptions : EditableOptionsBase
        {
            public override string EditorTitle => Resources.About_Upgrade_DialogTitle;

            public override string EditorDescription => string.Format(
                CultureInfo.CurrentCulture,
                Resources.About_Upgrade_DialogDescription,
                Plugin.LatestVersion ?? string.Empty);

            public StatusItem MessageStatus { get; set; } = new StatusItem();
        }

        private readonly AboutPageView _pageView;

        public AboutUpgradeConfirmDialogView(string pluginId, AboutPageView pageView)
            : base(pluginId)
        {
            _pageView = pageView;
            ContentData = new ConfirmOptions
            {
                MessageStatus = new StatusItem(string.Empty, Resources.About_Upgrade_Warning, ItemStatus.Warning),
            };
            OKButtonCaption = Resources.About_Upgrade_Confirm;
        }

        public override Task<IPluginUIView> RunCommand(string itemId, string commandId, string data)
        {
            if (string.Equals(commandId, "DialogOk", StringComparison.Ordinal))
            {
                _ = Plugin.StartUpgradeAsync();
                return Task.FromResult<IPluginUIView>(_pageView.CreateRefreshedView());
            }

            if (string.Equals(commandId, "DialogCancel", StringComparison.Ordinal)
                || string.Equals(commandId, "CancelEdit", StringComparison.Ordinal))
            {
                return Task.FromResult<IPluginUIView>(_pageView);
            }

            return base.RunCommand(itemId, commandId, data);
        }
    }
}
