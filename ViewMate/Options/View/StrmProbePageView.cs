using Emby.Web.GenericEdit.Elements;
using Emby.Web.GenericEdit.Elements.List;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Plugins.UI.Views;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ViewMate.Options.Store;
using ViewMate.Options.UIBaseClasses.Views;
using ViewMate.Properties;
using ViewMate.StrmProbe;

namespace ViewMate.Options.View
{
    /// <summary>
    /// 「STRM 媒体信息」tab 视图。
    /// 配置区字段顺序与 §2.1 表一致；只读状态在构造时填充（不参与保存）。
    /// 保存链：白名单写回 JSON → 同步运行时开关 → 消费一次性 Trigger（先复位后执行）。
    /// </summary>
    internal class StrmProbePageView : PluginPageView
    {
        /// <summary>注入 HTML 中的运行时媒体库数据占位符，由 <see cref="BuildLibraryScopePayload"/> 替换。</summary>
        private const string LibraryScopePayloadPlaceholder = "__STRM_PROBE_LIBRARY_SCOPE_PAYLOAD__";

        private static readonly JsonSerializerOptions LibraryScopeJsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };

        private readonly PluginInfo _pluginInfo;
        private readonly PluginOptionsStore _store;
        private string _saveNotice;
        private ItemStatus _saveNoticeStatus = ItemStatus.None;

        public StrmProbePageView(PluginInfo pluginInfo, PluginOptionsStore store)
            : base(pluginInfo.Id)
        {
            _pluginInfo = pluginInfo;
            _store = store;

            var container = store.ReloadOptions();
            var source = container?.StrmProbeOptions;
            ContentData = CloneForView(source);

            BuildStatuses(null, ItemStatus.None);
        }

        private StrmProbeOptions Options => (StrmProbeOptions)ContentData;

        /// <summary>弹窗关闭后回主 tab：重建视图以刷新状态，并带上操作回执。</summary>
        internal StrmProbePageView CreateRefreshedView(string notice)
        {
            var view = new StrmProbePageView(_pluginInfo, _store);
            view._saveNotice = notice;
            view._saveNoticeStatus = ItemStatus.Succeeded;
            view.BuildStatuses(notice, ItemStatus.Succeeded);
            return view;
        }

        public override string SubCaption =>
            (string.IsNullOrEmpty(_saveNotice) ? Resources.StrmProbe_EditorDescription : _saveNotice)
            + BuildPageInjectHtml();

        private string BuildPageInjectHtml()
        {
            return Resources.StrmProbe_PageInjectHtml.Replace(LibraryScopePayloadPlaceholder, BuildLibraryScopePayload());
        }

        /// <summary>
        /// 组装注入到页面脚本里的媒体库下拉数据：只含库名与匹配用 Id，不含 Locations 路径。
        /// </summary>
        private string BuildLibraryScopePayload()
        {
            var folders = TryGetLibraryFolders() ?? new List<VirtualFolderInfo>();
            var payload = new LibraryScopePayload
            {
                Libraries = folders.Select(folder => new LibraryScopeEntry
                {
                    Name = folder.Name ?? string.Empty,
                    MatchIds = new[] { folder.ItemId, folder.Id, folder.Guid }
                        .Where(id => !string.IsNullOrWhiteSpace(id))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                }).ToList(),
                Labels = new LibraryScopeLabels
                {
                    AllLibraries = Resources.StrmProbe_LibraryScope_AllLibraries,
                    SelectedCount = Resources.StrmProbe_LibraryScope_SelectedCount,
                    PanelTitle = Resources.StrmProbe_LibraryScope_PanelTitle,
                    SelectAll = Resources.StrmProbe_LibraryScope_SelectAll,
                    Clear = Resources.StrmProbe_LibraryScope_Clear,
                    Empty = Resources.StrmProbe_LibraryScope_Empty,
                    UnknownHint = Resources.StrmProbe_LibraryScope_UnknownHint,
                },
            };

            return JsonSerializer.Serialize(payload, LibraryScopeJsonOptions);
        }

        private sealed class LibraryScopePayload
        {
            public List<LibraryScopeEntry> Libraries { get; set; }

            public LibraryScopeLabels Labels { get; set; }
        }

        private sealed class LibraryScopeEntry
        {
            public string Name { get; set; }

