using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Plugins.UI;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;
using ViewMate.Options;
using ViewMate.Common;
using ViewMate.Community;
using ViewMate.IntroSkip;
using ViewMate.Options.Store;
using ViewMate.Options.View;
using ViewMate.Pinyin;
using ViewMate.StrmProbe;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
#nullable disable
namespace ViewMate
{
    public class Plugin : BasePlugin<PluginConfiguration>, IHasUIPages, IServerEntryPoint, IHasThumbImage
    {
        private List<IPluginUIPageController> _pages;
        public readonly PluginOptionsStore MainOptionsStore;
        public static Plugin Instance { get; private set; }

        private readonly Guid _id = new Guid("63c322b7-a371-41a3-b11f-04f8418b37d8");
        public readonly ILogger Logger;
        public readonly IApplicationHost ApplicationHost;
        public new readonly IApplicationPaths ApplicationPaths;
        public readonly IServerConfigurationManager ConfigurationManager;
        public readonly ILibraryManager LibraryManager;

        // ── 标记管理界面所需的只读依赖（构造注入后供视图层复用） ──
        public readonly IItemRepository ItemRepository;
        public readonly IUserDataManager UserDataManager;
        public readonly IUserManager UserManager;
        public readonly IMediaProbeManager MediaProbeManager;
        public readonly ITaskManager TaskManager;

        // ── IntroSkip（片头尾跳过） ──
        /// <summary>
        /// 社区查询与版本检查走 Emby 自己的 IHttpClient（连接池 / DNS / 代理策略统一），
        /// 插件不新建 HttpClient。
        /// </summary>
        internal static IHttpClient SharedHttpClient { get; private set; }

        public static ChapterMarkerApi ChapterMarkerApi { get; private set; }
        public static PlaySessionMonitor PlaySessionMonitor { get; private set; }

        // ── PinyinSearch（拼音搜索） ──
        public static PinyinSearchService PinyinSearch { get; private set; }

        // ── PinyinSortName（拼音排序名） ──
        public static PinyinSortNameService PinyinSortName { get; private set; }

        /// <summary>
        /// PinyinSortName 的运行时开关。由配置保存时调用。
        /// 可安全重复调用 —— 内部自行处理创建与销毁。
        /// </summary>
        public static void SetPinyinSortNameEnabled(bool enable)
        {
            if (enable && PinyinSortName == null)
            {
                var logger = Instance?.Logger;
                var libMgr = Instance?.LibraryManager;
                if (logger == null || libMgr == null) return;
                logger.Info("[PinyinSortName] Enabling from config save...");
                PinyinSortName = new PinyinSortNameService(libMgr, logger);
                PinyinSortName.BackfillAll();
            }
            else if (!enable && PinyinSortName != null)
            {
                PinyinSortName.SetEnabled(false);
                PinyinSortName.Dispose();
                PinyinSortName = null;
            }
            else if (enable && PinyinSortName != null)
            {
                // 已启用 —— 需要时重新应用一次
                PinyinSortName.SetEnabled(true);
            }
        }

        // ── IntroBackfill（片头尾回填） ──
        public static IntroBackfillService IntroBackfill { get; private set; }

        // ── IntroMarkerSelfHeal（手动标记自愈） ──
        public static IntroMarkerSelfHealService IntroMarkerSelfHeal { get; private set; }

        // ── StrmProbe（STRM 媒体信息探测与失效清理） ──
        public static StrmProbeService StrmProbe { get; private set; }

        /// <summary>
        /// STRM 媒体信息服务的运行时开关/配置应用（照 SetPinyinSortNameEnabled 模式）。
        /// 可安全重复调用：开启时创建或更新配置，关闭时真停调度/监听/在跑轮次并释放服务；
        /// 已探测数据与状态文件不回落，重新开启后继续使用。
        /// </summary>
        public static void SetStrmProbeConfig(StrmProbeOptions options)
        {
            var logger = Instance?.Logger;
            if (options == null || !options.EnableStrmProbe)
            {
                if (StrmProbe != null)
                {
                    logger?.Info("[StrmProbe] Disabling (runtime switch off)");
                    try { StrmProbe.Dispose(); }
                    catch (Exception ex) { logger?.Warn("[StrmProbe] Dispose failed: {0}", ex.Message); }
                    StrmProbe = null;
                }
                return;
            }

            if (StrmProbe == null)
            {
                var plugin = Instance;
                if (plugin == null) return;
                logger?.Info("[StrmProbe] Starting StrmProbeService...");
                StrmProbe = new StrmProbeService(
                    plugin.LibraryManager,
                    plugin.ItemRepository,
                    plugin.MediaProbeManager,
                    plugin.TaskManager,
                    logger,
                    options);
                StrmProbe.Start();
            }
            else
            {
                StrmProbe.UpdateConfig(options);
            }
        }

