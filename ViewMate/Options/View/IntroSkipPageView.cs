using Emby.Web.GenericEdit.Elements;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Plugins.UI.Views;
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using ViewMate.Community;
using ViewMate.IntroSkip;
using ViewMate.Options.Store;
using ViewMate.Options.UIBaseClasses.Views;
using ViewMate.Properties;

namespace ViewMate.Options.View
{
    /// <summary>
    /// 「片头尾跳过」tab：只承载运行时开关、两个入口按钮与社区状态行；
    /// 剧集标记管理整体迁入弹窗 1（<see cref="MarkerManagerDialogView"/>），
    /// 本页零标记管理区字段残留。
    /// 条件显隐由 <see cref="IntroSkipOptions"/> 的 VisibleCondition 声明，
    /// 本视图只负责「检测关时把时长两字段一并折叠」所需的渲染期临时归零（不改持久化值）。
    /// </summary>
    internal class IntroSkipPageView : PluginPageView, IMarkerHostView
    {
        private readonly PluginInfo _pluginInfo;
        private readonly PluginOptionsStore _store;

        private string _saveNotice;

        /// <summary>
        /// 「时长配置」的**真实持久化值**（未经渲染期归零）。检测关时该字段被隐藏，
        /// 客户端仍会带回隐藏字段的 false —— 服务端无法与「用户取消勾选」区分；
        /// 因此检测关时的任何提交都不改变它，只有检测开着时的提交才更新。
        /// 它同时是渲染期归零的还原来源（切回检测开时勾选状态照旧）。
        /// </summary>
        private bool _persistedShowDuration;

        /// <summary>
        /// 弹窗 1 需要它做「媒体库 / 剧集 / 季 / 集」查询；服务本身无状态、可安全共享。
        /// </summary>
        private readonly IntroMarkerAdminService _admin;

        public IntroSkipPageView(PluginInfo pluginInfo, PluginOptionsStore store, bool deferRebuild = false)
            : base(pluginInfo.Id)
        {
            _pluginInfo = pluginInfo;
            _store = store;

            // 用 ReloadOptions() 从磁盘取权威值（GetOptions() 可能返回被历史版本污染的缓存实例）；
            // 再复制一份供本视图使用 —— 视图的渲染期归零、表单回填只动副本，缓存与磁盘不动。
            // 运行时开关以 Options（观影助手.json）为唯一真源，不再从旧 PluginConfiguration 覆盖。
            var options = _store.ReloadOptions();
            var view = CloneOptions(options.IntroSkipOptions);
            _persistedShowDuration = view.ShowDurationSettings;

            ContentData = view;

            var plugin = Plugin.Instance;
            _admin = new IntroMarkerAdminService(
                plugin.LibraryManager,
                plugin.ItemRepository,
                plugin.UserDataManager,
                plugin.UserManager,
                plugin.Logger);

            NormalizeViewState();
            ApplyCommunityStatus();
        }

        /// <summary>
        /// 复制一份 Options 供本视图使用（深拷贝）。视图对副本做渲染期归零、
        /// 表单值回填，都不再触碰 store 缓存里那份，缓存与磁盘始终保存持久化真实值。
        /// JSON 往返与项目现有序列化链路一致；万一失败退回浅拷贝（只损失隔离，不影响功能）。
        /// </summary>
        private static IntroSkipOptions CloneOptions(IntroSkipOptions source)
        {
            if (source == null)
            {
                return new IntroSkipOptions();
            }

            try
            {
                return JsonSerializer.Deserialize<IntroSkipOptions>(
                    JsonSerializer.Serialize(source));
            }
            catch (Exception)
            {
                return source;
            }
        }

        private IntroSkipOptions Options => (IntroSkipOptions)ContentData;

        /// <summary>
        /// 页头说明为了与主开关隔行，在 <see cref="IntroSkipOptions.EditorDescription"/>
        /// 末尾追加了一个 U+00A0 占位行（仅用于表单顶部渲染）。SubCaption 是页面副标题，
        /// 复用它会把那个空白行带过去，这里回退成不带占位的纯文案（内容一字未改）；
        /// 保存成功后显示回执（与拼音页同一机制）。
        /// </summary>
        public override string SubCaption => string.IsNullOrEmpty(_saveNotice)
            ? Resources.IntroMarker_Page_RefreshMetadataHint
            : _saveNotice;

        // ── IMarkerHostView（兼容旧容器路径：页面直接承载列表时回执走这里） ──

        public IPluginUIView HostView => this;

        public IPluginUIView CreateMarkersRefreshedView(string notice)
        {
            var view = new IntroSkipPageView(_pluginInfo, _store);
            view._saveNotice = notice;
            return view;
        }