            public List<string> MatchIds { get; set; }
        }

        private sealed class LibraryScopeLabels
        {
            public string AllLibraries { get; set; }

            public string SelectedCount { get; set; }

            public string PanelTitle { get; set; }

            public string SelectAll { get; set; }

            public string Clear { get; set; }

            public string Empty { get; set; }

            public string UnknownHint { get; set; }
        }

        private static StrmProbeOptions CloneForView(StrmProbeOptions source)
        {
            var s = source ?? new StrmProbeOptions();
            return new StrmProbeOptions
            {
                EnableStrmProbe = s.EnableStrmProbe,
                AutoProbeOnItemAdded = s.AutoProbeOnItemAdded,
                EnableScheduledBackfill = s.EnableScheduledBackfill,
                ScheduleTime = s.ScheduleTime ?? string.Empty,
                ShowAdvancedSettings = s.ShowAdvancedSettings,
                ProbeConcurrency = s.ProbeConcurrency,
                FailureCooldownHours = s.FailureCooldownHours,
                ProbeTimeoutSeconds = s.ProbeTimeoutSeconds,
                LibraryScopeFilter = s.LibraryScopeFilter ?? string.Empty,
                ReProbeOnUrlChangeDays = s.ReProbeOnUrlChangeDays,
                ManualBackfillLimit = s.ManualBackfillLimit,
                TriggerManualBackfill = s.TriggerManualBackfill,
                TriggerManualReprobe = s.TriggerManualReprobe,
                TriggerStopBackfill = s.TriggerStopBackfill,
                EnableInvalidCleanup = s.EnableInvalidCleanup,
                CleanupRemoveSiblingFiles = s.CleanupRemoveSiblingFiles,
                CleanupRemoveFolder = s.CleanupRemoveFolder,
                TriggerManualCleanup = s.TriggerManualCleanup,
                ReadonlyStatusList = new GenericItemList(),
                ConnectivityList = new GenericItemList(),
                OperationStatus = new StatusItem(),
            };
        }

        public override Task<IPluginUIView> RunCommand(string itemId, string commandId, string data)
        {
            if (string.Equals(commandId, "PageSave", StringComparison.Ordinal)
                || string.Equals(commandId, "PageBack", StringComparison.Ordinal))
            {
                return base.RunCommand(itemId, commandId, data);
            }

            ApplyFormData(data);

            if (string.Equals(commandId, "StrmRefreshStatus", StringComparison.Ordinal))
            {
                // 只刷新只读状态区：data 已带上浏览器当前（含未保存）的表单值，
                // 重建状态后用同一视图对象返回，前端 setFormValues 不会覆盖未保存改动。
                BuildStatuses(_saveNotice, _saveNoticeStatus);
                return Task.FromResult<IPluginUIView>(this);
            }

            if (string.Equals(commandId, "OpenInvalidList", StringComparison.Ordinal))
            {
                return Task.FromResult<IPluginUIView>(new StrmProbeInvalidListDialogView(
                    PluginId,
                    this,
                    Options.CleanupRemoveSiblingFiles,
                    Options.CleanupRemoveFolder));
            }

            return Task.FromResult<IPluginUIView>(this);
        }