        // ── 版本检查 ──
        public static string LatestVersion { get; private set; }
        public static bool HasUpdate { get; private set; }
        public static bool VersionCheckFailed { get; private set; }
        public static string VersionCheckStatus { get; private set; } = "";

        private const string VersionCheckLatestReleaseUrl = "https://api.github.com/repos/ccwssy/ViewMate/releases/latest";
        private const int VersionCheckTimeoutMs = 10000;
        private const int VersionCheckMaxRetries = 3;
        private const int VersionCheckRetryDelayMs = 10000;
        private static readonly TimeSpan VersionCheckInitialDelay = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan VersionCheckPeriod = TimeSpan.FromHours(24);
        /// <summary>打开「关于」页自动触发版本检查的进程内冷却窗口；手动按钮不受此限。</summary>
        internal static readonly TimeSpan AboutAutoTriggerCooldown = TimeSpan.FromMinutes(10);

        private static readonly object _versionLock = new object();
        private static int _versionCheckInFlight;
        private static int _scheduledVersionCheckCount;
        private static long _lastVersionCheckAttemptUtcTicks;
        private static CancellationTokenSource _versionCheckCts;

        /// <summary>
        /// 旧 PluginConfiguration（XML）→ Options 的一次性迁移。
        /// 规则：仅当 Options 字段仍是默认值、且旧 XML 字段不是旧默认值（用户改动过）时，采用旧值；
        /// Options 里已有非默认值（用户已在观影助手.json 改过）时 Options 优先，不覆盖。
        /// 迁移完成后置 <see cref="PluginOptions.LegacyConfigurationMigrated"/> 并落盘一次，
        /// 此后不再执行，避免把之后在 Options 里改回默认的值又被旧 XML 覆盖。
        /// </summary>
        private void MigrateLegacyConfiguration()
        {
            var store = MainOptionsStore;
            if (store == null)
            {
                return;
            }

            var options = store.GetOptions() ?? new PluginOptions();
            if (options.LegacyConfigurationMigrated)
            {
                return;
            }

            var legacy = base.Configuration ?? new PluginConfiguration();
            var legacyDefaults = new PluginConfiguration();
            var introSkip = options.IntroSkipOptions ?? (options.IntroSkipOptions = new IntroSkipOptions());
            var introDefaults = new IntroSkipOptions();
            var pinyin = options.PinyinOptions ?? (options.PinyinOptions = new ViewMate.Pinyin.PinyinOptions());
            var pinyinDefaults = new ViewMate.Pinyin.PinyinOptions();
            var share = options.CommunityShareOptions ?? (options.CommunityShareOptions = new CommunityShareOptions());
            var shareDefaults = new CommunityShareOptions();
            var versionCheck = options.VersionCheckOptions ?? (options.VersionCheckOptions = new VersionCheckSubOptions());
            var versionDefaults = new VersionCheckSubOptions();

            var changed = false;
            changed |= MigrateBool(legacy.EnableIntroSkip, legacyDefaults.EnableIntroSkip, introSkip.EnableIntroSkip, introDefaults.EnableIntroSkip, value => introSkip.EnableIntroSkip = value);
            changed |= MigrateInt(legacy.MaxIntroDurationSeconds, legacyDefaults.MaxIntroDurationSeconds, introSkip.MaxIntroDurationSeconds, introDefaults.MaxIntroDurationSeconds, value => introSkip.MaxIntroDurationSeconds = value);
            changed |= MigrateInt(legacy.MaxCreditsDurationSeconds, legacyDefaults.MaxCreditsDurationSeconds, introSkip.MaxCreditsDurationSeconds, introDefaults.MaxCreditsDurationSeconds, value => introSkip.MaxCreditsDurationSeconds = value);
            changed |= MigrateBool(legacy.EnableIntroBackfill, legacyDefaults.EnableIntroBackfill, introSkip.EnableIntroBackfill, introDefaults.EnableIntroBackfill, value => introSkip.EnableIntroBackfill = value);
            changed |= MigrateBool(legacy.EnableCommunityData, legacyDefaults.EnableCommunityData, introSkip.EnableCommunityData, introDefaults.EnableCommunityData, value => introSkip.EnableCommunityData = value);
            changed |= MigrateBool(legacy.EnableCommunityFetch, legacyDefaults.EnableCommunityFetch, introSkip.EnableCommunityFetch, introDefaults.EnableCommunityFetch, value => introSkip.EnableCommunityFetch = value);
            changed |= MigrateBool(legacy.EnableCommunityShare, legacyDefaults.EnableCommunityShare, share.EnableCommunityShare, shareDefaults.EnableCommunityShare, value => share.EnableCommunityShare = value);
            changed |= MigrateString(legacy.TheIntroDbApiKey, legacyDefaults.TheIntroDbApiKey, share.TheIntroDbApiKey, shareDefaults.TheIntroDbApiKey, value => share.TheIntroDbApiKey = value);
            changed |= MigrateString(legacy.IntroDbApiKey, legacyDefaults.IntroDbApiKey, share.IntroDbApiKey, shareDefaults.IntroDbApiKey, value => share.IntroDbApiKey = value);
            changed |= MigrateBool(legacy.EnablePinyinSearch, legacyDefaults.EnablePinyinSearch, pinyin.EnablePinyinSearch, pinyinDefaults.EnablePinyinSearch, value => pinyin.EnablePinyinSearch = value);
            changed |= MigrateBool(legacy.EnablePinyinSortName, legacyDefaults.EnablePinyinSortName, pinyin.EnablePinyinSortName, pinyinDefaults.EnablePinyinSortName, value => pinyin.EnablePinyinSortName = value);
            changed |= MigrateBool(legacy.EnableVersionCheck, legacyDefaults.EnableVersionCheck, versionCheck.EnableVersionCheck, versionDefaults.EnableVersionCheck, value => versionCheck.EnableVersionCheck = value);

            options.LegacyConfigurationMigrated = true;
            store.SetOptions(options);
            Logger?.Info(
                "[Options] 旧 PluginConfiguration → 观影助手.json 一次性迁移完成：changed={0}（此后以 Options 为唯一真源，旧 XML 只读）",
                changed);
        }