        /// <summary>弹窗 2 保存成功后回主 tab：重建视图以刷新状态行，并带上保存回执。</summary>
        internal IntroSkipPageView CreateConfigSavedView(string notice)
        {
            var view = new IntroSkipPageView(_pluginInfo, _store);
            view._saveNotice = notice;
            return view;
        }

        // ── 命令路由 ──

        public override Task<IPluginUIView> RunCommand(string itemId, string commandId, string data)
        {
            // 页面级保存/返回必须交给基类：宿主只有拿到 null 才会转去调 OnSaveCommand。
            if (string.Equals(commandId, "PageSave", StringComparison.Ordinal)
                || string.Equals(commandId, "PageBack", StringComparison.Ordinal))
            {
                return base.RunCommand(itemId, commandId, data);
            }

            ApplyFormData(data);

            if (string.Equals(commandId, "EditMarkerManager", StringComparison.Ordinal))
            {
                // 弹窗 1：剧集标记管理（搜索 / 过滤 / 三级下拉 / 集列表 / 状态卡）。
                return Task.FromResult<IPluginUIView>(
                    new MarkerManagerDialogView(PluginId, _pluginInfo, _store, _admin, this));
            }

            if (string.Equals(commandId, "EditCommunityData", StringComparison.Ordinal))
            {
                // 弹窗 2：社区数据配置（共享开关 + 两把 key + 说明）。
                return Task.FromResult<IPluginUIView>(
                    new CommunityDataDialogView(PluginId, _store, this));
            }

            return Task.FromResult<IPluginUIView>(this);
        }

        public override Task<IPluginUIView> OnSaveCommand(string itemId, string commandId, string data)
        {
            ApplyFormData(data);

            var options = _store.ReloadOptions();

            // 只把运行时开关写回存储：两个入口按钮/状态行是渲染态，不进 JSON 配置。
            // ShowDurationSettings 已改为持久化字段（与 EnableIntroSkip 等同规格），
            // 必须进白名单，否则「勾选时长配置 → 保存 → 切出再切回」会丢掉勾选（旧缺陷）。
            // 落盘一律用 _persistedShowDuration（真实持久化值）：检测关时 Options.ShowDurationSettings
            // 已被渲染期归零，直接落盘会把持久化值抹掉。
            var clean = new IntroSkipOptions
            {
                EnableIntroSkip = Options.EnableIntroSkip,
                ShowDurationSettings = _persistedShowDuration,
                MaxIntroDurationSeconds = Options.MaxIntroDurationSeconds,
                MaxCreditsDurationSeconds = Options.MaxCreditsDurationSeconds,
                EnableIntroBackfill = Options.EnableIntroBackfill,
                EnableCommunityData = Options.EnableCommunityData,
                EnableCommunityFetch = Options.EnableCommunityFetch,
            };

            // CommunityStatus/ProviderCoverageStatus 是渲染态字段：clean 不携带它们，
            // 且 PluginOptionsStore.SetOptions 保存前统一清理，不会落盘。
            options.IntroSkipOptions = clean;
            _store.SetOptions(options);

            // 状态行读的是 Options（刚写盘的最新值），保存后立刻刷新。
            ApplyCommunityStatus();

            return base.OnSaveCommand(itemId, commandId, data);
        }

        // ── 视图态与状态行 ──

        /// <summary>
        /// 检测关 → 「时长配置」行与两个时长字段一并折叠；时长配置开关 → 控制两个时长字段。
        /// 显隐由 <see cref="IntroSkipOptions"/> 上的 VisibleCondition 声明、客户端
        /// applyPropertyConditions 消费 —— 服务端**不再**把 ShowDurationSettings 归零：
        /// 该字段被隐藏时若归零，客户端带回的表单值就会把持久化真实值抹掉（实测：
        /// 检测关保存一次后，再打开检测时长配置仍是未勾选），与「归零只限渲染期」的要求冲突。
        /// 保持真实值还有个好处：字段随检测重新显示时，勾选状态天然就是上次保存的状态。
        /// </summary>
        private void NormalizeViewState()
        {
            // 仅保留调用点语义；字段值一律保持持久化真实值（显隐交给 VisibleCondition）。
        }