        public override Task<IPluginUIView> OnSaveCommand(string itemId, string commandId, string data)
        {
            ApplyFormData(data);

            var logger = Plugin.Instance?.Logger;
            var backfill = Options.TriggerManualBackfill;
            var reprobe = Options.TriggerManualReprobe;
            var stop = Options.TriggerStopBackfill;
            var cleanup = Options.TriggerManualCleanup;

            var scheduleInvalid = !IsValidScheduleTime(Options.ScheduleTime);
            if (scheduleInvalid)
            {
                logger?.Warn("[StrmProbe] ScheduleTime 非法值（{0}），已回退 03:30", Options.ScheduleTime ?? string.Empty);
            }

            var clean = new StrmProbeOptions
            {
                EnableStrmProbe = Options.EnableStrmProbe,
                AutoProbeOnItemAdded = Options.AutoProbeOnItemAdded,
                EnableScheduledBackfill = Options.EnableScheduledBackfill,
                ScheduleTime = scheduleInvalid ? "03:30" : Options.ScheduleTime.Trim(),
                ShowAdvancedSettings = Options.ShowAdvancedSettings,
                ProbeConcurrency = Options.ProbeConcurrency,
                FailureCooldownHours = Options.FailureCooldownHours,
                ProbeTimeoutSeconds = Options.ProbeTimeoutSeconds,
                LibraryScopeFilter = Options.LibraryScopeFilter ?? string.Empty,
                ReProbeOnUrlChangeDays = Options.ReProbeOnUrlChangeDays,
                ManualBackfillLimit = Options.ManualBackfillLimit,
                // 一次性触发字段先复位再写回，随后才启动后台任务（重启不重复触发）
                TriggerManualBackfill = false,
                TriggerManualReprobe = false,
                TriggerStopBackfill = false,
                EnableInvalidCleanup = Options.EnableInvalidCleanup,
                CleanupRemoveSiblingFiles = Options.CleanupRemoveSiblingFiles,
                CleanupRemoveFolder = Options.CleanupRemoveFolder,
                TriggerManualCleanup = false,
                ReadonlyStatusList = null,
                ConnectivityList = null,
                OperationStatus = null,
            };

            var container = _store.ReloadOptions();
            container.StrmProbeOptions = clean;
            _store.SetOptions(container);

            // 运行时开关/配置应用（关闭时真停调度/监听/在跑轮）
            Plugin.SetStrmProbeConfig(clean);

            string notice;
            ItemStatus noticeStatus = ItemStatus.Succeeded;
            var both = backfill && reprobe;
            if (both)
            {
                logger?.Error("[StrmProbe] TriggerManualBackfill 与 TriggerManualReprobe 互斥：未启动任何轮次，两个字段已复位");
                notice = Resources.StrmProbe_Notice_ConflictBackfillReprobe;
                noticeStatus = ItemStatus.Warning;
            }
            else
            {
                var parts = new List<string>();
                var anyTrigger = backfill || reprobe || stop || cleanup;
                if (anyTrigger && !clean.EnableStrmProbe)
                {
                    parts.Add(Resources.StrmProbe_Notice_ServiceNotEnabled);
                    noticeStatus = ItemStatus.Warning;
                }
                else if (clean.EnableStrmProbe)
                {
                    if (stop)
                    {
                        Plugin.StrmProbe?.RequestStop();
                        parts.Add(Resources.StrmProbe_Notice_StopRequested);
                    }

                    if (backfill)
                    {
                        Plugin.StrmProbe?.StartManualBackfill(false);
                        parts.Add(Resources.StrmProbe_Notice_BackfillStarted);
                    }

                    if (reprobe)
                    {
                        Plugin.StrmProbe?.StartManualBackfill(true);
                        parts.Add(Resources.StrmProbe_Notice_ReprobeStarted);
                    }

                    if (cleanup && clean.EnableInvalidCleanup)
                    {
                        Plugin.StrmProbe?.StartManualCleanup();
                        parts.Add(Resources.StrmProbe_Notice_CleanupStarted);
                    }
                }

                if (parts.Count == 0)
                {
                    parts.Add(Resources.StrmProbe_Saved);
                    noticeStatus = ItemStatus.None;
                }

                notice = string.Join("；", parts);
            }

            // 页面字段同步为已落盘值（一次性触发已复位）
            Options.TriggerManualBackfill = false;
            Options.TriggerManualReprobe = false;
            Options.TriggerStopBackfill = false;
            Options.TriggerManualCleanup = false;
            Options.ScheduleTime = clean.ScheduleTime;

            _saveNotice = notice;
            _saveNoticeStatus = noticeStatus;
            BuildStatuses(notice, noticeStatus);

            logger?.Info("[StrmProbe] config saved: enabled={0}, autoProbe={1}, scheduled={2}, scheduleTime={3}, concurrency={4}, invalidCleanup={5}, triggers(backfill={6},reprobe={7},stop={8},cleanup={9})",
                clean.EnableStrmProbe, clean.AutoProbeOnItemAdded, clean.EnableScheduledBackfill, clean.ScheduleTime,
                clean.ProbeConcurrency, clean.EnableInvalidCleanup, backfill, reprobe, stop, cleanup);

            return base.OnSaveCommand(itemId, commandId, data);
        }