        private static bool MigrateBool(bool legacyValue, bool legacyDefault, bool optionValue, bool optionDefault, Action<bool> apply)
        {
            if (optionValue != optionDefault || legacyValue == legacyDefault)
            {
                return false;
            }

            apply(legacyValue);
            return true;
        }

        private static bool MigrateInt(int legacyValue, int legacyDefault, int optionValue, int optionDefault, Action<int> apply)
        {
            if (optionValue != optionDefault || legacyValue == legacyDefault)
            {
                return false;
            }

            apply(legacyValue);
            return true;
        }

        private static bool MigrateString(string legacyValue, string legacyDefault, string optionValue, string optionDefault, Action<string> apply)
        {
            var legacy = legacyValue ?? string.Empty;
            var option = optionValue ?? string.Empty;
            if (!string.Equals(option, optionDefault ?? string.Empty, StringComparison.Ordinal)
                || string.Equals(legacy, legacyDefault ?? string.Empty, StringComparison.Ordinal))
            {
                return false;
            }

            apply(legacy);
            return true;
        }

        public Plugin(IApplicationHost applicationHost, IApplicationPaths applicationPaths, ILogManager logManager,
            IServerConfigurationManager configurationManager,
            ILibraryManager libraryManager, IXmlSerializer xmlSerializer, IItemRepository itemRepository,
            ISessionManager sessionManager, IUserDataManager userDataManager, IUserManager userManager,
            IHttpClient httpClient, IMediaProbeManager mediaProbeManager, ITaskManager taskManager)
            : base(applicationPaths, xmlSerializer)
        {
            Instance = this;
            Logger = logManager.GetLogger(Name);
            Logger.Info("观影助手 Start");
            ApplicationHost = applicationHost;
            ApplicationPaths = applicationPaths;
            ConfigurationManager = configurationManager;

            MainOptionsStore = new PluginOptionsStore(applicationHost, Logger, Name);

            LibraryManager = libraryManager;
            ItemRepository = itemRepository;
            UserDataManager = userDataManager;
            UserManager = userManager;
            SharedHttpClient = httpClient;
            MediaProbeManager = mediaProbeManager;
            TaskManager = taskManager;

            DefaultUICulture = new CultureInfo(configurationManager.Configuration.UICulture);

            // ── 初始化 IntroSkip 各组件 ──
            ChapterMarkerApi = new ChapterMarkerApi(libraryManager, itemRepository, Logger);
            PlaySessionMonitor = new PlaySessionMonitor(libraryManager, sessionManager, Logger);
        }