        /// <summary>
        /// 社区状态行：社区增强关闭时显示「社区数据未启用」，
        /// 开启时显示「获取：开/关 ｜ 共享：开/关 ｜ 刮削源：… ｜ Key：已配置/未配置」。
        /// 必须非 null（客户端 spinner）。
        /// </summary>
        private void ApplyCommunityStatus()
        {
            if (!CommunityOptions.DataEnabled)
            {
                Options.CommunityStatus = new StatusItem(
                    Resources.Community_StatusTitle,
                    Resources.Community_StatusDisabled,
                    ItemStatus.None);
                ApplyProviderCoverageStatus();
                return;
            }

            var summary = FormatCommunitySummary(
                Options.EnableCommunityFetch ? Resources.Community_State_On : Resources.Community_State_Off,
                CommunityOptions.ShareEnabled ? Resources.Community_State_On : Resources.Community_State_Off,
                DescribeScrapeSources(CommunityOptions.EnabledScrapeSources()),
                DescribeKeys());

            Options.CommunityStatus = new StatusItem(
                Resources.Community_StatusTitle,
                summary,
                ItemStatus.Succeeded);

            ApplyProviderCoverageStatus();
        }

        /// <summary>
        /// 「元数据下载器」缺口只读状态行：与 CommunityMarkerProvider.IsFetcherEnabled 同源，
        /// 运行时按 ILibraryManager.GetVirtualFolders() 计算（不硬编码库名/数量/路径）。
        /// </summary>
        private void ApplyProviderCoverageStatus()
        {
            var missing = CommunityMarkerProvider.FindLibrariesWithoutProvider(Plugin.Instance?.LibraryManager);
            Options.ProviderCoverageStatus = new StatusItem(
                Resources.Community_ProviderStatusTitle,
                CommunityMarkerProvider.DescribeMissingProviderLibraries(missing),
                missing.Count > 0 ? ItemStatus.Warning : ItemStatus.Succeeded);
        }

        /// <summary>社区状态行文本（纯函数，便于离线断言）。</summary>
        internal static string FormatCommunitySummary(string fetch, string shared, string sources, string key)
        {
            return string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                Resources.Community_StatusSummary,
                fetch,
                shared,
                sources,
                key);
        }

        /// <summary>刮削源段文本：按固定优先序把启用项以 / 连接；一个都没勾选时显示「未勾选」。</summary>
        internal static string DescribeScrapeSources(IEnumerable<string> sources)
        {
            var list = sources == null ? new List<string>() : new List<string>(sources);
            return list.Count == 0
                ? Resources.Community_Source_None
                : string.Join("/", list);
        }

        private static string DescribeKeys()
        {
            var theIntroDb = string.IsNullOrWhiteSpace(CommunityOptions.TheIntroDbKey)
                ? Resources.Community_Key_NotSet
                : Resources.Community_Key_Set;
            var introDb = string.IsNullOrWhiteSpace(CommunityOptions.IntroDbKey)
                ? Resources.Community_Key_NotSet
                : Resources.Community_Key_Set;
            return string.Format(System.Globalization.CultureInfo.CurrentCulture, "TheIntroDB {0} / IntroDB {1}", theIntroDb, introDb);
        }

        /// <summary>把提交上来的表单值写回选项对象（postback 后用户已选值不丢）。</summary>
        private void ApplyFormData(string data)
        {
            if (string.IsNullOrWhiteSpace(data)) return;

            try
            {
                using (var document = JsonDocument.Parse(data))
                {
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) return;

                    Options.EnableIntroSkip = FormDataReader.ReadBool(root, nameof(Options.EnableIntroSkip), Options.EnableIntroSkip);
                    Options.ShowDurationSettings = FormDataReader.ReadBool(root, nameof(Options.ShowDurationSettings), Options.ShowDurationSettings);
                    Options.EnableIntroBackfill = FormDataReader.ReadBool(root, nameof(Options.EnableIntroBackfill), Options.EnableIntroBackfill);
                    Options.EnableCommunityData = FormDataReader.ReadBool(root, nameof(Options.EnableCommunityData), Options.EnableCommunityData);
                    Options.EnableCommunityFetch = FormDataReader.ReadBool(root, nameof(Options.EnableCommunityFetch), Options.EnableCommunityFetch);

                    // 上面已把整份表单读完（顺序无关，同一提交里「打开检测 + 勾选时长配置」也正确），
                    // 再判定「时长配置」的真实值 —— 检测开着时表单提交才是用户意图；检测关时该字段被隐藏，
                    // 客户端带回的是隐藏值，一律不作为修改依据（否则关闭检测保存会误清勾选状态）。
                    if (Options.EnableIntroSkip)
                    {
                        _persistedShowDuration = Options.ShowDurationSettings;
                    }
                }
            }
            catch (JsonException)
            {
                // 提交内容不是 JSON：保持当前选项，不阻断命令。
            }

            NormalizeViewState();
        }
    }
}