        private static bool IsValidScheduleTime(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            var s = value.Trim();
            if (s.Length != 5) return false;
            return DateTime.TryParseExact(s, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
        }

        private static List<VirtualFolderInfo> TryGetLibraryFolders()
        {
            try
            {
                var manager = Plugin.Instance?.LibraryManager;
                if (manager == null) return null;
                var folders = manager.GetVirtualFolders();
                if (folders == null) return null;
                return folders
                    .Where(f => f != null && !string.IsNullOrWhiteSpace(f.Name))
                    .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (Exception ex)
            {
                Plugin.Instance?.Logger?.Warn("[StrmProbe] 读取 Emby 媒体库列表失败：{0}",
                    StrmProbeUrl.SanitizeForLog(ex.Message));
                return null;
            }
        }

        /// <summary>毫秒 → 时分秒文本（无前导零；不足 1 分钟只显示秒；0 → 0秒）。</summary>
        internal static string FormatDurationMs(long durationMs)
        {
            var totalSeconds = durationMs < 0 ? 0 : durationMs / 1000;
            var seconds = totalSeconds % 60;
            var totalMinutes = totalSeconds / 60;
            var minutes = totalMinutes % 60;
            var hours = totalMinutes / 60;
            if (hours > 0)
            {
                return hours.ToString(CultureInfo.InvariantCulture) + "时"
                    + minutes.ToString(CultureInfo.InvariantCulture) + "分"
                    + seconds.ToString(CultureInfo.InvariantCulture) + "秒";
            }

            if (totalMinutes > 0)
            {
                return minutes.ToString(CultureInfo.InvariantCulture) + "分"
                    + seconds.ToString(CultureInfo.InvariantCulture) + "秒";
            }

            return seconds.ToString(CultureInfo.InvariantCulture) + "秒";
        }

        private void BuildStatuses(string notice, ItemStatus noticeStatus)
        {
            var service = Plugin.StrmProbe;
            var statusList = new GenericItemList();
            var connectivityList = new GenericItemList();

            var stateEntries = StrmProbeStateStore.GetEntriesSnapshot();
            var confirmedFromState = stateEntries.Count(e => e.ConfirmedInvalid);
            var failedFromState = stateEntries.Count(e => !e.ConfirmedInvalid && e.FailCount > 0);

            var pending = 0;
            var probed = 0;
            if (service != null)
            {
                try
                {
                    var badges = service.GetStatusBadges();
                    pending = badges.Pending;
                    probed = badges.Probed;
                    confirmedFromState = badges.ConfirmedInvalid;
                    failedFromState = badges.Failed;
                }
                catch
                {
                    pending = 0;
                    probed = 0;
                }
            }

            statusList.Add(new GenericListItem
            {
                PrimaryText = string.Format(
                    CultureInfo.CurrentCulture,
                    Resources.StrmProbe_StatusRefreshedAt,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
                Button1 = new ButtonItem(Resources.StrmProbe_StatusRefresh)
                {
                    CommandId = "StrmRefreshStatus",
                },
            });

            statusList.Add(new GenericListItem
            {
                PrimaryText = string.Format(CultureInfo.CurrentCulture, Resources.StrmProbe_StatusPending, service != null ? pending.ToString(CultureInfo.InvariantCulture) : "-"),
            });
            statusList.Add(new GenericListItem
            {
                PrimaryText = string.Format(CultureInfo.CurrentCulture, Resources.StrmProbe_StatusProbed, service != null ? probed.ToString(CultureInfo.InvariantCulture) : "-"),
            });
            statusList.Add(new GenericListItem
            {
                PrimaryText = string.Format(CultureInfo.CurrentCulture, Resources.StrmProbe_StatusInvalid, confirmedFromState),
                Status = confirmedFromState > 0 ? ItemStatus.Warning : ItemStatus.None,
            });
            statusList.Add(new GenericListItem
            {
                PrimaryText = string.Format(CultureInfo.CurrentCulture, Resources.StrmProbe_StatusFailed, failedFromState),
                Status = failedFromState > 0 ? ItemStatus.Warning : ItemStatus.None,
            });

            var lastRound = StrmProbeStateStore.GetLastRound();
            if (lastRound == null)
            {
                statusList.Add(new GenericListItem { PrimaryText = Resources.StrmProbe_StatusNoLastRound });
            }
            else
            {
                var local = lastRound.FinishedUtc == default(DateTime)
                    ? DateTime.MinValue.ToLocalTime()
                    : lastRound.FinishedUtc.ToLocalTime();
                var text = string.Format(
                    CultureInfo.CurrentCulture,
                    Resources.StrmProbe_RoundLine,
                    lastRound.Type + " " + local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    lastRound.Candidates,
                    lastRound.Success,
                    lastRound.Failed,
                    lastRound.Skipped,
                    FormatDurationMs(lastRound.DurationMs));
                if (lastRound.Canceled) text += " " + Resources.StrmProbe_RoundCanceled;
                if (!string.IsNullOrEmpty(lastRound.AbortedReason))
                {
                    text += " (" + LocalizeAbortedReason(lastRound.AbortedReason) + ")";
                }

                statusList.Add(new GenericListItem { PrimaryText = string.Format(CultureInfo.CurrentCulture, Resources.StrmProbe_StatusLastRound, text) });
            }

            StrmRoundRuntime runtime = service != null ? service.GetCurrentRoundRuntime() : new StrmRoundRuntime();
            var currentText = runtime.Running
                ? string.Format(CultureInfo.InvariantCulture, "{0} {1}/{2}", runtime.Type, runtime.Done, runtime.Total)
                : Resources.StrmProbe_StatusIdle;
            statusList.Add(new GenericListItem
            {
                PrimaryText = string.Format(CultureInfo.CurrentCulture, Resources.StrmProbe_StatusCurrentRound, currentText),
                Status = runtime.Running ? ItemStatus.Warning : ItemStatus.None,
            });

            AppendPendingReplayStatus(statusList, service);

            var options = Options;
            var next = service != null ? service.GetNextScheduledLocal() : null;
            if (options.EnableStrmProbe && options.EnableScheduledBackfill && next.HasValue)
            {
                statusList.Add(new GenericListItem
                {
                    PrimaryText = string.Format(
                        CultureInfo.CurrentCulture,
                        Resources.StrmProbe_StatusNextRound,
                        next.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)),
                });
            }
            else
            {
                statusList.Add(new GenericListItem { PrimaryText = Resources.StrmProbe_StatusNoNextRound });
            }

            statusList.Add(new GenericListItem
            {
                PrimaryText = string.Format(CultureInfo.CurrentCulture, Resources.StrmProbe_StatusConfirmedInvalid, confirmedFromState),
                Status = confirmedFromState > 0 ? ItemStatus.Warning : ItemStatus.None,
                Button1 = new ButtonItem(Resources.StrmProbe_StatusOpenInvalidList)
                {
                    CommandId = "OpenInvalidList",
                },
            });

            var lastCleanup = StrmProbeStateStore.GetLastCleanup();
            if (lastCleanup == null)
            {
                statusList.Add(new GenericListItem { PrimaryText = Resources.StrmProbe_StatusNoCleanup });
            }
            else
            {
                var cleanupText = string.Format(
                    CultureInfo.CurrentCulture,
                    Resources.StrmProbe_CleanupLine,
                    lastCleanup.TimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    lastCleanup.Deleted,
                    lastCleanup.Skipped,
                    lastCleanup.FolderRemoved);
                statusList.Add(new GenericListItem
                {
                    PrimaryText = string.Format(CultureInfo.CurrentCulture, Resources.StrmProbe_StatusLastCleanup, cleanupText),
                });
            }

            statusList.Add(new GenericListItem { PrimaryText = BuildLogLevelStatusText() });

            var connectivity = StrmProbeStateStore.GetConnectivitySnapshot();
            if (connectivity.Count == 0)
            {
                connectivityList.Add(new GenericListItem { PrimaryText = Resources.StrmProbe_ConnectivityNone });
            }
            else
            {
                foreach (var rec in connectivity)
                {
                    string stateText;
                    ItemStatus st;
                    if (rec.State == StrmConnectivityStates.Ok)
                    {
                        stateText = string.Format(CultureInfo.CurrentCulture, Resources.StrmProbe_ConnectivityOk, rec.LatencyMs);
                        st = ItemStatus.Succeeded;
                    }
                    else if (rec.State == StrmConnectivityStates.CertError)
                    {
                        stateText = string.Format(CultureInfo.CurrentCulture, Resources.StrmProbe_ConnectivityCert, rec.LatencyMs);
                        st = ItemStatus.Warning;
                    }
                    else
                    {
                        stateText = Resources.StrmProbe_ConnectivityDown;
                        st = ItemStatus.Failed;
                    }

                    connectivityList.Add(new GenericListItem
                    {
                        PrimaryText = string.Format(
                            CultureInfo.CurrentCulture,
                            Resources.StrmProbe_ConnectivityRow,
                            rec.Display,
                            rec.StrmCount,
                            stateText),
                        Status = st,
                    });
                }
            }

            StatusItem op;
            if (!string.IsNullOrEmpty(notice))
            {
                op = new StatusItem(Resources.StrmProbe_StatusTitle, notice, noticeStatus);
            }
            else if (!Options.EnableStrmProbe)
            {
                op = new StatusItem(Resources.StrmProbe_StatusTitle, Resources.StrmProbe_OverviewDisabled, ItemStatus.None);
            }
            else
            {
                op = new StatusItem(Resources.StrmProbe_StatusTitle, string.Empty, ItemStatus.None);
            }

            Options.ReadonlyStatusList = statusList;
            Options.ConnectivityList = connectivityList;
            Options.OperationStatus = op;
        }

        /// <summary>Emby 调试日志开关读取失败已 Warn 的进程级标记，避免 5 秒轮询刷日志。</summary>
        private static int _debugLoggingReadWarned;

        /// <summary>
        /// 状态区「日志级别」行：每次重建状态时实时读取 Emby 的 EnableDebugLevelLogging 开关。
        /// 读取失败或依赖未注入按「已关闭」语义回退，不抛异常。
        /// </summary>
        private static string BuildLogLevelStatusText()
        {
            return TryReadEmbyDebugLoggingEnabled()
                ? Resources.StrmProbe_StatusLogSummaryDebugOn
                : Resources.StrmProbe_StatusLogSummaryDebugOff;
        }

        private static bool TryReadEmbyDebugLoggingEnabled()
        {
            try
            {
                var configurationManager = Plugin.Instance?.ConfigurationManager;
                if (configurationManager == null)
                {
                    WarnDebugLoggingReadFailedOnce("ConfigurationManager 不可用");
                    return false;
                }

                var configuration = configurationManager.Configuration;
                if (configuration == null)
                {
                    WarnDebugLoggingReadFailedOnce("ServerConfiguration 不可用");
                    return false;
                }

                return configuration.EnableDebugLevelLogging;
            }
            catch (Exception ex)
            {
                WarnDebugLoggingReadFailedOnce(StrmProbeUrl.SanitizeForLog(ex.Message));
                return false;
            }
        }

        /// <summary>同一进程内读取失败只 Warn 首次；无 logger 时不消耗标记。</summary>
        private static void WarnDebugLoggingReadFailedOnce(string reason)
        {
            var logger = Plugin.Instance?.Logger;
            if (logger == null) return;
            if (Interlocked.Exchange(ref _debugLoggingReadWarned, 1) != 0) return;
            logger.Warn("[StrmProbe] 读取 Emby 调试日志开关失败，日志级别行按已关闭显示：{0}", reason);
        }

        /// <summary>定时轮撞库扫描被跳过后的待补跑状态行：仅未过期待补跑时显示。</summary>
        private void AppendPendingReplayStatus(GenericItemList statusList, StrmProbeService service)
        {
            var pending = service != null
                ? service.GetPendingReplay()
                : StrmProbeStateStore.GetPendingScheduledReplay();
            if (pending == null) return;

            var now = DateTime.UtcNow;
            if (pending.DeadlineUtc <= now) return;

            var waitedMinutes = (int)Math.Max(0, (now - pending.TriggerUtc).TotalMinutes);
            var deadlineLocal = TimeZoneInfo.ConvertTimeFromUtc(pending.DeadlineUtc, TimeZoneInfo.Local)
                .ToString("HH:mm", CultureInfo.InvariantCulture);
            statusList.Add(new GenericListItem
            {
                PrimaryText = string.Format(
                    CultureInfo.CurrentCulture,
                    Resources.StrmProbe_StatusPendingReplay,
                    waitedMinutes,
                    deadlineLocal),
                Status = ItemStatus.Warning,
            });
        }

        /// <summary>abortedReason 中文短语：已知值映射文案，未知值回落原样。</summary>
        private static string LocalizeAbortedReason(string reason)
        {
            if (string.Equals(reason, "LibraryScanRunning", StringComparison.Ordinal))
            {
                return Resources.StrmProbe_AbortReason_LibraryScanRunning;
            }

            if (string.Equals(reason, "NoReachableOrigin", StringComparison.Ordinal))
            {
                return Resources.StrmProbe_AbortReason_NoReachableOrigin;
            }

            return reason;
        }

        private void ApplyFormData(string data)
        {
            if (string.IsNullOrWhiteSpace(data)) return;

            try
            {
                using (var document = JsonDocument.Parse(data))
                {
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) return;

                    Options.EnableStrmProbe = FormDataReader.ReadBool(root, nameof(Options.EnableStrmProbe), Options.EnableStrmProbe);
                    Options.AutoProbeOnItemAdded = FormDataReader.ReadBool(root, nameof(Options.AutoProbeOnItemAdded), Options.AutoProbeOnItemAdded);
                    Options.EnableScheduledBackfill = FormDataReader.ReadBool(root, nameof(Options.EnableScheduledBackfill), Options.EnableScheduledBackfill);
                    Options.ScheduleTime = FormDataReader.ReadString(root, nameof(Options.ScheduleTime), Options.ScheduleTime);
                    Options.ShowAdvancedSettings = FormDataReader.ReadBool(root, nameof(Options.ShowAdvancedSettings), Options.ShowAdvancedSettings);
                    Options.ProbeConcurrency = ReadInt(root, nameof(Options.ProbeConcurrency), Options.ProbeConcurrency);
                    Options.FailureCooldownHours = ReadInt(root, nameof(Options.FailureCooldownHours), Options.FailureCooldownHours);
                    Options.ProbeTimeoutSeconds = ReadInt(root, nameof(Options.ProbeTimeoutSeconds), Options.ProbeTimeoutSeconds);
                    Options.LibraryScopeFilter = FormDataReader.ReadString(root, nameof(Options.LibraryScopeFilter), Options.LibraryScopeFilter);
                    Options.ReProbeOnUrlChangeDays = ReadInt(root, nameof(Options.ReProbeOnUrlChangeDays), Options.ReProbeOnUrlChangeDays);
                    Options.ManualBackfillLimit = ReadInt(root, nameof(Options.ManualBackfillLimit), Options.ManualBackfillLimit);
                    Options.TriggerManualBackfill = FormDataReader.ReadBool(root, nameof(Options.TriggerManualBackfill), Options.TriggerManualBackfill);
                    Options.TriggerManualReprobe = FormDataReader.ReadBool(root, nameof(Options.TriggerManualReprobe), Options.TriggerManualReprobe);
                    Options.TriggerStopBackfill = FormDataReader.ReadBool(root, nameof(Options.TriggerStopBackfill), Options.TriggerStopBackfill);
                    Options.EnableInvalidCleanup = FormDataReader.ReadBool(root, nameof(Options.EnableInvalidCleanup), Options.EnableInvalidCleanup);
                    Options.CleanupRemoveSiblingFiles = FormDataReader.ReadBool(root, nameof(Options.CleanupRemoveSiblingFiles), Options.CleanupRemoveSiblingFiles);
                    Options.CleanupRemoveFolder = FormDataReader.ReadBool(root, nameof(Options.CleanupRemoveFolder), Options.CleanupRemoveFolder);
                    Options.TriggerManualCleanup = FormDataReader.ReadBool(root, nameof(Options.TriggerManualCleanup), Options.TriggerManualCleanup);
                }
            }
            catch (JsonException)
            {
                // 提交内容不是 JSON：保持当前选项，不阻断命令。
            }
        }

        private static int ReadInt(JsonElement root, string name, int fallback)
        {
            if (!root.TryGetProperty(name, out var value)) return fallback;
            if (value.ValueKind == JsonValueKind.Number)
            {
                if (value.TryGetInt32(out var n)) return n;
                return fallback;
            }

            if (value.ValueKind == JsonValueKind.String)
            {
                if (int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return n;
            }

            return fallback;
        }
    }
}