        public void Run() => Initialize();
        public void Dispose()
        {
            // 版本检查：取消调度延迟与在途请求（不 Dispose CTS，避免在途代码引用已释放令牌）。
            var versionCheckCts = _versionCheckCts;
            _versionCheckCts = null;
            try { versionCheckCts?.Cancel(); }
            catch (Exception ex) { Logger?.Warn("[VersionCheck] Cancel failed: {0}", ex.Message); }

            // 社区缓存节流落盘：插件停止/卸载时把未落盘的内存缓存强制写盘（失败只 Warn）。
            CommunityDiskCache.Flush(Logger);
            try { StrmProbe?.Dispose(); }
            catch (Exception ex) { Logger?.Warn("[StrmProbe] Dispose failed: {0}", ex.Message); }
            StrmProbe = null;
            IntroMarkerSelfHeal?.Dispose();
            PlaySessionMonitor?.Dispose();
            PinyinSearch?.Dispose();
            PinyinSortName?.Dispose();
        }

        private void Initialize()
        {
            // 唯一配置真源 = MainOptionsStore（观影助手.json）；旧 PluginConfiguration（XML）只在首次启动迁移一次。
            MigrateLegacyConfiguration();
            var options = MainOptionsStore?.GetOptions() ?? new PluginOptions();
            var introSkipOptions = options.IntroSkipOptions ?? new IntroSkipOptions();
            var pinyinOptions = options.PinyinOptions ?? new ViewMate.Pinyin.PinyinOptions();
            var versionCheckOptions = options.VersionCheckOptions ?? new VersionCheckSubOptions();

            // ── 启动 StrmProbe（若配置中已启用；默认关闭，老配置升级不自动开跑） ──
            StrmProbeStateStore.SetLogger(Logger);
            try
            {
                var strmOptions = options.StrmProbeOptions;
                if (strmOptions != null && strmOptions.EnableStrmProbe)
                {
                    Logger.Info("[StrmProbe] Starting from configuration...");
                    SetStrmProbeConfig(strmOptions);
                }
                else
                {
                    Logger.Info("[StrmProbe] Disabled by configuration");
                    StrmProbe = null;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("[StrmProbe] Initialize failed: {0}", ex.Message);
                StrmProbe = null;
            }

            // ── 启动 StrmProbe（若配置中已启用；默认关闭，老配置升级不自动开跑） ──
            StrmProbeStateStore.SetLogger(Logger);
            try
            {
                var strmOptions = MainOptionsStore?.GetOptions()?.StrmProbeOptions;
                if (strmOptions != null && strmOptions.EnableStrmProbe)
                {
                    Logger.Info("[StrmProbe] Starting from configuration...");
                    SetStrmProbeConfig(strmOptions);
                }
                else
                {
                    Logger.Info("[StrmProbe] Disabled by configuration");
                    StrmProbe = null;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("[StrmProbe] Initialize failed: {0}", ex.Message);
                StrmProbe = null;
            }

            // ── 覆盖文件缺失时落一份示例模板 ──
            // 只在插件启动时检查一次，与拼音服务初始化同阶段，且刻意放在 PinyinSearch
            // 之前：模板落盘后，本次启动的拼音流程看到的就是「文件已存在」。
            // 不做定时检查（避免与自愈轮次、FTS 扫描抢 IO）；
            // 文件已存在时一律不动、不记日志；目录不存在时只 Warn 跳过；
            // 任何失败只 Warn，绝不影响插件加载。
            PinyinOverridesFileService.EnsureSampleTemplateIfMissing();

            // ── 启动 IntroSkip（若配置中已启用） ──
            if (introSkipOptions.EnableIntroSkip)
            {
                Logger.Info("[IntroSkip] Starting PlaySessionMonitor...");
                PlaySessionMonitor.MaxIntroDurationTicks = TimeSpan.FromSeconds(introSkipOptions.MaxIntroDurationSeconds).Ticks;
                PlaySessionMonitor.MaxCreditsDurationTicks = TimeSpan.FromSeconds(introSkipOptions.MaxCreditsDurationSeconds).Ticks;
                PlaySessionMonitor.Start();            }
            else
            {
                Logger.Info("[IntroSkip] Disabled by configuration");
            }

            // ── 启动 PinyinSearch（若已启用） ──
            if (pinyinOptions.EnablePinyinSearch)
            {
                Logger.Info("[PinyinSearch] Starting PinyinSearchService...");
                PinyinSearch = new PinyinSearchService(LibraryManager, Logger);
                // 延后的后台扫描 —— 非阻塞、分批执行。
                // 避免在性能较弱的 ARM 硬件上造成 SQLite 写锁拥塞。
                PinyinSearch.ProcessAllPendingDeferred();
            }
            else
            {
                Logger.Info("[PinyinSearch] Disabled by configuration");
                PinyinSearch = null;
            }

            // ── 启动 PinyinSortName（若已启用） ──
            if (pinyinOptions.EnablePinyinSortName)
            {
                Logger.Info("[PinyinSortName] Starting PinyinSortNameService...");
                PinyinSortName = new PinyinSortNameService(LibraryManager, Logger);
                PinyinSortName.BackfillAll(startupDelayMs: 60000); // 启动延后 60 秒，给 Emby 启动让路
            }
            else
            {
                Logger.Info("[PinyinSortName] Disabled by configuration");
                PinyinSortName = null;
            }

            // ── 启动 IntroBackfill（若已启用） ──
            if (introSkipOptions.EnableIntroBackfill)
            {
                Logger.Info("[IntroBackfill] Starting IntroBackfillService...");
                var introBackfill = new IntroBackfillService(ChapterMarkerApi, Logger);
                IntroBackfill = introBackfill;
                // 延后的后台扫描 —— 非阻塞、全库读写，
                // 绝不能阻塞 Emby 启动（与 PinyinSearch / PinyinSortName 相同的
                // 60 秒模式）。IntroBackfillService 内部没有自己的延时，
                // 因此这里是唯一的延时 —— 不会出现启动延时叠加。
                Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(60));
                    try { introBackfill.BackfillMissing(); }
                    catch (Exception ex) { Logger.Error("[IntroBackfill] Initial scan failed", ex); }
                });
            }
            else
            {
                Logger.Info("[IntroBackfill] Disabled by configuration");
                IntroBackfill = null;
            }

            // ── 启动 IntroMarkerSelfHeal（手动标记自愈） ──
            // Emby 的缩略图/章节图片刷新会用媒体文件章节**全量替换** Chapters3，
            // 插件写入的 #ECS 手动标记会被抹掉；自愈按覆盖表周期校验并补回
            // （或把被写回的标记再次抑制）。无条件启动：它只遍历覆盖表条目，
            // 正常轮零写入、零 Info 日志。
            // 独立定时器（启动 +150 秒首轮，其后每 10 分钟一轮），刻意避开
            // 拼音链路 5 分钟整点相位，也不与 FtsScanScheduler 共享任何调度工具。
            Logger.Info("[IntroMarker] Starting IntroMarkerSelfHealService...");
            IntroMarkerSelfHeal = new IntroMarkerSelfHealService(ChapterMarkerApi, LibraryManager, Logger);
            IntroMarkerSelfHeal.Start();

            // ── 版本检查（启动 5 分钟后首查，之后每 24 小时一次；失败 3 × 10s 重试后仍按周期继续） ──
            if (versionCheckOptions.EnableVersionCheck)
            {
                VersionCheckStatus = ""; // 未开始检查
                Instance?.Logger?.Info(
                    "[VersionCheck] Will check in {0} minutes... (trigger=startup, then every {1}h)",
                    VersionCheckInitialDelay.TotalMinutes, VersionCheckPeriod.TotalHours);
            }
            else
            {
                Instance?.Logger?.Info("[VersionCheck] Disabled by configuration");
                VersionCheckStatus = "已禁用";
            }

            _versionCheckCts = new CancellationTokenSource();
            var versionCheckToken = _versionCheckCts.Token;
            Task.Run(() => RunVersionCheckLoopAsync(
                versionCheckToken, VersionCheckInitialDelay, VersionCheckPeriod, RunScheduledVersionCheckAsync));
        }

        /// <summary>
        /// 版本检查调度循环：先等 <paramref name="initialDelay"/> 再首查，之后每 <paramref name="period"/> 一次；
        /// 每个周期读取当前 EnableVersionCheck（关闭即不发请求、状态「已禁用」）；令牌取消即正常退出。
        /// 生产用 <see cref="VersionCheckInitialDelay"/> / <see cref="VersionCheckPeriod"/>，fixture 可注入短间隔。
        /// </summary>
        internal static async Task RunVersionCheckLoopAsync(
            CancellationToken ct,
            TimeSpan initialDelay,
            TimeSpan period,
            Func<CancellationToken, Task> check)
        {
            try
            {
                await Task.Delay(initialDelay, ct).ConfigureAwait(false);

                while (!ct.IsCancellationRequested)
                {
                    if (IsVersionCheckEnabled())
                    {
                        try
                        {
                            await check(ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            Instance?.Logger?.Warn("[VersionCheck] Scheduled check failed (won't stop the loop): {0}", ex.Message);
                        }
                    }
                    else
                    {
                        if (Volatile.Read(ref _versionCheckInFlight) == 0)
                        {
                            lock (_versionLock)
                            {
                                VersionCheckFailed = false;
                                VersionCheckStatus = "已禁用";
                            }
                        }

                        Instance?.Logger?.Info("[VersionCheck] Scheduled check skipped: disabled by configuration");
                    }

                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    Instance?.Logger?.Info("[VersionCheck] next check in {0} (periodic)", DescribeVersionCheckInterval(period));

                    await Task.Delay(period, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // 插件 Dispose / 停用：正常退出，不记异常。
            }
            catch (Exception ex)
            {
                Instance?.Logger?.Warn("[VersionCheck] Schedule loop stopped unexpectedly: {0}", ex.Message);
            }

            Instance?.Logger?.Info("[VersionCheck] Schedule loop exited");
        }

        private static string DescribeVersionCheckInterval(TimeSpan interval)
        {
            if (interval >= TimeSpan.FromHours(1))
            {
                return string.Format(CultureInfo.InvariantCulture, "{0:0.##}h", interval.TotalHours);
            }

            return string.Format(CultureInfo.InvariantCulture, "{0:0.##}s", interval.TotalSeconds);
        }

        internal static bool IsVersionCheckEnabled()
        {
            var options = Instance?.MainOptionsStore?.GetOptions();
            return options?.VersionCheckOptions?.EnableVersionCheck ?? false;
        }

        /// <summary>调度循环的生产检查委托：首次（startup）与之后的周期（periodic）标注触发来源。</summary>
        internal static Task RunScheduledVersionCheckAsync(CancellationToken ct)
        {
            var trigger = Interlocked.Exchange(ref _scheduledVersionCheckCount, 1) == 0 ? "startup" : "periodic";
            return CheckForUpdatesAsync(trigger, VersionCheckMaxRetries, VersionCheckRetryDelayMs, ct);
        }

        /// <summary>
        /// 打开「关于」页时后台触发一次版本检查：已启用且在冷却窗口外才触发，不阻塞页面加载。
        /// 手动「立即检查更新」按钮走 <see cref="CheckForUpdatesAsync(int, int)"/>，不受该冷却限制。
        /// </summary>
        internal static Task TriggerAboutVersionCheck()
        {
            if (!IsVersionCheckEnabled())
            {
                Instance?.Logger?.Debug("[VersionCheck] trigger=about skipped: disabled by configuration");
                return Task.CompletedTask;
            }

            var now = DateTime.UtcNow.Ticks;
            var last = Interlocked.Read(ref _lastVersionCheckAttemptUtcTicks);
            if (last != 0 && now >= last && now - last < AboutAutoTriggerCooldown.Ticks)
            {
                Instance?.Logger?.Debug(
                    "[VersionCheck] trigger=about skipped: cooldown ({0:0}s remaining)",
                    TimeSpan.FromTicks(AboutAutoTriggerCooldown.Ticks - (now - last)).TotalSeconds);
                return Task.CompletedTask;
            }

            return CheckForUpdatesAsync("about", VersionCheckMaxRetries, VersionCheckRetryDelayMs, VersionCheckCancellationToken);
        }

        private static CancellationToken VersionCheckCancellationToken
            => _versionCheckCts?.Token ?? CancellationToken.None;

        public static Task CheckForUpdatesAsync(int maxRetries = VersionCheckMaxRetries, int retryDelayMs = VersionCheckRetryDelayMs)
            => CheckForUpdatesAsync("manual", maxRetries, retryDelayMs, VersionCheckCancellationToken);

        internal static async Task CheckForUpdatesAsync(string trigger, int maxRetries, int retryDelayMs, CancellationToken ct)
        {
            // 并发防重入：同一时刻只允许一个检查在途，重复触发直接跳过（不叠请求、不改状态）。
            if (Interlocked.CompareExchange(ref _versionCheckInFlight, 1, 0) != 0)
            {
                Instance?.Logger?.Debug("[VersionCheck] trigger={0} skipped: another check is already in flight", trigger);
                return;
            }

            try
            {
                Interlocked.Exchange(ref _lastVersionCheckAttemptUtcTicks, DateTime.UtcNow.Ticks);
                lock (_versionLock)
                {
                    VersionCheckFailed = false;
                    VersionCheckStatus = "检查中…";
                }

                Instance?.Logger?.Info(
                    "[VersionCheck] trigger={0} checking {1} (maxRetries={2}, retryDelayMs={3})",
                    trigger, VersionCheckLatestReleaseUrl, maxRetries, retryDelayMs);

                var httpClient = SharedHttpClient;
                if (httpClient == null)
                {
                    Instance?.Logger?.Warn("[VersionCheck] Emby IHttpClient 不可用（未注入），本轮版本检查按失败处理");
                }

                for (int attempt = 1; attempt <= maxRetries; attempt++)
                {
                    try
                    {
                        if (httpClient == null)
                        {
                            throw new InvalidOperationException("Emby IHttpClient 不可用");
                        }

                        var json = await FetchLatestReleaseJsonAsync(httpClient, ct).ConfigureAwait(false);
                        ApplyLatestRelease(json, trigger);
                        return;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        Instance?.Logger?.Info("[VersionCheck] trigger={0} canceled (plugin disposed)", trigger);
                        return;
                    }
                    catch (Exception ex)
                    {
                        Instance?.Logger?.Info($"[VersionCheck] Attempt {attempt}/{maxRetries} failed: {ex.Message}");
                        if (attempt < maxRetries)
                        {
                            try
                            {
                                await Task.Delay(retryDelayMs, ct).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                Instance?.Logger?.Info("[VersionCheck] trigger={0} canceled during retry delay (plugin disposed)", trigger);
                                return;
                            }
                        }
                    }
                }

                lock (_versionLock)
                {
                    VersionCheckFailed = true;
                    VersionCheckStatus = "❌ 检查失败";
                }
                Instance?.Logger?.Info($"[VersionCheck] All {maxRetries} attempts failed — giving up (trigger={trigger})");
            }
            finally
            {
                Interlocked.Exchange(ref _versionCheckInFlight, 0);
            }
        }

        private static async Task<string> FetchLatestReleaseJsonAsync(IHttpClient httpClient, CancellationToken ct)
        {
            var options = new HttpRequestOptions
            {
                Url = VersionCheckLatestReleaseUrl,
                CancellationToken = ct,
                AcceptHeader = "application/json",
                UserAgent = "ViewMate",
                EnableDefaultUserAgent = false,
                TimeoutMs = VersionCheckTimeoutMs,
                CacheMode = CacheMode.None,
                ThrowOnErrorResponse = false,
            };

            using (var response = await httpClient.SendAsync(options, "GET").ConfigureAwait(false))
            {
                var status = (int)response.StatusCode;
                string body = null;
                if (response.Content != null)
                {
                    using (var reader = new StreamReader(response.Content))
                    {
                        body = await reader.ReadToEndAsync().ConfigureAwait(false);
                    }
                }

                if (status < 200 || status >= 300)
                {
                    throw new InvalidOperationException($"GitHub releases/latest 返回 HTTP {status}");
                }

                if (string.IsNullOrEmpty(body))
                {
                    throw new InvalidOperationException("GitHub releases/latest 返回空响应体");
                }

                return body;
            }
        }

        private static void ApplyLatestRelease(string json, string trigger)
        {
            using (var document = System.Text.Json.JsonDocument.Parse(json))
            {
                var tagName = document.RootElement.GetProperty("tag_name").GetString();

                lock (_versionLock)
                {
                    LatestVersion = tagName?.TrimStart('v') ?? "unknown";
                    HasUpdate = Version.TryParse(LatestVersion, out var latestVer)
                        && CurrentVersion != null
                        && latestVer > CurrentVersion;
                    VersionCheckFailed = false;
                    VersionCheckStatus = HasUpdate
                        ? $"v{LatestVersion} ⬆ 有更新"
                        : $"v{LatestVersion} ✅ 已是最新";
                }

                if (HasUpdate)
                    Instance?.Logger?.Info($"[VersionCheck] New version available: {tagName} (current: v{CurrentVersion}) (trigger={trigger})");
                else
                    Instance?.Logger?.Info($"[VersionCheck] Up-to-date: v{LatestVersion} (trigger={trigger})");
            }
        }

        public ImageFormat ThumbImageFormat => ImageFormat.Png;
        public override string Description => $"观影助手 v{Assembly.GetExecutingAssembly().GetName().Version} — 拼音搜索、中文子串搜索、词组级多音字校正、片头片尾跳过、漏集补打、社区数据增强、STRM 媒体信息探测与失效清理、WAL checkpoint";
        public override Guid Id => _id;
        public sealed override string Name => "观影助手";
        public static Version CurrentVersion => Assembly.GetExecutingAssembly().GetName().Version;
        public CultureInfo DefaultUICulture { get; private set; }
        public Stream GetThumbImage()
        {
            var type = typeof(Plugin);
            // 先试新的属性名，不行再逐个回退
            var assembly = type.Assembly;
            // 搜索常见的资源键名
            var names = assembly.GetManifestResourceNames();
            foreach (var n in names)
            {
                if (n.EndsWith("thumb.png", StringComparison.OrdinalIgnoreCase))
                    return assembly.GetManifestResourceStream(n);
            }
            return null;
        }

        public IReadOnlyCollection<IPluginUIPageController> UIPageControllers
        {
            get
            {
                if (_pages == null)
                {
                    PluginInfo basePluginInfo = base.GetPluginInfo();
                    _pages = new List<IPluginUIPageController>
                    {
                        new MainPageController(basePluginInfo, MainOptionsStore)
                    };
                }
                return _pages.AsReadOnly();
            }
        }
    }

    public class PluginConfiguration : BasePluginConfiguration
    {
        // ── IntroSkip 配置 ──
        public bool EnableIntroSkip { get; set; } = false;
        public int MaxIntroDurationSeconds { get; set; } = IntroSkipDefaults.MaxIntroDurationSeconds;
        public int MaxCreditsDurationSeconds { get; set; } = IntroSkipDefaults.MaxCreditsDurationSeconds;

        // ── PinyinSearch 配置 ──
        public bool EnablePinyinSearch { get; set; } = true;

        // ── PinyinSortName 配置 ──
        public bool EnablePinyinSortName { get; set; } = false;

        // ── IntroBackfill 配置 ──
        public bool EnableIntroBackfill { get; set; } = false;

        // ── 社区数据增强配置 ──
        /// <summary>总开关：关 = 查询与共享全部静默。</summary>
        public bool EnableCommunityData { get; set; } = false;

        /// <summary>「自动补打」（获取侧）：刷新元数据时自动查询缺失片段。</summary>
        public bool EnableCommunityFetch { get; set; } = false;

        /// <summary>「共享本机检测结果」（提交侧）。</summary>
        public bool EnableCommunityShare { get; set; } = false;

        /// <summary>TheIntroDB API key（留空 = 匿名，额度更低且不可提交）。</summary>
        public string TheIntroDbApiKey { get; set; } = string.Empty;

        /// <summary>IntroDB API key（留空 = 匿名查询，不可提交）。</summary>
        public string IntroDbApiKey { get; set; } = string.Empty;

        // ── 版本检查配置 ──
        public bool EnableVersionCheck { get; set; } = false;
    }
}