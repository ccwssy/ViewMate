using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Tasks;
using SQLitePCL.pretty;
using ViewMate.Common;
using ViewMate.Options;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ViewMate.StrmProbe
{
    internal sealed class StrmAtomicItem
    {
        internal BaseItem Item { get; set; }
        internal string Path { get; set; }
        internal bool ForceReprobe { get; set; }
    }

    internal sealed class ProbeOutcome
    {
        internal bool Success { get; set; }
        internal string FailKind { get; set; } = string.Empty;
        internal bool Skipped { get; set; }
        internal string Reason { get; set; } = string.Empty;
        internal int StreamCount { get; set; }
    }

    internal sealed class StrmRoundRuntime
    {
        internal bool Running { get; set; }
        internal string Type { get; set; } = string.Empty;
        internal int Done { get; set; }
        internal int Total { get; set; }
        internal DateTime StartedUtc { get; set; }
    }

    internal sealed class StrmStatusBadges
    {
        internal int Pending { get; set; }
        internal int Probed { get; set; }
        internal int Failed { get; set; }
        internal int ConfirmedInvalid { get; set; }

        internal StrmStatusBadges Clone()
        {
            return new StrmStatusBadges
            {
                Pending = Pending,
                Probed = Probed,
                Failed = Failed,
                ConfirmedInvalid = ConfirmedInvalid,
            };
        }
    }

    internal enum StrmRoundRunResult
    {
        Completed,
        SkippedBusy,
        AbortedLibraryScan,
        AbortedNoReachableOrigin,
        Canceled,
        Failed,
    }

    internal sealed class StrmDialogRow
    {
        internal string Path { get; set; } = string.Empty;
        internal string FailKind { get; set; } = string.Empty;
        internal DateTime? ConfirmedAtUtc { get; set; }
        internal bool HasOtherVersionSibling { get; set; }
    }

    internal sealed class StrmCleanupOneResult
    {
        internal bool Deleted { get; set; }
        internal bool FolderRemoved { get; set; }
        internal string Reason { get; set; } = string.Empty;
    }

    /// <summary>
    /// STRM 媒体信息探测与失效清理核心服务。
    /// - 候选：Movie/Episode 且 Path 以 .strm 结尾、非 Extra、在常规媒体库内
    /// - 探测：读 .strm 首行 URL 原样交给 Emby IMediaProbeManager.GetMediaInfo
    /// - 写回：MediaStreams（并入保留外挂流并重排 Index）+ 条目字段 + UpdateItems
    /// - 状态：JSON 跨重启持久化（viewmate-strm-probe-state.json）
    /// - 清理：仅手动、默认关；删除前二次校验内容哈希、重探、库路径深度与同目录条件
    /// 不写死任何主机/端口/服务名；所有 origin 从 .strm 内容运行期提取。
    /// </summary>
    public sealed class StrmProbeService : IDisposable
    {
        private const int MaxWarnPerKindPerRound = 20;

        // 清理结果 Reason 字面量：既有字面量保持不变，新增仅限无库条目删盘 / 文件缺失补删库 / 删库失败保留重试。
        private const string CleanupReasonEmbyItemMissing = "emby item missing";
        private const string CleanupReasonItemPathMismatch = "item path mismatch";
        private const string CleanupReasonItemPathInvalid = "item path invalid";
        private const string CleanupReasonLibraryItemRemoved = "strm file missing, library item removed";
        private const string CleanupReasonLibraryDeleteFailed = "library item delete failed, keep state for retry";

        private const string RoundTypeScheduled = "Scheduled";
        private const string RoundTypeScheduledTask = "ScheduledTask";
        private const string RoundTypeScheduledReplay = "ScheduledReplay";
        private const string RoundTypeManualBackfill = "ManualBackfill";
        private const string RoundTypeManualReprobe = "ManualReprobe";

        /// <summary>待补跑检查间隔：abort 后第一次及此后每 5 分钟一次（只读内存态扫描检测）。</summary>
        private static readonly TimeSpan ReplayCheckInterval = TimeSpan.FromMinutes(5);
        /// <summary>待补跑最长等待：90 分钟。</summary>
        private static readonly TimeSpan ReplayMaxWait = TimeSpan.FromMinutes(90);
        /// <summary>待补跑最晚截止：当日 06:00（已过 06:00 则取次日 06:00），与 90 分钟取较早者。</summary>
        private const int ReplayDailyCutoffHour = 6;
        /// <summary>入库事件延后待补跑检查间隔：首次及此后每 1 分钟一次。</summary>
        private static readonly TimeSpan PendingEventReplayCheckInterval = TimeSpan.FromMinutes(1);

        /// <summary>状态计数/徽标缓存 TTL（页面 5 秒轮询，命中不做库枚举/流查询/File.Exists）。</summary>
        private static readonly TimeSpan StatusBadgesCacheTtl = TimeSpan.FromSeconds(8);

        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IItemRepository _itemRepository;
        private readonly IMediaProbeManager _probeManager;
        private readonly ITaskManager _taskManager;
        private readonly ConnectionManagerCache _connectionCache;

        private readonly object _configLock = new object();
        private StrmProbeOptions _options;

        private readonly object _replayLock = new object();
        private Timer _replayTimer;
        private StrmPendingScheduledReplay _pendingReplay;

        private readonly object _statusCacheLock = new object();
        private StrmStatusBadges _statusCacheBadges;
        private DateTime _statusCacheBuiltUtc = DateTime.MinValue;
        private long _statusCacheMutationVersion = -1;
        private long _statusCacheHits;
        private long _statusCacheRecomputes;

        private readonly SemaphoreSlim _runLock = new SemaphoreSlim(1, 1);
        private SemaphoreSlim _probeSemaphore;
        private readonly ConcurrentDictionary<string, byte> _inflightPaths =
            new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        private readonly CancellationTokenSource _disposeCts = new CancellationTokenSource();
        private int _disposed;

        private readonly object _roundLock = new object();
        private CancellationTokenSource _currentRoundCts;
        private Task _currentRoundTask;
        private StrmRoundRuntime _roundRuntime = new StrmRoundRuntime();

        private Timer _scheduleTimer;
        private DateTime? _nextScheduledLocal;
        private DateTime? _lastInvalidScheduleWarnAt;

        private readonly object _eventQueueLock = new object();
        private readonly ConcurrentQueue<EventProbeRequest> _eventQueue = new ConcurrentQueue<EventProbeRequest>();
        private Timer _eventTimer;
        private bool _eventTimerPending;
        private int _eventFiring;

        private readonly object _pendingEventLock = new object();
        private Timer _pendingEventTimer;

        private sealed class EventProbeRequest
        {
            internal string Path { get; set; }
            internal long InternalId { get; set; }
            internal bool ForceReprobe { get; set; }
            internal string Source { get; set; }
        }

        private sealed class ConnectivityCheckResult
        {
            internal List<OriginConnectivityRecord> Records { get; set; } = new List<OriginConnectivityRecord>();
            internal bool HasOrigins { get; set; }
            internal bool AnyReachable { get; set; }
        }

        private sealed class CleanupAuditCollector
        {
            internal List<string> RemovedFiles { get; set; } = new List<string>();
            internal bool FolderRemoved { get; set; }
        }

        private static readonly HashSet<string> AttachmentExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".nfo", ".jpg", ".jpeg", ".png", ".webp", ".tbn", ".srt", ".ass", ".ssa", ".sub", ".idx", ".sup", ".vtt", ".xml", ".json",
        };

        private static readonly HashSet<string> FolderLevelImageStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "poster", "fanart", "backdrop", "landscape", "clearlogo",
        };

        private static readonly HashSet<string> VideoAudioExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mkv", ".mp4", ".m4v", ".ts", ".m2ts", ".avi", ".mov", ".wmv", ".flv", ".rmvb", ".rm", ".webm",
            ".mpg", ".mpeg", ".m2v", ".vob", ".iso", ".3gp", ".f4v", ".asf", ".mts", ".strm",
            ".mp3", ".flac", ".aac", ".m4a", ".ogg", ".wav", ".wma", ".opus", ".ape", ".alac", ".dts", ".ac3",
        };

        public StrmProbeService(
            ILibraryManager libraryManager,
            IItemRepository itemRepository,
            IMediaProbeManager probeManager,
            ITaskManager taskManager,
            ILogger logger,
            StrmProbeOptions options)
        {
            _libraryManager = libraryManager;
            _itemRepository = itemRepository;
            _probeManager = probeManager;
            _taskManager = taskManager;
            _logger = logger;
            _options = CloneOptions(options ?? new StrmProbeOptions());
            _connectionCache = new ConnectionManagerCache(logger, "StrmProbe");

            _probeSemaphore = new SemaphoreSlim(GetProbeConcurrency(), GetProbeConcurrency());

            _libraryManager.ItemAdded += OnItemAdded;
            _libraryManager.ItemUpdated += OnItemUpdated;

            _eventTimer = new Timer(OnEventTimerFired, null, Timeout.Infinite, Timeout.Infinite);
        }

        private bool IsDisposed => Volatile.Read(ref _disposed) == 1;

        private StrmProbeOptions CurrentOptions
        {
            get
            {
                lock (_configLock)
                {
                    return _options ?? new StrmProbeOptions();
                }
            }
        }

        private int GetProbeConcurrency()
        {
            var n = CurrentOptions.ProbeConcurrency;
            if (n < 1) n = 1;
            if (n > 4) n = 4;
            return n;
        }

        internal static StrmProbeOptions CloneOptions(StrmProbeOptions source)
        {
            if (source == null) return new StrmProbeOptions();
            return new StrmProbeOptions
            {
                EnableStrmProbe = source.EnableStrmProbe,
                AutoProbeOnItemAdded = source.AutoProbeOnItemAdded,
                EnableScheduledBackfill = source.EnableScheduledBackfill,
                ScheduleTime = source.ScheduleTime ?? string.Empty,
                ShowAdvancedSettings = source.ShowAdvancedSettings,
                ProbeConcurrency = source.ProbeConcurrency,
                FailureCooldownHours = source.FailureCooldownHours,
                ProbeTimeoutSeconds = source.ProbeTimeoutSeconds,
                LibraryScopeFilter = source.LibraryScopeFilter ?? string.Empty,
                ReProbeOnUrlChangeDays = source.ReProbeOnUrlChangeDays,
                ManualBackfillLimit = source.ManualBackfillLimit,
                TriggerManualBackfill = false,
                TriggerManualReprobe = false,
                TriggerStopBackfill = false,
                EnableInvalidCleanup = source.EnableInvalidCleanup,
                CleanupRemoveSiblingFiles = source.CleanupRemoveSiblingFiles,
                CleanupRemoveFolder = source.CleanupRemoveFolder,
                TriggerManualCleanup = false,
            };
        }

        internal StrmProbeOptions GetOptionsSnapshot()
        {
            var o = CurrentOptions;
            return CloneOptions(o);
        }

        internal void Start()
        {
            StrmProbeStateStore.SetLogger(_logger);
            var o = CurrentOptions;
            ValidateScheduleTime(o.ScheduleTime, out var normalized);
            _logger?.Info("[StrmProbe] service started: enabled={0}, autoProbe={1}, scheduled={2}, scheduleTime={3}",
                o.EnableStrmProbe, o.AutoProbeOnItemAdded, o.EnableScheduledBackfill, normalized);
            RestorePendingScheduledReplay();
            RestorePendingEventProbes();
            ReArmScheduleTimer();
        }

        internal void UpdateConfig(StrmProbeOptions options)
        {
            if (options == null) return;

            lock (_configLock)
            {
                _options = CloneOptions(options);
            }

            if (!CurrentOptions.EnableStrmProbe)
            {
                // 运行时总开关关闭：停调度、取消当前轮次；数据与状态不回落（不还原 DB）
                _logger?.Info("[StrmProbe] runtime switch disabled: stopping schedule and current round");
                try
                {
                    lock (_roundLock)
                    {
                        _currentRoundCts?.Cancel();
                    }
                }
                catch (Exception ex)
                {
                    _logger?.Warn("[StrmProbe] cancel current round failed: {0}", ex.Message);
                }

                DisposeScheduleTimer();
                DisposeReplayTimer();
            }
            else
            {
                var o = CurrentOptions;
                ValidateScheduleTime(o.ScheduleTime, out var normalized);
                _logger?.Info("[StrmProbe] config updated: autoProbe={0}, scheduled={1}, scheduleTime={2}, concurrency={3}, invalidCleanup={4}",
                    o.AutoProbeOnItemAdded, o.EnableScheduledBackfill, normalized, GetProbeConcurrency(), o.EnableInvalidCleanup);
                ReArmScheduleTimer();
                ArmPendingReplayIfAny();
                ArmPendingEventProbesIfAny();
            }
        }

        internal void RequestStop()
        {
            bool hadRound;
            lock (_roundLock)
            {
                hadRound = _currentRoundCts != null;
                try
                {
                    _currentRoundCts?.Cancel();
                }
                catch (Exception ex)
                {
                    _logger?.Warn("[StrmProbe] stop request cancel failed: {0}", ex.Message);
                }
            }

            _logger?.Info("[StrmProbe] stop requested (running={0})", hadRound);
        }

        // ── 定时调度（内部定时器计算下一次 ScheduleTime；IScheduledTask 供手动与可见性） ──

        private static bool ValidateScheduleTime(string value, out string normalized)
        {
            normalized = "03:30";
            if (string.IsNullOrWhiteSpace(value)) return false;
            var s = value.Trim();
            if (s.Length != 5) return false;
            if (!DateTime.TryParseExact(s, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return false;
            normalized = s;
            return true;
        }

        private TimeSpan GetScheduleTimeSpan()
        {
            var raw = CurrentOptions.ScheduleTime;
            if (!ValidateScheduleTime(raw, out var normalized))
            {
                var now = DateTime.UtcNow;
                if (!_lastInvalidScheduleWarnAt.HasValue || now - _lastInvalidScheduleWarnAt.Value > TimeSpan.FromMinutes(5))
                {
                    _lastInvalidScheduleWarnAt = now;
                    _logger?.Warn("[StrmProbe] ScheduleTime 非法值（{0}），回退 03:30", raw ?? string.Empty);
                }

                normalized = "03:30";
            }

            var parts = normalized.Split(':');
            return new TimeSpan(int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture), 0);
        }

        private void ReArmScheduleTimer()
        {
            DisposeScheduleTimer();
            if (IsDisposed) return;

            var o = CurrentOptions;
            if (!o.EnableStrmProbe || !o.EnableScheduledBackfill)
            {
                _nextScheduledLocal = null;
                return;
            }

            var st = GetScheduleTimeSpan();
            var nowLocal = DateTime.Now;
            var next = nowLocal.Date + st;
            if (next <= nowLocal)
            {
                next = next.AddDays(1);
            }

            _nextScheduledLocal = next;
            var due = next - nowLocal;
            if (due < TimeSpan.FromMilliseconds(100)) due = TimeSpan.FromMilliseconds(100);

            _logger?.Info("[StrmProbe] next scheduled backfill at {0:yyyy-MM-dd HH:mm} (local)", next);
            _scheduleTimer = new Timer(OnScheduleTimerFired, null, due, Timeout.InfiniteTimeSpan);
        }

        private void DisposeScheduleTimer()
        {
            var t = Interlocked.Exchange(ref _scheduleTimer, null);
            if (t != null)
            {
                try { t.Dispose(); } catch { }
            }
        }

        private void OnScheduleTimerFired(object state)
        {
            if (IsDisposed) return;
            var o = CurrentOptions;
            if (!o.EnableStrmProbe || !o.EnableScheduledBackfill) return;

            Task.Run(async () =>
            {
                try
                {
                    await RunRoundAsync(RoundTypeScheduled, false, null, CancellationToken.None).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 本轮被取消：保留已完成结果
                }
                catch (Exception ex)
                {
                    _logger?.Warn("[StrmProbe] scheduled round error: {0}", StrmProbeUrl.SanitizeForLog(ex.Message));
                }
                finally
                {
                    ReArmScheduleTimer();
                }
            });
        }

        internal DateTime? GetNextScheduledLocal()
        {
            return _nextScheduledLocal;
        }

        internal StrmRoundRuntime GetCurrentRoundRuntime()
        {
            lock (_roundLock)
            {
                return new StrmRoundRuntime
                {
                    Running = _roundRuntime != null && _roundRuntime.Running,
                    Type = _roundRuntime?.Type ?? string.Empty,
                    Done = _roundRuntime?.Done ?? 0,
                    Total = _roundRuntime?.Total ?? 0,
                    StartedUtc = _roundRuntime?.StartedUtc ?? default(DateTime),
                };
            }
        }

        // ── 手动触发入口（由配置保存路径调用；不阻塞保存） ──

        internal void StartManualBackfill(bool forceReprobe)
        {
            if (IsDisposed) return;
            if (!CurrentOptions.EnableStrmProbe)
            {
                _logger?.Info("[StrmProbe] manual {0} ignored: service disabled", forceReprobe ? "reprobe" : "backfill");
                return;
            }

            var type = forceReprobe ? RoundTypeManualReprobe : RoundTypeManualBackfill;
            _logger?.Info("[StrmProbe] manual {0} requested", type);
            _currentRoundTask = Task.Run(async () =>
            {
                try
                {
                    await RunRoundAsync(type, forceReprobe, null, CancellationToken.None).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 被停止：已完成结果保留
                }
                catch (Exception ex)
                {
                    _logger?.Error("[StrmProbe] manual round failed", ex);
                }
            });
        }

        internal void StartManualCleanup()
        {
            if (IsDisposed) return;
            var o = CurrentOptions;
            if (!o.EnableStrmProbe || !o.EnableInvalidCleanup)
            {
                _logger?.Info("[StrmProbe] manual cleanup ignored: disabled");
                return;
            }

            _logger?.Info("[StrmProbe] manual cleanup requested");
            _currentRoundTask = Task.Run(async () =>
            {
                try
                {
                    await RunCleanupAsync(null, o.CleanupRemoveSiblingFiles, o.CleanupRemoveFolder, "ManualCleanup", null, CancellationToken.None).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 被停止：已完成结果保留
                }
                catch (Exception ex)
                {
                    _logger?.Error("[StrmProbe] manual cleanup failed", ex);
                }
            });
        }

        internal async Task RunScheduledTaskAsync(CancellationToken cancellationToken, IProgress<double> progress)
        {
            if (IsDisposed) return;
            if (!CurrentOptions.EnableStrmProbe)
            {
                _logger?.Info("[StrmProbe] scheduled task manual run skipped: disabled");
                return;
            }

            await RunRoundAsync(RoundTypeScheduledTask, false, progress, cancellationToken).ConfigureAwait(false);
        }

        // ── 定时轮撞库扫描待补跑（abort 后每 5 分钟检查、库空闲即补跑、最晚 90 分钟/当日 06:00） ──

        private static bool IsScheduledChainRound(string roundType)
        {
            return string.Equals(roundType, RoundTypeScheduled, StringComparison.Ordinal)
                || string.Equals(roundType, RoundTypeScheduledTask, StringComparison.Ordinal)
                || string.Equals(roundType, RoundTypeScheduledReplay, StringComparison.Ordinal);
        }

        private static bool IsManualLimitedRound(string roundType)
        {
            return string.Equals(roundType, RoundTypeManualBackfill, StringComparison.Ordinal)
                || string.Equals(roundType, RoundTypeManualReprobe, StringComparison.Ordinal);
        }

        internal StrmPendingScheduledReplay GetPendingReplay()
        {
            lock (_replayLock)
            {
                var p = _pendingReplay;
                if (p == null) return null;
                return new StrmPendingScheduledReplay
                {
                    TriggerUtc = p.TriggerUtc,
                    DeadlineUtc = p.DeadlineUtc,
                    SourceRoundType = p.SourceRoundType ?? string.Empty,
                };
            }
        }

        private static DateTime ComputeReplayDeadlineUtc(DateTime nowUtc)
        {
            var maxWaitUtc = nowUtc + ReplayMaxWait;

            var local = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, TimeZoneInfo.Local);
            var cutoffLocal = local.Date + TimeSpan.FromHours(ReplayDailyCutoffHour);
            if (cutoffLocal <= local)
            {
                cutoffLocal = cutoffLocal.AddDays(1);
            }

            var cutoffUtc = TimeZoneInfo.ConvertTimeToUtc(cutoffLocal, TimeZoneInfo.Local);
            return cutoffUtc < maxWaitUtc ? cutoffUtc : maxWaitUtc;
        }

        private static TimeSpan ComputeFirstReplayDelay(StrmPendingScheduledReplay pending, DateTime nowUtc)
        {
            var dueUtc = pending.TriggerUtc + ReplayCheckInterval;
            if (dueUtc < pending.DeadlineUtc)
            {
                var delay = dueUtc - nowUtc;
                return delay > TimeSpan.FromSeconds(1) ? delay : TimeSpan.FromSeconds(1);
            }

            var untilDeadline = pending.DeadlineUtc - nowUtc;
            return untilDeadline > TimeSpan.FromSeconds(1) ? untilDeadline : TimeSpan.FromSeconds(1);
        }

        private static TimeSpan ComputeNextReplayDelay(StrmPendingScheduledReplay pending, DateTime nowUtc)
        {
            var delay = ReplayCheckInterval;
            var untilDeadline = pending.DeadlineUtc - nowUtc;
            if (untilDeadline < delay)
            {
                delay = untilDeadline;
            }

            return delay > TimeSpan.FromSeconds(1) ? delay : TimeSpan.FromSeconds(1);
        }

        private void RestorePendingScheduledReplay()
        {
            var pending = StrmProbeStateStore.GetPendingScheduledReplay();
            if (pending == null) return;

            var now = DateTime.UtcNow;
            if (pending.DeadlineUtc <= now)
            {
                StrmProbeStateStore.SetPendingScheduledReplay(null);
                _logger?.Info("[StrmProbe] pending scheduled replay expired on startup; cleared (source={0} triggerUtc={1:o} deadlineUtc={2:o})",
                    pending.SourceRoundType, pending.TriggerUtc, pending.DeadlineUtc);
                return;
            }

            lock (_replayLock)
            {
                _pendingReplay = pending;
            }

            _logger?.Info("[StrmProbe] pending scheduled replay restored: source={0} triggerUtc={1:o} deadlineUtc={2:o}",
                pending.SourceRoundType, pending.TriggerUtc, pending.DeadlineUtc);
            if (CurrentOptions.EnableStrmProbe)
            {
                ArmReplayTimer(ComputeFirstReplayDelay(pending, now));
            }
        }

        private void ArmPendingReplayIfAny()
        {
            StrmPendingScheduledReplay pending;
            lock (_replayLock)
            {
                pending = _pendingReplay;
            }

            if (pending == null) return;

            var now = DateTime.UtcNow;
            if (pending.DeadlineUtc <= now)
            {
                ClearPendingReplay("deadline");
                return;
            }

            ArmReplayTimer(ComputeFirstReplayDelay(pending, now));
        }

        private void RegisterPendingReplay(string sourceRoundType)
        {
            var now = DateTime.UtcNow;
            StrmPendingScheduledReplay pending;
            var created = false;
            lock (_replayLock)
            {
                if (_pendingReplay != null && _pendingReplay.DeadlineUtc > now)
                {
                    pending = _pendingReplay;
                }
                else
                {
                    pending = new StrmPendingScheduledReplay
                    {
                        TriggerUtc = now,
                        DeadlineUtc = ComputeReplayDeadlineUtc(now),
                        SourceRoundType = sourceRoundType ?? string.Empty,
                    };
                    _pendingReplay = pending;
                    created = true;
                }
            }

            if (created)
            {
                StrmProbeStateStore.SetPendingScheduledReplay(pending);
                _logger?.Info("[StrmProbe] scheduled replay pending created: source={0} triggerUtc={1:o} deadlineUtc={2:o} checkIntervalMinutes={3}",
                    pending.SourceRoundType, pending.TriggerUtc, pending.DeadlineUtc, (int)ReplayCheckInterval.TotalMinutes);
            }
            else
            {
                _logger?.Info("[StrmProbe] scheduled replay pending kept: source={0} triggerUtc={1:o} deadlineUtc={2:o}",
                    pending.SourceRoundType, pending.TriggerUtc, pending.DeadlineUtc);
            }

            ArmReplayTimer(created
                ? ComputeFirstReplayDelay(pending, now)
                : ComputeNextReplayDelay(pending, now));
        }

        private void ClearPendingReplay(string reason)
        {
            StrmPendingScheduledReplay pending;
            lock (_replayLock)
            {
                pending = _pendingReplay;
                _pendingReplay = null;
                DisposeReplayTimerLocked();
            }

            if (pending == null) return;

            StrmProbeStateStore.SetPendingScheduledReplay(null);
            _logger?.Info("[StrmProbe] scheduled replay pending cleared: reason={0} source={1} triggerUtc={2:o}",
                reason, pending.SourceRoundType, pending.TriggerUtc);
        }

        private void ArmReplayTimer(TimeSpan delay)
        {
            lock (_replayLock)
            {
                if (IsDisposed) return;
                DisposeReplayTimerLocked();
                if (delay < TimeSpan.FromSeconds(1)) delay = TimeSpan.FromSeconds(1);
                _replayTimer = new Timer(OnReplayTimerFired, null, delay, Timeout.InfiniteTimeSpan);
            }

            _logger?.Info("[StrmProbe] scheduled replay check armed in {0}s", (int)delay.TotalSeconds);
        }

        private void DisposeReplayTimer()
        {
            lock (_replayLock)
            {
                DisposeReplayTimerLocked();
            }
        }

        private void DisposeReplayTimerLocked()
        {
            var t = _replayTimer;
            _replayTimer = null;
            if (t != null)
            {
                try { t.Dispose(); } catch { }
            }
        }

        private void OnReplayTimerFired(object state)
        {
            if (IsDisposed) return;
            Task.Run(async () =>
            {
                try
                {
                    await CheckPendingReplayAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 取消：pending 保留，下次启动/周期继续
                }
                catch (Exception ex)
                {
                    _logger?.Warn("[StrmProbe] scheduled replay check error: {0}", StrmProbeUrl.SanitizeForLog(ex.Message));
                }
            });
        }

        private async Task CheckPendingReplayAsync()
        {
            StrmPendingScheduledReplay pending;
            lock (_replayLock)
            {
                pending = _pendingReplay;
            }

            if (pending == null || IsDisposed) return;

            var now = DateTime.UtcNow;
            if (pending.DeadlineUtc <= now)
            {
                ClearPendingReplay("deadline");
                return;
            }

            if (!CurrentOptions.EnableStrmProbe)
            {
                _logger?.Info("[StrmProbe] scheduled replay waiting: service disabled (deadlineUtc={0:o})", pending.DeadlineUtc);
                ArmReplayTimer(ComputeNextReplayDelay(pending, now));
                return;
            }

            // 只读内存态任务状态：不查库、不建轮、不占 _runLock
            if (IsLibraryScanRunning())
            {
                _logger?.Info("[StrmProbe] scheduled replay check: library scan still running; waiting (deadlineUtc={0:o})",
                    pending.DeadlineUtc);
                ArmReplayTimer(ComputeNextReplayDelay(pending, now));
                return;
            }

            _logger?.Info("[StrmProbe] scheduled replay check: library scan idle; starting replay round (source={0} waitedMinutes={1})",
                pending.SourceRoundType, (int)Math.Max(0, (now - pending.TriggerUtc).TotalMinutes));

            var result = await RunRoundAsync(RoundTypeScheduledReplay, false, null, CancellationToken.None).ConfigureAwait(false);
            if (IsDisposed) return;

            if (result == StrmRoundRunResult.SkippedBusy)
            {
                _logger?.Info("[StrmProbe] scheduled replay deferred: another round/cleanup is running; pending kept");
                ArmReplayTimer(ComputeNextReplayDelay(pending, DateTime.UtcNow));
                return;
            }

            if (result == StrmRoundRunResult.AbortedLibraryScan)
            {
                StrmPendingScheduledReplay current;
                lock (_replayLock)
                {
                    current = _pendingReplay;
                }

                if (current != null)
                {
                    ArmReplayTimer(ComputeNextReplayDelay(current, DateTime.UtcNow));
                }

                return;
            }

            if (result == StrmRoundRunResult.AbortedNoReachableOrigin)
            {
                _logger?.Info("[StrmProbe] scheduled replay aborted: no reachable origin; retry next check");
                ArmReplayTimer(ComputeNextReplayDelay(pending, DateTime.UtcNow));
                return;
            }

            ClearPendingReplay("replay-" + result.ToString().ToLowerInvariant());
        }

        private void RestorePendingEventProbes()
        {
            var pending = StrmProbeStateStore.GetPendingEventProbes();
            if (pending.Count == 0) return;

            var now = DateTime.UtcNow;
            var earliest = pending[0].EnqueuedUtc;
            for (var i = 1; i < pending.Count; i++)
            {
                if (pending[i].EnqueuedUtc < earliest) earliest = pending[i].EnqueuedUtc;
            }

            if (ComputeReplayDeadlineUtc(earliest) <= now)
            {
                StrmProbeStateStore.ClearPendingEventProbes();
                _logger?.Info("[StrmProbe] pending event probes expired on startup; cleared: count={0}", pending.Count);
                return;
            }

            _logger?.Info("[StrmProbe] pending event probes restored: count={0}", pending.Count);
            if (CurrentOptions.EnableStrmProbe)
            {
                ArmPendingEventTimer(PendingEventReplayCheckInterval);
            }
        }

        private void ArmPendingEventProbesIfAny()
        {
            var pending = StrmProbeStateStore.GetPendingEventProbes();
            if (pending.Count == 0) return;
            ArmPendingEventTimer(PendingEventReplayCheckInterval);
        }

        private void ArmPendingEventTimer(TimeSpan delay)
        {
            lock (_pendingEventLock)
            {
                if (IsDisposed) return;
                DisposePendingEventTimerLocked();
                if (delay < TimeSpan.FromSeconds(1)) delay = TimeSpan.FromSeconds(1);
                _pendingEventTimer = new Timer(OnPendingEventTimerFired, null, delay, Timeout.InfiniteTimeSpan);
            }
        }

        private void DisposePendingEventTimer()
        {
            lock (_pendingEventLock)
            {
                DisposePendingEventTimerLocked();
            }
        }

        private void DisposePendingEventTimerLocked()
        {
            var t = _pendingEventTimer;
            _pendingEventTimer = null;
            if (t != null)
            {
                try { t.Dispose(); } catch { }
            }
        }

        private void OnPendingEventTimerFired(object state)
        {
            if (IsDisposed) return;
            Task.Run(async () =>
            {
                try
                {
                    await CheckPendingEventProbesAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 取消：pending 保留，下次启动/周期继续
                }
                catch (Exception ex)
                {
                    _logger?.Warn("[StrmProbe] pending event probes check error: {0}", StrmProbeUrl.SanitizeForLog(ex.Message));
                }
            });
        }

        private async Task CheckPendingEventProbesAsync()
        {
            if (IsDisposed) return;

            var pending = StrmProbeStateStore.GetPendingEventProbes();
            if (pending.Count == 0) return;

            if (Interlocked.CompareExchange(ref _eventFiring, 1, 0) != 0)
            {
                _logger?.Info("[StrmProbe] pending event probes check: event probe batch running; waiting (count={0})", pending.Count);
                ArmPendingEventTimer(PendingEventReplayCheckInterval);
                return;
            }

            try
            {
                var now = DateTime.UtcNow;
                var active = new List<StrmPendingEventProbe>(pending.Count);
                var expired = 0;
                foreach (var item in pending)
                {
                    if (ComputeReplayDeadlineUtc(item.EnqueuedUtc) <= now)
                    {
                        StrmProbeStateStore.RemovePendingEventProbe(item.Path);
                        expired++;
                        continue;
                    }

                    active.Add(item);
                }

                if (expired > 0)
                {
                    _logger?.Info("[StrmProbe] pending event probes expired: dropped={0} remaining={1}", expired, active.Count);
                }

                if (active.Count == 0) return;

                if (!CurrentOptions.EnableStrmProbe)
                {
                    _logger?.Info("[StrmProbe] pending event probes waiting: service disabled (count={0})", active.Count);
                    ArmPendingEventTimer(PendingEventReplayCheckInterval);
                    return;
                }

                if (IsLibraryScanRunning())
                {
                    _logger?.Info("[StrmProbe] pending event probes check: library scan still running; waiting (count={0})", active.Count);
                    ArmPendingEventTimer(PendingEventReplayCheckInterval);
                    return;
                }

                var processed = 0;
                foreach (var item in active)
                {
                    if (IsDisposed) break;

                    var req = new EventProbeRequest
                    {
                        Path = item.Path,
                        InternalId = item.InternalId,
                        ForceReprobe = item.ForceReprobe,
                        Source = string.IsNullOrEmpty(item.Source) ? "PendingEvent" : item.Source,
                    };
                    try
                    {
                        await ProcessEventProbeAsync(req).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // 取消：仍按已处理移除该项
                    }
                    catch (Exception ex)
                    {
                        _logger?.Warn("[StrmProbe] pending event probe error: {0}", StrmProbeUrl.SanitizeForLog(ex.Message));
                    }
                    finally
                    {
                        StrmProbeStateStore.RemovePendingEventProbe(item.Path);
                        processed++;
                    }
                }

                _logger?.Info("[StrmProbe] pending event probes flushed: processed={0}", processed);
                if (StrmProbeStateStore.GetPendingEventProbes().Count > 0)
                {
                    ArmPendingEventTimer(PendingEventReplayCheckInterval);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _eventFiring, 0);
                lock (_eventQueueLock)
                {
                    if (!_eventQueue.IsEmpty && !_eventTimerPending)
                    {
                        _eventTimerPending = true;
                        try { _eventTimer?.Change(4000, Timeout.Infinite); } catch { }
                    }
                }
            }
        }

        // ── 补全/重探轮 ──

        private async Task<StrmRoundRunResult> RunRoundAsync(string roundType, bool forceReprobe, IProgress<double> progress, CancellationToken externalCt)
        {
            if (IsDisposed) return StrmRoundRunResult.Failed;

            if (!_runLock.Wait(0))
            {
                _logger?.Warn("[StrmProbe] round {0} skipped: another round/cleanup is running", roundType);
                return StrmRoundRunResult.SkippedBusy;
            }

            var sw = Stopwatch.StartNew();
            var startedUtc = DateTime.UtcNow;
            var flushesAtStart = StrmProbeStateStore.FlushCount;
            var summary = new StrmRoundSummary
            {
                Type = roundType,
                StartedUtc = startedUtc,
            };

            CancellationTokenSource linkedCts = null;
            try
            {
                if (IsDisposed) return StrmRoundRunResult.Failed;

                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, externalCt);
                var ct = linkedCts.Token;

                lock (_roundLock)
                {
                    _currentRoundCts = linkedCts;
                    _roundRuntime = new StrmRoundRuntime
                    {
                        Running = true,
                        Type = roundType,
                        Done = 0,
                        Total = 0,
                        StartedUtc = startedUtc,
                    };
                }

                if (!await WaitForLibraryScanIdleAsync(ct, TimeSpan.FromSeconds(20)).ConfigureAwait(false))
                {
                    summary.AbortedReason = "LibraryScanRunning";
                    _logger?.Info("[StrmProbe] round {0} skipped: library scan still running after wait", roundType);
                    if (IsScheduledChainRound(roundType))
                    {
                        RegisterPendingReplay(roundType);
                    }

                    FinishRound(summary, sw, false, flushesAtStart);
                    return StrmRoundRunResult.AbortedLibraryScan;
                }

                var options = CurrentOptions;
                var connectivity = await CheckConnectivityAsync(ct).ConfigureAwait(false);
                if (connectivity.HasOrigins && !connectivity.AnyReachable)
                {
                    summary.AbortedReason = "NoReachableOrigin";
                    _logger?.Warn("[StrmProbe] round {0} aborted: no reachable origin (origins={1})",
                        roundType, connectivity.Records.Count);
                    FinishRound(summary, sw, false, flushesAtStart);
                    return StrmRoundRunResult.AbortedNoReachableOrigin;
                }

                var allItems = EnumerateStrmItems(options);
                var candidates = new List<StrmAtomicItem>();
                var skippedCooldown = 0;
                var skippedProbed = 0;
                var now = DateTime.UtcNow;
                var seenPaths = new HashSet<string>(StringComparer.Ordinal);

                foreach (var item in allItems.OrderByDescending(i => i.InternalId).ThenBy(i => i.Path, StringComparer.Ordinal))
                {
                    if (item == null || string.IsNullOrEmpty(item.Path)) continue;
                    if (!seenPaths.Add(item.Path)) continue;

                    if (!forceReprobe && !IsUnprobed(item))
                    {
                        skippedProbed++;
                        continue;
                    }

                    var entry = StrmProbeStateStore.GetEntry(item.Path);
                    if (IsInCooldown(entry, options, now))
                    {
                        skippedCooldown++;
                        _logger?.Debug("[StrmProbe] skip in cooldown: {0} (failKind={1}, failCount={2})",
                            item.Path, entry.FailKind, entry.FailCount);
                        continue;
                    }

                    if (_inflightPaths.ContainsKey(item.Path))
                    {
                        _logger?.Debug("[StrmProbe] skip inflight path: {0}", item.Path);
                        continue;
                    }

                    candidates.Add(new StrmAtomicItem { Item = item, Path = item.Path });
                }

                // ManualBackfillLimit 仅对 ManualBackfill / ManualReprobe 手动轮生效；
                // Scheduled / ScheduledTask / ScheduledReplay 等定时链轮次不受该上限约束。
                var limit = IsManualLimitedRound(roundType) ? options.ManualBackfillLimit : 0;
                if (limit > 0 && candidates.Count > limit)
                {
                    candidates = candidates.Take(limit).ToList();
                }

                summary.Candidates = candidates.Count;
                summary.Skipped += skippedCooldown;
                summary.SkippedCooldown = skippedCooldown;
                summary.SkippedProbed = skippedProbed;

                _logger?.Info("[StrmProbe] round start: type={0} candidates={1} skippedProbed={2} skippedCooldown={3} forceReprobe={4} concurrency={5} timeoutSeconds={6} limit={7}",
                    roundType, candidates.Count, skippedProbed, skippedCooldown, forceReprobe, GetProbeConcurrency(),
                    Clamp(options.ProbeTimeoutSeconds, 1, 60), limit);

                lock (_roundLock)
                {
                    _roundRuntime.Total = candidates.Count;
                    _roundRuntime.Done = 0;
                }

                SafeReport(progress, 0);

                if (candidates.Count == 0)
                {
                    FinishRound(summary, sw, false, flushesAtStart);
                    return StrmRoundRunResult.Completed;
                }

                var queue = new ConcurrentQueue<StrmAtomicItem>(candidates);
                var done = 0;
                var success = 0;
                var failed = 0;
                var skipped = 0;
                var active = 0;
                var maxConcurrent = 0;
                var warnCounters = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
                var workerCount = Math.Min(Math.Max(1, GetProbeConcurrency()), candidates.Count);
                var workers = new List<Task>();

                for (var i = 0; i < workerCount; i++)
                {
                    workers.Add(Task.Run(async () =>
                    {
                        while (true)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (!queue.TryDequeue(out var cand)) break;

                            var jitterMs = Random.Shared.Next(200, 501);
                            await Task.Delay(jitterMs, ct).ConfigureAwait(false);

                            if (!_inflightPaths.TryAdd(cand.Path, 0))
                            {
                                Interlocked.Increment(ref skipped);
                                continue;
                            }

                            var acquired = false;
                            try
                            {
                                var cur = Interlocked.Increment(ref active);
                                UpdateMax(ref maxConcurrent, cur);
                                await _probeSemaphore.WaitAsync(ct).ConfigureAwait(false);
                                acquired = true;

                                var outcome = await ProbeItemAsync(cand.Item, cand.Path, ct).ConfigureAwait(false);
                                if (outcome.Success)
                                {
                                    Interlocked.Increment(ref success);
                                    _logger?.Debug("[StrmProbe] probe ok: {0} streams={1}", cand.Path, outcome.StreamCount);
                                }
                                else
                                {
                                    Interlocked.Increment(ref failed);
                                    LogFailure(cand.Path, outcome.FailKind, outcome.Reason, warnCounters);
                                }
                            }
                            finally
                            {
                                if (acquired) _probeSemaphore.Release();
                                Interlocked.Decrement(ref active);
                                _inflightPaths.TryRemove(cand.Path, out _);
                            }

                            var d = Interlocked.Increment(ref done);
                            lock (_roundLock)
                            {
                                _roundRuntime.Done = d;
                            }

                            try
                            {
                                progress?.Report(candidates.Count > 0 ? Math.Min(100.0, d * 100.0 / candidates.Count) : 100.0);
                            }
                            catch
                            {
                                // 进度上报失败不影响轮次
                            }
                        }
                    }));
                }

                var canceled = false;
                try
                {
                    await Task.WhenAll(workers).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    canceled = true;
                }
                catch (Exception ex)
                {
                    _logger?.Warn("[StrmProbe] round worker exception: {0}", StrmProbeUrl.SanitizeForLog(ex.Message));
                }

                if (ct.IsCancellationRequested) canceled = true;

                summary.Success = success;
                summary.Failed = failed;
                summary.Skipped += skipped;
                summary.MaxConcurrent = maxConcurrent;
                summary.Canceled = canceled;
                var completedResult = canceled ? StrmRoundRunResult.Canceled : StrmRoundRunResult.Completed;
                FinishRound(summary, sw, canceled, flushesAtStart);
                if (!canceled) SafeReport(progress, 100);
                return completedResult;
            }
            catch (OperationCanceledException)
            {
                summary.Canceled = true;
                FinishRound(summary, sw, true, flushesAtStart);
                _logger?.Info("[StrmProbe] round {0} canceled; completed results kept", roundType);
                return StrmRoundRunResult.Canceled;
            }
            catch (Exception ex)
            {
                summary.AbortedReason = StrmProbeUrl.SanitizeForLog(ex.Message);
                FinishRound(summary, sw, false, flushesAtStart);
                _logger?.Warn("[StrmProbe] round {0} failed: {1}", roundType, StrmProbeUrl.SanitizeForLog(ex.Message));
                return StrmRoundRunResult.Failed;
            }
            finally
            {
                lock (_roundLock)
                {
                    if (ReferenceEquals(_currentRoundCts, linkedCts))
                    {
                        _currentRoundCts = null;
                    }

                    _roundRuntime = new StrmRoundRuntime { Running = false };
                }

                try { linkedCts?.Dispose(); } catch { }
                _runLock.Release();
            }
        }

        private void FinishRound(StrmRoundSummary summary, Stopwatch sw, bool canceled, long flushesAtStart)
        {
            summary.Canceled = canceled;
            summary.FinishedUtc = DateTime.UtcNow;
            summary.DurationMs = sw.ElapsedMilliseconds;

            // 轮末强制落盘：读完 state 文件必须已包含本轮全部逐条更新
            StrmProbeStateStore.Flush();
            StrmProbeStateStore.SetLastRound(summary);
            var stateFlushes = StrmProbeStateStore.FlushCount - flushesAtStart;

            _logger?.Info("[StrmProbe] round done: type={0} candidates={1} success={2} failed={3} skipped={4} skippedProbed={5} skippedCooldown={6} maxConcurrent={7} durationMs={8}{9}{10} stateFlushes={11}",
                summary.Type,
                summary.Candidates,
                summary.Success,
                summary.Failed,
                summary.Skipped,
                summary.SkippedProbed,
                summary.SkippedCooldown,
                summary.MaxConcurrent,
                summary.DurationMs,
                summary.Canceled ? " canceled=true" : string.Empty,
                string.IsNullOrEmpty(summary.AbortedReason) ? string.Empty : " aborted=" + summary.AbortedReason,
                stateFlushes);
        }

        private void UpdateMax(ref int target, int value)
        {
            while (true)
            {
                var current = Volatile.Read(ref target);
                if (value <= current) return;
                if (Interlocked.CompareExchange(ref target, value, current) == current) return;
            }
        }

        private void SafeReport(IProgress<double> progress, double value)
        {
            try { progress?.Report(value); } catch { }
        }

        private void LogFailure(string path, string failKind, string reason, ConcurrentDictionary<string, int> warnCounters)
        {
            var count = warnCounters.AddOrUpdate(failKind ?? StrmProbeFailKinds.Other, 1, (_, prev) => prev + 1);
            if (count <= MaxWarnPerKindPerRound)
            {
                _logger?.Warn("[StrmProbe] probe failed: path={0} failKind={1} reason={2}",
                    path, failKind, StrmProbeUrl.SanitizeForLog(reason ?? string.Empty));
            }
            else if (count == MaxWarnPerKindPerRound + 1)
            {
                _logger?.Warn("[StrmProbe] probe failures for {0} exceed {1}; further failures logged as Debug",
                    failKind, MaxWarnPerKindPerRound);
            }
            else
            {
                _logger?.Debug("[StrmProbe] probe failed: path={0} failKind={1}", path, failKind);
            }
        }

        private bool IsInCooldown(StrmPathState entry, StrmProbeOptions options, DateTime nowUtc)
        {
            if (entry == null || entry.FailCount < 3 || !entry.LastFailUtc.HasValue) return false;
            var hours = Clamp(options.FailureCooldownHours, 1, 168);
            return nowUtc - entry.LastFailUtc.Value < TimeSpan.FromHours(hours);
        }

        // ── 候选枚举与范围筛选 ──

        private List<BaseItem> QueryAllStrmItems()
        {
            try
            {
                var query = new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { nameof(Movie), nameof(Episode) },
                    MediaTypes = new[] { MediaType.Video },
                    HasPath = true,
                    Recursive = true,
                };

                var items = _libraryManager.GetItemList(query) ?? Array.Empty<BaseItem>();
                return items.Where(i => i != null
                    && i.ExtraType == null
                    && !string.IsNullOrEmpty(i.Path)
                    && i.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
            catch (Exception ex)
            {
                _logger?.Warn("[StrmProbe] 枚举 STRM 条目失败：{0}", StrmProbeUrl.SanitizeForLog(ex.Message));
                return new List<BaseItem>();
            }
        }

        private List<BaseItem> EnumerateStrmItems(StrmProbeOptions options)
        {
            var all = QueryAllStrmItems();
            if (all.Count == 0) return all;

            List<string> allowedRoots = null;
            var filter = options != null ? (options.LibraryScopeFilter ?? string.Empty) : string.Empty;
            var tokens = filter.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim())
                .Where(t => t.Length > 0)
                .ToList();

            if (tokens.Count > 0)
            {
                allowedRoots = new List<string>();
                var matchedFolders = new List<VirtualFolderInfo>();
                List<VirtualFolderInfo> folders;
                try
                {
                    folders = _libraryManager.GetVirtualFolders() ?? new List<VirtualFolderInfo>();
                }
                catch (Exception ex)
                {
                    _logger?.Warn("[StrmProbe] 获取媒体库列表失败：{0}", StrmProbeUrl.SanitizeForLog(ex.Message));
                    folders = new List<VirtualFolderInfo>();
                }

                var invalidTokens = new List<string>();
                foreach (var token in tokens)
                {
                    var hit = folders.FirstOrDefault(f => f != null
                        && (string.Equals(f.Name, token, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(f.ItemId, token, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(f.Id, token, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(f.Guid, token, StringComparison.OrdinalIgnoreCase)));
                    if (hit == null)
                    {
                        invalidTokens.Add(token);
                        continue;
                    }

                    matchedFolders.Add(hit);
                }

                if (invalidTokens.Count > 0)
                {
                    _logger?.Warn("[StrmProbe] LibraryScopeFilter 非法项已忽略：{0}", string.Join(",", invalidTokens));
                }

                foreach (var folder in matchedFolders)
                {
                    if (folder.Locations == null) continue;
                    foreach (var loc in folder.Locations)
                    {
                        if (!string.IsNullOrWhiteSpace(loc))
                        {
                            allowedRoots.Add(NormalizeDirectory(loc));
                        }
                    }
                }

                if (allowedRoots.Count == 0)
                {
                    _logger?.Warn("[StrmProbe] LibraryScopeFilter 未匹配到任何媒体库，本轮候选为 0");
                    return new List<BaseItem>();
                }
            }
            else
            {
                allowedRoots = new List<string>();
                try
                {
                    foreach (var folder in _libraryManager.GetVirtualFolders() ?? new List<VirtualFolderInfo>())
                    {
                        if (folder?.Locations == null) continue;
                        foreach (var loc in folder.Locations)
                        {
                            if (!string.IsNullOrWhiteSpace(loc))
                            {
                                allowedRoots.Add(NormalizeDirectory(loc));
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger?.Warn("[StrmProbe] 获取媒体库路径失败：{0}", StrmProbeUrl.SanitizeForLog(ex.Message));
                }
            }

            var result = new List<BaseItem>();
            foreach (var item in all)
            {
                try
                {
                    var full = Path.GetFullPath(item.Path);
                    if (allowedRoots.Any(root => IsPathUnderRoot(full, root)))
                    {
                        result.Add(item);
                    }
                }
                catch
                {
                    // 非法路径不入候选
                }
            }

            return result;
        }

        private bool IsUnprobed(BaseItem item)
        {
            try
            {
                List<MediaStream> streams = null;
                if (item.InternalId > 0)
                {
                    streams = _itemRepository.GetMediaStreams(
                        new MediaStreamQuery { ItemId = item.InternalId }, CancellationToken.None);
                }

                if (streams == null)
                {
                    streams = item.GetMediaStreams() ?? new List<MediaStream>();
                }

                var hasAv = streams.Any(s => s != null
                    && (s.Type == MediaStreamType.Video || s.Type == MediaStreamType.Audio));
                return !hasAv || !item.RunTimeTicks.HasValue || item.RunTimeTicks.GetValueOrDefault() <= 0;
            }
            catch
            {
                return true;
            }
        }

        // ── 单条探测与写回 ──

        private async Task<ProbeOutcome> ProbeItemAsync(BaseItem item, string path, CancellationToken ct)
        {
            var outcome = new ProbeOutcome();
            if (item == null || string.IsNullOrEmpty(path))
            {
                outcome.FailKind = StrmProbeFailKinds.InvalidStrm;
                outcome.Reason = "item/path empty";
                return outcome;
            }

            var now = DateTime.UtcNow;
            var itemGuid = item.Id.ToString("N");

            var text = StrmProbeUrl.ReadAllTextSafe(path);
            if (text == null)
            {
                StrmProbeStateStore.RecordFailure(path, itemGuid, item.InternalId,
                    StrmProbeUrl.Sha256Hex(string.Empty), StrmProbeFailKinds.InvalidStrm, false, now);
                outcome.FailKind = StrmProbeFailKinds.InvalidStrm;
                outcome.Reason = "strm file missing or unreadable";
                return outcome;
            }

            var firstLine = StrmProbeUrl.FirstNonEmptyLine(text);
            var target = StrmProbeUrl.Analyze(firstLine);
            if (!target.Valid)
            {
                StrmProbeStateStore.RecordFailure(path, itemGuid, item.InternalId,
                    target.UrlHash, StrmProbeFailKinds.InvalidStrm, false, now);
                outcome.FailKind = StrmProbeFailKinds.InvalidStrm;
                outcome.Reason = "strm first line is not a valid http(s) url or existing local path";
                return outcome;
            }

            if (_probeManager == null)
            {
                StrmProbeStateStore.RecordFailure(path, itemGuid, item.InternalId,
                    target.UrlHash, StrmProbeFailKinds.Other, false, now);
                outcome.FailKind = StrmProbeFailKinds.Other;
                outcome.Reason = "IMediaProbeManager unavailable";
                return outcome;
            }

            var options = CurrentOptions;
            var timeoutSeconds = Clamp(options.ProbeTimeoutSeconds, 1, 60);
            MediaInfo probeInfo = null;

            var request = new MediaInfoRequest
            {
                MediaSource = new MediaSourceInfo
                {
                    Path = target.TargetValue,
                    Protocol = target.IsHttp ? MediaProtocol.Http : MediaProtocol.File,
                    IsRemote = target.IsRemote,
                },
                MediaType = DlnaProfileType.Video,
                ExtractChapters = false,
            };

            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                try
                {
                    probeInfo = await _probeManager.GetMediaInfo(request, timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (timeoutCts.IsCancellationRequested)
                    {
                        StrmProbeStateStore.RecordFailure(path, itemGuid, item.InternalId,
                            target.UrlHash, StrmProbeFailKinds.Timeout, true, DateTime.UtcNow);
                        outcome.FailKind = StrmProbeFailKinds.Timeout;
                        outcome.Reason = "probe timeout after " + timeoutSeconds + "s";
                        return outcome;
                    }

                    var kind = ClassifyException(ex);
                    var reason = StrmProbeUrl.SanitizeForLog(CollectMessages(ex));
                    if (target.IsHttp && (kind == StrmProbeFailKinds.NotMedia || kind == StrmProbeFailKinds.Other))
                    {
                        // ffprobe 错误被 Emby 吞成通用文本（只含 -print_format json），用 HTTP 诊断稳定归类
                        var diag = await DiagnoseHttpFailureAsync(target, ct).ConfigureAwait(false);
                        kind = diag.kind;
                        reason = diag.reason;
                    }

                    StrmProbeStateStore.RecordFailure(path, itemGuid, item.InternalId,
                        target.UrlHash, kind, true, DateTime.UtcNow);
                    outcome.FailKind = kind;
                    outcome.Reason = reason;
                    return outcome;
                }
            }

            if (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }

            var streams = probeInfo?.MediaStreams;
            if (probeInfo == null || streams == null || streams.Count == 0)
            {
                // Emby 的 ffprobe 失败只回一个通用 null（不暴露 HTTP 状态/连接错误文本），
                // 这里对 http(s) 目标补一次轻量 HTTP 诊断以稳定归类 FailKind。
                var diagKind = StrmProbeFailKinds.NotMedia;
                var diagReason = "probe returned no streams";
                if (target.IsHttp)
                {
                    var diag = await DiagnoseHttpFailureAsync(target, ct).ConfigureAwait(false);
                    diagKind = diag.kind;
                    diagReason = diag.reason;
                }

                StrmProbeStateStore.RecordFailure(path, itemGuid, item.InternalId,
                    target.UrlHash, diagKind, true, DateTime.UtcNow);
                outcome.FailKind = diagKind;
                outcome.Reason = diagReason;
                return outcome;
            }

            var video = streams.FirstOrDefault(s => s != null
                && s.Type == MediaStreamType.Video
                && s.Width.GetValueOrDefault() > 0
                && s.Height.GetValueOrDefault() > 0);
            if (video == null)
            {
                StrmProbeStateStore.RecordFailure(path, itemGuid, item.InternalId,
                    target.UrlHash, StrmProbeFailKinds.NotMedia, true, DateTime.UtcNow);
                outcome.FailKind = StrmProbeFailKinds.NotMedia;
                outcome.Reason = "probe returned no video stream with width/height";
                return outcome;
            }

            try
            {
                var existing = _itemRepository.GetMediaStreams(
                    new MediaStreamQuery { ItemId = item.InternalId }, ct) ?? new List<MediaStream>();
                var external = existing.Where(s => s != null && s.IsExternal).ToList();

                var merged = new List<MediaStream>();
                foreach (var s in streams)
                {
                    if (s != null) merged.Add(s);
                }

                foreach (var s in external)
                {
                    merged.Add(s);
                }

                // 合并后 Index 统一重排，避免碰撞；IsDefault 等语义原样保留
                for (var i = 0; i < merged.Count; i++)
                {
                    merged[i].Index = i;
                }

                _itemRepository.SaveMediaStreams(item.InternalId, merged, ct);

                if (probeInfo.Size.HasValue && probeInfo.Size.Value > 0)
                {
                    item.Size = probeInfo.Size.Value;
                }

                if (probeInfo.RunTimeTicks.HasValue && probeInfo.RunTimeTicks.Value > 0)
                {
                    item.RunTimeTicks = probeInfo.RunTimeTicks.Value;
                }

                if (!string.IsNullOrWhiteSpace(probeInfo.Container))
                {
                    item.Container = probeInfo.Container;
                }

                if (probeInfo.Bitrate.HasValue && probeInfo.Bitrate.Value > 0)
                {
                    item.TotalBitrate = probeInfo.Bitrate.Value;
                }

                if (video.Width.HasValue && video.Width.Value > 0)
                {
                    item.Width = video.Width.Value;
                }

                if (video.Height.HasValue && video.Height.Value > 0)
                {
                    item.Height = video.Height.Value;
                }

                var parent = item.GetParent();
                _libraryManager.UpdateItems(
                    new List<BaseItem> { item },
                    parent,
                    ItemUpdateType.MetadataImport,
                    false,
                    false,
                    null,
                    ct);

                // 写回后用 API 读回确认流数 = 探测流 + 保留外挂流
                var after = _itemRepository.GetMediaStreams(
                    new MediaStreamQuery { ItemId = item.InternalId }, ct) ?? new List<MediaStream>();
                if (after.Count != merged.Count)
                {
                    _logger?.Warn("[StrmProbe] stream count verify mismatch: path={0} expected={1} actual={2}",
                        path, merged.Count, after.Count);
                    StrmProbeStateStore.RecordFailure(path, itemGuid, item.InternalId,
                        target.UrlHash, StrmProbeFailKinds.Other, true, DateTime.UtcNow);
                    outcome.FailKind = StrmProbeFailKinds.Other;
                    outcome.Reason = "stream count verify mismatch";
                    return outcome;
                }

                StrmProbeStateStore.RecordSuccess(path, itemGuid, item.InternalId, target.UrlHash, DateTime.UtcNow);
                outcome.Success = true;
                outcome.StreamCount = merged.Count;
                return outcome;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                StrmProbeStateStore.RecordFailure(path, itemGuid, item.InternalId,
                    target.UrlHash, StrmProbeFailKinds.Other, true, DateTime.UtcNow);
                outcome.FailKind = StrmProbeFailKinds.Other;
                outcome.Reason = StrmProbeUrl.SanitizeForLog(CollectMessages(ex));
                return outcome;
            }
        }

        private async Task<(string kind, string reason)> DiagnoseHttpFailureAsync(StrmProbeTarget target, CancellationToken ct)
        {
            if (target == null || !target.IsHttp || string.IsNullOrEmpty(target.TargetValue))
            {
                return (StrmProbeFailKinds.NotMedia, "probe returned no streams");
            }

            try
            {
                using (var handler = new HttpClientHandler())
                using (var client = new HttpClient(handler)
                {
                    Timeout = Timeout.InfiniteTimeSpan,
                })
                using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
                    using (var request = new HttpRequestMessage(HttpMethod.Get, target.TargetValue))
                    {
                        request.Headers.TryAddWithoutValidation("Range", "bytes=0-0");
                        // 与 Emby IMediaProbeManager 调用的 ffprobe 使用同一 User-Agent（Lavf/<libavformat 版本>）：
                        // 上游按 IP + UA 判定「多端并发」，同 UA 即视为同一端，探测诊断不会额外触发临时副本。
                        var ffprobeUserAgent = GetFfprobeUserAgent();
                        if (!string.IsNullOrEmpty(ffprobeUserAgent))
                        {
                            request.Headers.TryAddWithoutValidation("User-Agent", ffprobeUserAgent);
                        }
                        using (var response = await client.SendAsync(
                            request,
                            HttpCompletionOption.ResponseHeadersRead,
                            timeoutCts.Token).ConfigureAwait(false))
                        {
                            var code = (int)response.StatusCode;
                            var mediaType = response.Content?.Headers?.ContentType?.MediaType ?? string.Empty;
                            return ClassifyHttpResponse(code, mediaType, response.ReasonPhrase);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return (StrmProbeFailKinds.Timeout, "http diagnose timeout");
            }
            catch (HttpRequestException ex)
            {
                var kind = ClassifyException(ex);
                if (kind == StrmProbeFailKinds.Other)
                {
                    kind = StrmProbeFailKinds.ServiceDown;
                }

                return (kind, StrmProbeUrl.SanitizeForLog(CollectMessages(ex)));
            }
            catch (Exception ex)
            {
                var kind = ClassifyException(ex);
                if (kind == StrmProbeFailKinds.Other)
                {
                    kind = StrmProbeFailKinds.ServiceDown;
                }

                return (kind, StrmProbeUrl.SanitizeForLog(CollectMessages(ex)));
            }
        }

        private static readonly Lazy<string> FfprobeUserAgentLazy =
            new Lazy<string>(ResolveFfprobeUserAgent, LazyThreadSafetyMode.ExecutionAndPublication);

        /// <summary>
        /// 取 Emby 探测调用的 ffprobe 默认 User-Agent（Lavf/&lt;libavformat 版本&gt;）。
        /// 从 ffprobe -version 输出动态解析，不硬编码版本号；解析失败返回空串（诊断请求沿用默认 UA）。
        /// </summary>
        private static string GetFfprobeUserAgent() => FfprobeUserAgentLazy.Value;

        private static string ResolveFfprobeUserAgent()
        {
            try
            {
                var psi = new ProcessStartInfo("ffprobe", "-version")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                using (var process = Process.Start(psi))
                {
                    if (process == null)
                    {
                        return string.Empty;
                    }

                    var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
                    process.WaitForExit(5000);
                    var match = Regex.Match(output, @"libavformat\s+(\d+)\.\s*(\d+)\.\s*(\d+)");
                    return match.Success
                        ? string.Format(CultureInfo.InvariantCulture, "Lavf/{0}.{1}.{2}", match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value)
                        : string.Empty;
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string CollectMessages(Exception ex)
        {
            var sb = new StringBuilder();
            var current = ex;
            var n = 0;
            while (current != null && n < 5)
            {
                if (current is AggregateException agg)
                {
                    foreach (var inner in agg.InnerExceptions.Take(3))
                    {
                        sb.Append(inner?.Message).Append(" | ");
                    }

                    break;
                }

                sb.Append(current.Message).Append(" | ");
                current = current.InnerException;
                n++;
            }

            return sb.ToString();
        }

        /// <summary>HTTP 失败 detail：保留原始状态码与原因短语，便于区分抖动/限流/上游故障。</summary>
        private static string FormatHttpStatus(int code, string reasonPhrase)
        {
            var detail = StrmProbeUrl.SanitizeForLog((reasonPhrase ?? string.Empty).Trim());
            return string.IsNullOrEmpty(detail)
                ? "http status " + code
                : "http status " + code + " " + detail;
        }

        /// <summary>
        /// HTTP 诊断响应 → FailKind：只有 404/410 算上游永久失效；其它 4xx/5xx（401/403/408/429/5xx…）
        /// 是临时上游错误，不计入 ConfirmedInvalid。200/206 但内容非媒体或无流仍归 NotMedia（硬失败）。
        /// </summary>
        internal static (string kind, string reason) ClassifyHttpResponse(int code, string mediaType, string reasonPhrase)
        {
            var status = FormatHttpStatus(code, reasonPhrase);
            if (code == 404 || code == 410)
            {
                return (StrmProbeFailKinds.UpstreamError, status);
            }

            if (code >= 400)
            {
                return (StrmProbeFailKinds.UpstreamTransient, status);
            }

            var type = mediaType ?? string.Empty;
            if (type.IndexOf("text/html", StringComparison.OrdinalIgnoreCase) >= 0
                || type.IndexOf("application/json", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return (StrmProbeFailKinds.NotMedia, "http content-type " + StrmProbeUrl.SanitizeForLog(type));
            }

            if (code == 206 || code == 200)
            {
                return (StrmProbeFailKinds.NotMedia, status + " but ffprobe found no streams");
            }

            return (StrmProbeFailKinds.NotMedia, status);
        }

        private static string ClassifyException(Exception ex)
        {
            var raw = CollectMessages(ex);
            var text = StrmProbeUrl.SanitizeForLog(raw).ToLowerInvariant();

            // 1) 连 origin 失败：DNS / 拒绝 / 连接超时 / TLS
            if (text.Contains("connection refused")
                || text.Contains("connection reset")
                || text.Contains("connection timed out")
                || text.Contains("connect timed out")
                || text.Contains("failed to connect")
                || text.Contains("name or service not known")
                || text.Contains("no such host")
                || text.Contains("temporary failure in name resolution")
                || text.Contains("could not resolve host")
                || text.Contains("network is unreachable")
                || text.Contains("no route to host")
                || text.Contains("ssl")
                || text.Contains("tls")
                || text.Contains("certificate")
                || text.Contains("handshake")
                || text.Contains("econnrefused")
                || text.Contains("socket"))
            {
                return StrmProbeFailKinds.ServiceDown;
            }

            // 2) 404/410：目标不可恢复
            if (Regex.IsMatch(text, @"\b(404|410)\b")
                || text.Contains("not found")
                || text.Contains("gone"))
            {
                return StrmProbeFailKinds.UpstreamError;
            }

            // 3) 上游临时/受限 HTTP 响应（非 404/410 语义）：不构成永久失效
            if (Regex.IsMatch(text, @"\b(400|401|403|405|406|408|409|418|421|422|429|500|501|502|503|504|505|507)\b")
                || text.Contains("forbidden")
                || text.Contains("unauthorized")
                || text.Contains("bad request")
                || text.Contains("bad gateway")
                || text.Contains("service unavailable")
                || text.Contains("internal server error")
                || text.Contains("too many requests"))
            {
                return StrmProbeFailKinds.UpstreamTransient;
            }

            // 4) 超时
            if (text.Contains("timed out")
                || text.Contains("timeout")
                || text.Contains("deadline"))
            {
                return StrmProbeFailKinds.Timeout;
            }

            // 5) 非媒体（HTML/JSON/风控页/无流）
            if (text.Contains("invalid data")
                || text.Contains("processing input")
                || text.Contains("does not contain any stream")
                || text.Contains("no stream")
                || text.Contains("output file")
                || text.Contains("moov atom")
                || text.Contains("text/html")
                || text.Contains("application/json")
                || text.Contains("html")
                || text.Contains("json"))
            {
                return StrmProbeFailKinds.NotMedia;
            }

            return StrmProbeFailKinds.Other;
        }

        // ── 服务连通性 ──

        private async Task<ConnectivityCheckResult> CheckConnectivityAsync(CancellationToken ct)
        {
            var result = new ConnectivityCheckResult();
            var counts = new Dictionary<string, OriginCount>(StringComparer.Ordinal);
            var items = QueryAllStrmItems();

            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var text = StrmProbeUrl.ReadAllTextSafe(item.Path);
                    if (text == null) continue;
                    var firstLine = StrmProbeUrl.FirstNonEmptyLine(text);
                    var target = StrmProbeUrl.Analyze(firstLine);
                    if (!target.Valid || !target.IsHttp) continue;
                    if (!StrmProbeUrl.TryParseOrigin(target.TargetValue, out var origin)) continue;

                    if (!counts.TryGetValue(origin.Origin, out var oc))
                    {
                        oc = new OriginCount { Origin = origin, Count = 0 };
                        counts[origin.Origin] = oc;
                    }

                    oc.Count++;
                }
                catch
                {
                    // 单条 .strm 读取失败不影响 origin 枚举
                }
            }

            result.HasOrigins = counts.Count > 0;
            if (!result.HasOrigins)
            {
                StrmProbeStateStore.SetConnectivity(new List<OriginConnectivityRecord>());
                result.AnyReachable = true;
                _logger?.Info("[StrmProbe] connectivity: no http(s) origins from strm entries");
                return result;
            }

            foreach (var pair in counts.Values.OrderBy(v => v.Origin.Origin, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var rec = await StrmConnectivityChecker.CheckAsync(pair.Origin, pair.Count, ct).ConfigureAwait(false);
                result.Records.Add(rec);
            }

            result.AnyReachable = result.Records.Any(r => r.Ok);
            StrmProbeStateStore.SetConnectivity(result.Records);

            _logger?.Info("[StrmProbe] connectivity checked: origins={0} ok={1} certError={2} unreachable={3}",
                result.Records.Count,
                result.Records.Count(r => r.State == StrmConnectivityStates.Ok),
                result.Records.Count(r => r.State == StrmConnectivityStates.CertError),
                result.Records.Count(r => r.State == StrmConnectivityStates.Unreachable));

            return result;
        }

        private sealed class OriginCount
        {
            internal StrmOriginIdentity Origin { get; set; }
            internal int Count { get; set; }
        }

        // ── 入库/变更监听（去抖 3-5 秒，共享单飞锁与探测 SemaphoreSlim） ──

        private void OnItemAdded(object sender, ItemChangeEventArgs e)
        {
            try
            {
                if (IsDisposed) return;
                var item = e?.Item;
                if (item == null) return;
                var options = CurrentOptions;
                if (!options.EnableStrmProbe || !options.AutoProbeOnItemAdded) return;
                if (!IsEligibleStrmItem(item)) return;

                EnqueueEvent(new EventProbeRequest
                {
                    Path = item.Path,
                    InternalId = item.InternalId,
                    ForceReprobe = false,
                    Source = "ItemAdded",
                });
                _logger?.Debug("[StrmProbe] ItemAdded queued: {0}", item.Path);
            }
            catch (Exception ex)
            {
                _logger?.Debug("[StrmProbe] ItemAdded handler error: {0}", StrmProbeUrl.SanitizeForLog(ex.Message));
            }
        }

        private void OnItemUpdated(object sender, ItemChangeEventArgs e)
        {
            try
            {
                if (IsDisposed) return;
                var item = e?.Item;
                if (item == null) return;
                var options = CurrentOptions;
                if (!options.EnableStrmProbe) return;
                if (!IsEligibleStrmItem(item)) return;

                var days = Clamp(options.ReProbeOnUrlChangeDays, 0, 365);
                if (days <= 0) return;

                var entry = StrmProbeStateStore.GetEntry(item.Path);
                if (entry == null || string.IsNullOrEmpty(entry.LastUrlHash)) return;

                var text = StrmProbeUrl.ReadAllTextSafe(item.Path);
                if (text == null) return;
                var firstLine = StrmProbeUrl.FirstNonEmptyLine(text);
                var target = StrmProbeUrl.Analyze(firstLine);
                if (!target.Valid) return;

                if (string.Equals(target.UrlHash, entry.LastUrlHash, StringComparison.OrdinalIgnoreCase))
                {
                    // 自己写回引发的更新：URL hash 未变 → 忽略
                    return;
                }

                var now = DateTime.UtcNow;
                var lastProbe = entry.LastProbeUtc;
                if (lastProbe.HasValue && now - lastProbe.Value < TimeSpan.FromDays(days))
                {
                    return;
                }

                EnqueueEvent(new EventProbeRequest
                {
                    Path = item.Path,
                    InternalId = item.InternalId,
                    ForceReprobe = true,
                    Source = "ItemUpdated",
                });
                _logger?.Debug("[StrmProbe] ItemUpdated url hash changed queued: {0}", item.Path);
            }
            catch (Exception ex)
            {
                _logger?.Debug("[StrmProbe] ItemUpdated handler error: {0}", StrmProbeUrl.SanitizeForLog(ex.Message));
            }
        }

        private bool IsEligibleStrmItem(BaseItem item)
        {
            if (item == null || item.ExtraType != null) return false;
            if (string.IsNullOrEmpty(item.Path)) return false;
            if (!item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)) return false;
            return item is Movie || item is Episode;
        }

        private void EnqueueEvent(EventProbeRequest request)
        {
            if (request == null || string.IsNullOrEmpty(request.Path)) return;
            _eventQueue.Enqueue(request);
            lock (_eventQueueLock)
            {
                if (_eventTimerPending) return;
                _eventTimerPending = true;
            }

            var t = _eventTimer;
            if (t != null)
            {
                try { t.Change(Random.Shared.Next(3000, 5001), Timeout.Infinite); } catch { }
            }
        }

        private void OnEventTimerFired(object state)
        {
            if (IsDisposed) return;
            lock (_eventQueueLock)
            {
                _eventTimerPending = false;
            }

            if (Interlocked.CompareExchange(ref _eventFiring, 1, 0) != 0) return;

            Task.Run(async () =>
            {
                try
                {
                    var batch = new Dictionary<string, EventProbeRequest>(StringComparer.Ordinal);
                    while (_eventQueue.TryDequeue(out var req))
                    {
                        if (req == null || string.IsNullOrEmpty(req.Path)) continue;
                        if (!batch.TryGetValue(req.Path, out var existing) || req.ForceReprobe)
                        {
                            batch[req.Path] = req;
                        }
                    }

                    for (var i = 0; i < 4 && !IsDisposed; i++)
                    {
                        var scanRunning = IsLibraryScanRunning();
                        if (!scanRunning) break;
                        await Task.Delay(TimeSpan.FromSeconds(5), _disposeCts.Token).ConfigureAwait(false);
                    }

                    if (IsLibraryScanRunning())
                    {
                        var pendingItems = new List<StrmPendingEventProbe>(batch.Count);
                        var enqueuedUtc = DateTime.UtcNow;
                        foreach (var req in batch.Values)
                        {
                            if (req == null || string.IsNullOrEmpty(req.Path)) continue;
                            pendingItems.Add(new StrmPendingEventProbe
                            {
                                Path = req.Path,
                                InternalId = req.InternalId,
                                ForceReprobe = req.ForceReprobe,
                                Source = req.Source ?? string.Empty,
                                EnqueuedUtc = enqueuedUtc,
                            });
                        }

                        if (pendingItems.Count > 0)
                        {
                            var pendingCount = StrmProbeStateStore.MergePendingEventProbes(pendingItems);
                            _logger?.Info("[StrmProbe] library scan still running after wait; deferred to pending event probes: count={0} pending={1}",
                                pendingItems.Count, pendingCount);
                            ArmPendingEventTimer(PendingEventReplayCheckInterval);
                        }

                        return;
                    }

                    foreach (var req in batch.Values)
                    {
                        if (IsDisposed) break;
                        await ProcessEventProbeAsync(req).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    // 取消
                }
                catch (Exception ex)
                {
                    _logger?.Warn("[StrmProbe] event probe batch error: {0}", StrmProbeUrl.SanitizeForLog(ex.Message));
                }
                finally
                {
                    Interlocked.Exchange(ref _eventFiring, 0);
                    lock (_eventQueueLock)
                    {
                        if (!_eventQueue.IsEmpty && !_eventTimerPending)
                        {
                            _eventTimerPending = true;
                            try { _eventTimer?.Change(4000, Timeout.Infinite); } catch { }
                        }
                    }
                }
            });
        }

        private async Task ProcessEventProbeAsync(EventProbeRequest req)
        {
            var options = CurrentOptions;
            if (IsDisposed || !options.EnableStrmProbe) return;
            if (!req.ForceReprobe && !options.AutoProbeOnItemAdded) return;
            if (req.ForceReprobe && Clamp(options.ReProbeOnUrlChangeDays, 0, 365) <= 0) return;

            BaseItem item = null;
            if (req.InternalId > 0)
            {
                try { item = _libraryManager.GetItemById(req.InternalId); } catch { }
            }

            if (item == null)
            {
                try
                {
                    var found = _libraryManager.GetItemList(new InternalItemsQuery
                    {
                        IncludeItemTypes = new[] { nameof(Movie), nameof(Episode) },
                        MediaTypes = new[] { MediaType.Video },
                        HasPath = true,
                        Path = req.Path,
                    });
                    item = found?.FirstOrDefault();
                }
                catch
                {
                    item = null;
                }
            }

            if (item == null || !string.Equals(item.Path, req.Path, StringComparison.Ordinal)) return;
            if (!IsEligibleStrmItem(item)) return;
            if (!req.ForceReprobe && !IsUnprobed(item)) return;

            if (!_inflightPaths.TryAdd(req.Path, 0))
            {
                _logger?.Debug("[StrmProbe] event probe skipped inflight: {0}", req.Path);
                return;
            }

            var acquired = false;
            try
            {
                await _probeSemaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
                acquired = true;
                var outcome = await ProbeItemAsync(item, req.Path, _disposeCts.Token).ConfigureAwait(false);
                if (outcome.Success)
                {
                    _logger?.Debug("[StrmProbe] event probe ok ({0}): {1} streams={2}", req.Source, req.Path, outcome.StreamCount);
                }
                else
                {
                    _logger?.Warn("[StrmProbe] event probe failed ({0}): path={1} failKind={2}", req.Source, req.Path, outcome.FailKind);
                }
            }
            catch (OperationCanceledException)
            {
                // 取消
            }
            catch (Exception ex)
            {
                _logger?.Warn("[StrmProbe] event probe error: {0}", StrmProbeUrl.SanitizeForLog(ex.Message));
            }
            finally
            {
                if (acquired) _probeSemaphore.Release();
                _inflightPaths.TryRemove(req.Path, out _);
            }
        }

        // ── 库扫描让行 ──

        private bool IsLibraryScanRunning()
        {
            try
            {
                var tasks = _taskManager?.ScheduledTasks;
                if (tasks == null) return false;
                foreach (var worker in tasks)
                {
                    if (worker == null || worker.State != TaskState.Running) continue;
                    var name = worker.Name ?? string.Empty;
                    var key = worker.ScheduledTask?.Key ?? string.Empty;
                    if (string.Equals(key, "RefreshLibrary", StringComparison.OrdinalIgnoreCase)
                        || name.IndexOf("scan media library", StringComparison.OrdinalIgnoreCase) >= 0
                        || name.Contains("扫描媒体库")
                        || name.Contains("掃描媒體庫"))
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.Debug("[StrmProbe] scan detection unavailable: {0}", ex.Message);
            }

            return false;
        }

        private async Task<bool> WaitForLibraryScanIdleAsync(CancellationToken ct, TimeSpan maxWait)
        {
            if (!IsLibraryScanRunning()) return true;

            _logger?.Info("[StrmProbe] library scan running; waiting up to {0}s", (int)maxWait.TotalSeconds);
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < maxWait)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                if (!IsLibraryScanRunning()) return true;
            }

            return !IsLibraryScanRunning();
        }

        // ── 失效清理 ──

        private async Task<StrmCleanupOutcome> RunCleanupAsync(
            List<string> explicitPaths,
            bool removeSiblings,
            bool removeFolder,
            string type,
            IProgress<double> progress,
            CancellationToken externalCt)
        {
            var outcome = new StrmCleanupOutcome();
            if (IsDisposed) return outcome;

            if (!_runLock.Wait(0))
            {
                outcome.Busy = true;
                _logger?.Warn("[StrmProbe] cleanup {0} skipped: another round/cleanup is running", type);
                return outcome;
            }

            var sw = Stopwatch.StartNew();
            CancellationTokenSource linkedCts = null;
            try
            {
                if (IsDisposed) return outcome;

                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, externalCt);
                var ct = linkedCts.Token;
                lock (_roundLock)
                {
                    _currentRoundCts = linkedCts;
                    _roundRuntime = new StrmRoundRuntime { Running = true, Type = type, StartedUtc = DateTime.UtcNow };
                }

                if (!await WaitForLibraryScanIdleAsync(ct, TimeSpan.FromSeconds(20)).ConfigureAwait(false))
                {
                    _logger?.Info("[StrmProbe] cleanup {0} skipped: library scan still running after wait", type);
                    outcome.Messages.Add("library scan running");
                    return outcome;
                }

                List<string> paths;
                if (explicitPaths != null)
                {
                    paths = explicitPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.Ordinal).ToList();
                }
                else
                {
                    paths = StrmProbeStateStore.GetEntriesSnapshot()
                        .Where(e => e.ConfirmedInvalid)
                        .Select(e => e.Path)
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(p => p, StringComparer.Ordinal)
                        .ToList();
                }

                lock (_roundLock)
                {
                    _roundRuntime.Total = paths.Count;
                    _roundRuntime.Done = 0;
                }

                _logger?.Info("[StrmProbe] cleanup start: type={0} candidates={1} removeSiblings={2} removeFolder={3}",
                    type, paths.Count, removeSiblings, removeFolder);
                SafeReport(progress, 0);

                var done = 0;
                var canceled = false;
                foreach (var path in paths)
                {
                    if (ct.IsCancellationRequested)
                    {
                        canceled = true;
                        break;
                    }

                    var entry = StrmProbeStateStore.GetEntry(path);
                    StrmCleanupOneResult one;
                    if (entry == null)
                    {
                        one = new StrmCleanupOneResult { Reason = "state entry missing" };
                    }
                    else
                    {
                        one = await CleanupOneAsync(entry, removeSiblings, removeFolder, ct).ConfigureAwait(false);
                    }

                    if (one.Deleted)
                    {
                        outcome.Deleted++;
                        if (one.FolderRemoved) outcome.FolderRemoved++;
                        _logger?.Info("[StrmProbe] cleanup deleted: {0} folderRemoved={1} reason={2}", path, one.FolderRemoved, one.Reason);
                    }
                    else
                    {
                        outcome.Skipped++;
                        if (!string.IsNullOrEmpty(one.Reason))
                        {
                            outcome.Messages.Add(path + " :: " + one.Reason);
                        }

                        _logger?.Info("[StrmProbe] cleanup skipped: {0} reason={1}", path, one.Reason);
                    }

                    done++;
                    lock (_roundLock)
                    {
                        _roundRuntime.Done = done;
                    }

                    try
                    {
                        progress?.Report(paths.Count > 0 ? Math.Min(100.0, done * 100.0 / paths.Count) : 100.0);
                    }
                    catch
                    {
                        // 进度失败忽略
                    }
                }

                StrmProbeStateStore.Flush();
                StrmProbeStateStore.SetLastCleanup(new StrmCleanupSummary
                {
                    TimeUtc = DateTime.UtcNow,
                    Deleted = outcome.Deleted,
                    Skipped = outcome.Skipped,
                    FolderRemoved = outcome.FolderRemoved,
                });

                _logger?.Info("[StrmProbe] cleanup done: type={0} candidates={1} deleted={2} skipped={3} folderRemoved={4} durationMs={5}{6}",
                    type, paths.Count, outcome.Deleted, outcome.Skipped, outcome.FolderRemoved, sw.ElapsedMilliseconds,
                    canceled ? " canceled=true" : string.Empty);
                return outcome;
            }
            catch (OperationCanceledException)
            {
                StrmProbeStateStore.Flush();
                StrmProbeStateStore.SetLastCleanup(new StrmCleanupSummary
                {
                    TimeUtc = DateTime.UtcNow,
                    Deleted = outcome.Deleted,
                    Skipped = outcome.Skipped,
                    FolderRemoved = outcome.FolderRemoved,
                });
                _logger?.Info("[StrmProbe] cleanup canceled: type={0} deleted={1} skipped={2}",
                    type, outcome.Deleted, outcome.Skipped);
                return outcome;
            }
            catch (Exception ex)
            {
                StrmProbeStateStore.Flush();
                _logger?.Warn("[StrmProbe] cleanup failed: {0}", StrmProbeUrl.SanitizeForLog(ex.Message));
                return outcome;
            }
            finally
            {
                lock (_roundLock)
                {
                    if (ReferenceEquals(_currentRoundCts, linkedCts))
                    {
                        _currentRoundCts = null;
                    }

                    _roundRuntime = new StrmRoundRuntime { Running = false };
                }

                try { linkedCts?.Dispose(); } catch { }
                _runLock.Release();
            }
        }

        internal async Task<StrmCleanupOutcome> CleanupPathsForDialogAsync(
            List<string> paths,
            bool removeSiblings,
            bool removeFolder,
            CancellationToken cancellationToken)
        {
            // 服务端二次校验：只接受状态表里 ConfirmedInvalid==true 且条目存在的 path，
            // 其余一律拒绝并记日志（失败/未确认、正常已探、无状态记录的都不得删）。
            var accepted = new List<string>();
            var rejected = new List<string>();
            foreach (var raw in paths ?? new List<string>())
            {
                var path = raw?.Trim();
                if (string.IsNullOrEmpty(path)) continue;

                StrmPathState entry = null;
                try
                {
                    entry = StrmProbeStateStore.GetEntry(path);
                }
                catch (Exception ex)
                {
                    _logger?.Warn("[StrmProbe] dialog cleanup lookup failed: {0}",
                        StrmProbeUrl.SanitizeForLog(ex.Message));
                }

                if (entry == null || !entry.ConfirmedInvalid)
                {
                    rejected.Add(path);
                    continue;
                }

                accepted.Add(path);
            }

            if (rejected.Count > 0)
            {
                _logger?.Warn("[StrmProbe] dialog cleanup rejected {0} path(s): not confirmed invalid (e.g. {1})",
                    rejected.Count, StrmProbeUrl.SanitizeForLog(rejected[0]));
            }

            if (accepted.Count == 0)
            {
                return new StrmCleanupOutcome { Rejected = rejected.Count };
            }

            var outcome = await RunCleanupAsync(accepted, removeSiblings, removeFolder, "DialogCleanup", null, cancellationToken)
                .ConfigureAwait(false);
            outcome.Rejected = rejected.Count;
            return outcome;
        }

        private async Task<StrmCleanupOneResult> CleanupOneAsync(
            StrmPathState entry,
            bool removeSiblings,
            bool removeFolder,
            CancellationToken ct)
        {
            var result = new StrmCleanupOneResult();
            if (entry == null || !entry.ConfirmedInvalid)
            {
                result.Reason = "not confirmed invalid";
                return result;
            }

            var path = entry.Path;
            if (string.IsNullOrEmpty(path) || !path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
            {
                result.Reason = "path not .strm";
                return result;
            }

            // 悬空符号链接：链接本身存在但目标已不存在，按「可删的失效 .strm」处理，
            // 跳过内容读取/哈希/重探，直接走后面的正常删除路径（删链接本身）。
            var danglingSymlink = StrmProbeUrl.IsDanglingSymlink(path);
            if (!danglingSymlink && !File.Exists(path))
            {
                // 文件已不存在但库中可能仍有条目：只补删库条目（不碰盘）；删库失败保留 state 供下轮重试
                var remainingItem = ResolveItem(entry);
                if (remainingItem == null)
                {
                    StrmProbeStateStore.RemoveEntry(path);
                    result.Reason = "strm file missing";
                    return result;
                }

                if (!TryDeleteLibraryItem(remainingItem, path))
                {
                    result.Deleted = true;
                    result.Reason = CleanupReasonLibraryDeleteFailed;
                    return result;
                }

                StrmProbeStateStore.RemoveEntry(path);
                result.Deleted = true;
                result.Reason = CleanupReasonLibraryItemRemoved;
                return result;
            }

            // 解析不到一致 item 视为库中无对应条目：不早退、不删状态，盘仍按既有闸门删除
            var item = ResolveItem(entry);

            string content = null;
            if (!danglingSymlink)
            {
                content = StrmProbeUrl.ReadAllTextSafe(path);
                if (content == null)
                {
                    result.Reason = "strm unreadable";
                    return result;
                }

                var firstLine = StrmProbeUrl.FirstNonEmptyLine(content);
                var hash = StrmProbeUrl.Sha256Hex(firstLine);
                if (string.IsNullOrEmpty(entry.LastUrlHash)
                    || !string.Equals(hash, entry.LastUrlHash, StringComparison.OrdinalIgnoreCase))
                {
                    result.Reason = "content hash changed";
                    return result;
                }

                if (item == null)
                {
                    // 库中无对应条目：探测需要 item 写回，跳过同轮重探；防误删依据 = 已确认失效 + 内容哈希一致
                    _logger?.Info("[StrmProbe] cleanup without Emby item, delete file only: {0}",
                        StrmProbeUrl.SanitizeForLog(path));
                }
                else
                {
                    // 同轮重新探测一次：可通视为恢复 → 清状态、不删
                    var probeOutcome = await ProbeItemAsync(item, path, ct).ConfigureAwait(false);
                    if (probeOutcome.Success)
                    {
                        result.Reason = "recovered";
                        return result;
                    }

                    if (!StrmProbeFailKinds.IsHardFailure(probeOutcome.FailKind))
                    {
                        result.Reason = "reprobe transient failure: " + probeOutcome.FailKind;
                        return result;
                    }
                }
            }
            else
            {
                result.Reason = "dangling symlink";
                _logger?.Info("[StrmProbe] cleanup dangling symlink, delete link only: {0}",
                    StrmProbeUrl.SanitizeForLog(path));
            }

            if (!TryValidateSafeLibraryPath(path, out var root))
            {
                result.Reason = "path outside library root or depth < 2";
                return result;
            }

            string dir;
            string target;
            try
            {
                target = Path.GetFullPath(path);
                dir = Path.GetFullPath(Path.GetDirectoryName(target) ?? string.Empty);
            }
            catch
            {
                result.Reason = "path invalid";
                return result;
            }

            var stem = Path.GetFileNameWithoutExtension(target);
            string[] files;
            try
            {
                files = Directory.GetFiles(dir);
            }
            catch (Exception ex)
            {
                result.Reason = "list dir failed: " + ex.Message;
                return result;
            }

            var attachments = new List<string>();
            foreach (var f in files)
            {
                var full = Path.GetFullPath(f);
                if (string.Equals(full, target, StringComparison.Ordinal)) continue;
                if (IsSameStemAttachment(Path.GetFileName(full), stem))
                {
                    attachments.Add(full);
                }
            }

            var folderRemovable = removeFolder && CanRemoveFolder(dir, target, stem, files);
            var audit = new CleanupAuditCollector();

            if (folderRemovable)
            {
                try
                {
                    var allFiles = files.Select(Path.GetFullPath).OrderBy(p => p, StringComparer.Ordinal).ToList();
                    Directory.Delete(dir, true);
                    audit.RemovedFiles = allFiles;
                    audit.FolderRemoved = true;
                }
                catch (Exception ex)
                {
                    _logger?.Warn("[StrmProbe] remove folder failed, fallback to files only: {0} {1}",
                        dir, StrmProbeUrl.SanitizeForLog(ex.Message));
                    folderRemovable = false;
                }
            }

            if (!folderRemovable)
            {
                try
                {
                    File.Delete(target);
                    audit.RemovedFiles.Add(target);
                }
                catch (Exception ex)
                {
                    result.Reason = "delete strm failed: " + ex.Message;
                    return result;
                }

                if (removeSiblings)
                {
                    foreach (var att in attachments)
                    {
                        try
                        {
                            if (File.Exists(att))
                            {
                                File.Delete(att);
                                audit.RemovedFiles.Add(att);
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger?.Warn("[StrmProbe] delete sibling failed: {0} {1}",
                                att, StrmProbeUrl.SanitizeForLog(ex.Message));
                        }
                    }
                }
            }

            StrmProbeStateStore.AppendCleanupAudit(new StrmCleanupLogEntry
            {
                Time = DateTime.UtcNow,
                Path = path,
                ItemId = item?.Id.ToString("N") ?? string.Empty,
                StrmContent = content ?? string.Empty,
                RemovedFiles = audit.RemovedFiles,
                FolderRemoved = audit.FolderRemoved,
            });

            if (item == null)
            {
                // 库中无对应条目：只删盘 + 清状态
                StrmProbeStateStore.RemoveEntry(path);
                result.Deleted = true;
                result.FolderRemoved = audit.FolderRemoved;
                result.Reason = CleanupReasonEmbyItemMissing;
                return result;
            }

            // 通知 Emby 移除该条目（只针对当前 BaseItem/InternalId，多版本组其它版本不动）
            if (!TryDeleteLibraryItem(item, path))
            {
                // 删库失败不丢 state：条目留在已确认失效列表，下轮因文件缺失走补删库重试
                result.Deleted = true;
                result.FolderRemoved = audit.FolderRemoved;
                result.Reason = CleanupReasonLibraryDeleteFailed;
                return result;
            }

            StrmProbeStateStore.RemoveEntry(path);
            result.Deleted = true;
            result.FolderRemoved = audit.FolderRemoved;
            return result;
        }

        /// <summary>
        /// 删除与 .strm 对应的 Emby 库条目（不删盘，只删库行与内部 metadata）。 
        /// 主路径失败时保留 DeleteItems 兜底，但仍返回 false：兜底只删 DB 行不发 ItemRemoved，不算删库成功。
        /// </summary>
        private bool TryDeleteLibraryItem(BaseItem item, string path)
        {
            try
            {
                var parent = item.GetParent();
                _libraryManager.DeleteItem(item, new DeleteOptions { DeleteFileLocation = false }, parent, false);
                return true;
            }
            catch (Exception ex)
            {
                _logger?.Warn("[StrmProbe] DeleteItem failed, fallback DeleteItems: {0} {1}",
                    StrmProbeUrl.SanitizeForLog(path), StrmProbeUrl.SanitizeForLog(ex.Message));
                try
                {
                    _libraryManager.DeleteItems(new[] { item.InternalId });
                }
                catch (Exception ex2)
                {
                    _logger?.Warn("[StrmProbe] DeleteItems failed: {0} {1}",
                        StrmProbeUrl.SanitizeForLog(path), StrmProbeUrl.SanitizeForLog(ex2.Message));
                }

                return false;
            }
        }

        /// <summary>
        /// 解析与 entry 对应的 Emby item：先试 entry.ItemId（GUID），再回退 entry.InternalId；
        /// 只有 Path 与 entry.Path 一致的候选才算解析成功，不一致的候选跳过继续尝试下一个。
        /// </summary>
        private BaseItem ResolveItem(StrmPathState entry)
        {
            string expectedPath;
            try
            {
                expectedPath = Path.GetFullPath(entry.Path);
            }
            catch
            {
                _logger?.Debug("[StrmProbe] resolve item skipped: reason={0}", CleanupReasonItemPathInvalid);
                return null;
            }

            try
            {
                if (!string.IsNullOrEmpty(entry.ItemId))
                {
                    if (Guid.TryParse(entry.ItemId, out var guid))
                    {
                        var item = _libraryManager.GetItemById(guid);
                        if (IsMatchingItemPath(item, expectedPath, entry.Path)) return item;
                    }

                    if (long.TryParse(entry.ItemId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                    {
                        var item = _libraryManager.GetItemById(id);
                        if (IsMatchingItemPath(item, expectedPath, entry.Path)) return item;
                    }
                }

                if (entry.InternalId > 0)
                {
                    var item = _libraryManager.GetItemById(entry.InternalId);
                    if (IsMatchingItemPath(item, expectedPath, entry.Path)) return item;
                }
            }
            catch (Exception ex)
            {
                _logger?.Debug("[StrmProbe] resolve item failed: {0}", ex.Message);
            }

            return null;
        }

        private bool IsMatchingItemPath(BaseItem item, string expectedFullPath, string entryPath)
        {
            if (item == null) return false;
            try
            {
                if (!string.IsNullOrEmpty(item.Path)
                    && string.Equals(Path.GetFullPath(item.Path), expectedFullPath, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            catch
            {
                // 候选路径无效按不匹配处理
            }

            _logger?.Debug("[StrmProbe] resolve item skipped: reason={0} itemInternalId={1} path={2}",
                CleanupReasonItemPathMismatch, item.InternalId, StrmProbeUrl.SanitizeForLog(entryPath));
            return false;
        }

        private bool CanRemoveFolder(string dir, string target, string stem, string[] files)
        {
            try
            {
                if (Directory.GetDirectories(dir).Length > 0)
                {
                    // 有子目录就不是纯附件目录
                    return false;
                }

                foreach (var f in files)
                {
                    var full = Path.GetFullPath(f);
                    if (string.Equals(full, target, StringComparison.Ordinal)) continue;

                    var name = Path.GetFileName(full);
                    var ext = Path.GetExtension(name);

                    // 视频/音频（含 .strm）优先判为「其他视频」→ 不删目录
                    if (VideoAudioExtensions.Contains(ext))
                    {
                        return false;
                    }

                    if (!IsSameStemAttachment(name, stem))
                    {
                        return false;
                    }
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsSameStemAttachment(string fileName, string stem)
        {
            if (string.IsNullOrEmpty(fileName) || string.IsNullOrEmpty(stem)) return false;

            var ext = Path.GetExtension(fileName);
            if (string.IsNullOrEmpty(ext) || !AttachmentExtensions.Contains(ext)) return false;

            var nameStem = Path.GetFileNameWithoutExtension(fileName);
            if (FolderLevelImageStems.Contains(nameStem)) return false;

            if (string.Equals(nameStem, stem, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return fileName.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase);
        }

        private bool TryValidateSafeLibraryPath(string path, out string rootUsed)
        {
            rootUsed = null;
            try
            {
                var full = Path.GetFullPath(path);
                var dir = Path.GetFullPath(Path.GetDirectoryName(full) ?? string.Empty);
                var roots = new List<string>();
                foreach (var folder in _libraryManager.GetVirtualFolders() ?? new List<VirtualFolderInfo>())
                {
                    if (folder?.Locations == null) continue;
                    foreach (var loc in folder.Locations)
                    {
                        if (!string.IsNullOrWhiteSpace(loc))
                        {
                            roots.Add(NormalizeDirectory(loc));
                        }
                    }
                }

                // 取最具体（最长前缀，含相等）的已注册媒体库根；路径层级校验只针对该根，
                // 不能用更外层的库根绕过「相对媒体库根至少再深 2 级」。
                var bestRoot = roots
                    .Where(r => string.Equals(dir, r, StringComparison.Ordinal)
                        || dir.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    .OrderByDescending(r => r.Length)
                    .FirstOrDefault();
                if (bestRoot != null && dir.Length > bestRoot.Length)
                {
                    var rel = dir.Substring(bestRoot.Length).TrimStart(Path.DirectorySeparatorChar);
                    var segments = rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
                    if (segments.Length >= 2 && !segments.Any(s => s == ".."))
                    {
                        rootUsed = bestRoot;
                        return true;
                    }
                }
            }
            catch
            {
                // 校验失败按不安全处理
            }

            return false;
        }

        // ── 状态/统计/列表（UI 只读） ──

        private ISet<string> BuildLivePaths()
        {
            var live = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in QueryAllStrmItems())
            {
                if (item == null || string.IsNullOrEmpty(item.Path)) continue;
                // 库中仍有该 STRM 条目即保留状态：文件已删但删库失败的条目须留在失效列表供下轮补删库重试
                live.Add(item.Path);
            }

            return live;
        }

        internal void PruneStaleEntries()
        {
            var live = BuildLivePaths();
            StrmProbeStateStore.PruneMissing(live);
        }

        /// <summary>
        /// 状态计数/徽标（供 5 秒轮询）。结果带 TTL 缓存：命中不做库枚举/流查询/File.Exists；
        /// state 有任何变更（轮次结束/清理完成/确认失效/落盘）或 TTL 过期才重算。
        /// </summary>
        internal StrmStatusBadges GetStatusBadges()
        {
            lock (_statusCacheLock)
            {
                var now = DateTime.UtcNow;
                if (_statusCacheBadges != null
                    && now - _statusCacheBuiltUtc < StatusBadgesCacheTtl
                    && _statusCacheMutationVersion == StrmProbeStateStore.MutationVersion)
                {
                    _statusCacheHits++;
                    _logger?.Info("[StrmProbe] status cache hit: ageMs={0} ttlMs={1} hits={2} recomputes={3}",
                        (long)(now - _statusCacheBuiltUtc).TotalMilliseconds,
                        (int)StatusBadgesCacheTtl.TotalMilliseconds,
                        _statusCacheHits,
                        _statusCacheRecomputes);
                    return _statusCacheBadges.Clone();
                }

                var sw = Stopwatch.StartNew();
                var badges = RecomputeStatusBadges(out var enumerations, out var streamQueries);
                sw.Stop();

                _statusCacheBadges = badges.Clone();
                _statusCacheBuiltUtc = DateTime.UtcNow;
                _statusCacheMutationVersion = StrmProbeStateStore.MutationVersion;
                _statusCacheRecomputes++;

                _logger?.Info("[StrmProbe] status cache miss recompute: enumerations={0} streamQueries={1} durationMs={2} hits={3} recomputes={4}",
                    enumerations, streamQueries, sw.ElapsedMilliseconds, _statusCacheHits, _statusCacheRecomputes);
                return badges;
            }
        }

        /// <summary>
        /// 重算状态计数：全库只枚举一次；已探判定用一次批量流查询（Emby library.db 只读查询，
        /// 等价于逐条 IsUnprobed），不再 N 次逐条 GetMediaStreams。
        /// </summary>
        private StrmStatusBadges RecomputeStatusBadges(out int enumerations, out int streamQueries)
        {
            var badges = new StrmStatusBadges();
            enumerations = 1;
            streamQueries = 0;

            var items = QueryAllStrmItems();
            var live = new HashSet<string>(StringComparer.Ordinal);
            var liveItems = new List<BaseItem>(items.Count);
            foreach (var item in items)
            {
                if (item == null || string.IsNullOrEmpty(item.Path)) continue;
                // 库中仍有该 STRM 条目即保留状态：文件已删但删库失败的条目须留在失效列表供下轮补删库重试
                live.Add(item.Path);
                try
                {
                    if (File.Exists(item.Path))
                    {
                        liveItems.Add(item);
                    }
                }
                catch
                {
                    // 路径无效不计
                }
            }

            StrmProbeStateStore.PruneMissing(live);

            var entries = StrmProbeStateStore.GetEntriesSnapshot();
            var entryByPath = new Dictionary<string, StrmPathState>(StringComparer.Ordinal);
            foreach (var entrySnapshot in entries)
            {
                if (entrySnapshot != null && !string.IsNullOrEmpty(entrySnapshot.Path))
                {
                    entryByPath[entrySnapshot.Path] = entrySnapshot;
                }
            }

            var avItemIds = QueryItemIdsWithAvStreamsBulk(out var bulkOk);
            if (bulkOk)
            {
                streamQueries = 1;
            }

            foreach (var item in liveItems)
            {
                entryByPath.TryGetValue(item.Path, out var entry);

                var hasAv = bulkOk
                    ? item.InternalId > 0 && avItemIds.Contains(item.InternalId)
                    : HasAvStreamsPerItem(item, ref streamQueries);

                var unprobed = !hasAv || !item.RunTimeTicks.HasValue || item.RunTimeTicks.GetValueOrDefault() <= 0;
                if (unprobed)
                {
                    if (entry == null || !entry.ConfirmedInvalid)
                    {
                        badges.Pending++;
                    }
                }
                else
                {
                    badges.Probed++;
                }
            }

            var liveEntries = entries.Where(e => e != null && live.Contains(e.Path)).ToList();
            badges.ConfirmedInvalid = liveEntries.Count(e => e.ConfirmedInvalid);
            badges.Failed = liveEntries.Count(e => !e.ConfirmedInvalid && e.FailCount > 0);
            return badges;
        }

        /// <summary>
        /// 一次只读查询取出库中所有带视频/音频流的 ItemId 集合（批量替代逐条 GetMediaStreams）。
        /// 查询失败时返回 false，调用方回退逐条查询，保持计数语义不变。
        /// </summary>
        private HashSet<long> QueryItemIdsWithAvStreamsBulk(out bool ok)
        {
            ok = false;
            var ids = new HashSet<long>();
            try
            {
                using (var conn = _connectionCache.OpenReadConnection())
                {
                    if (conn == null)
                    {
                        _logger?.Warn("[StrmProbe] bulk media stream query unavailable: no db connection");
                        return ids;
                    }

                    var sql = "SELECT DISTINCT ItemId FROM MediaStreams2 WHERE StreamType IN ("
                        + (int)MediaStreamType.Audio + ", " + (int)MediaStreamType.Video + ")";
                    using (var stmt = conn.PrepareStatement(sql))
                    {
                        while (stmt.MoveNext())
                        {
                            ids.Add(stmt.Current.GetInt64(0));
                        }
                    }
                }

                ok = true;
                return ids;
            }
            catch (Exception ex)
            {
                _logger?.Warn("[StrmProbe] bulk media stream query failed, fallback to per-item lookups: {0}", ex.Message);
                return ids;
            }
        }

        private bool HasAvStreamsPerItem(BaseItem item, ref int streamQueries)
        {
            try
            {
                List<MediaStream> streams = null;
                if (item.InternalId > 0)
                {
                    streamQueries++;
                    streams = _itemRepository.GetMediaStreams(
                        new MediaStreamQuery { ItemId = item.InternalId }, CancellationToken.None);
                }

                if (streams == null)
                {
                    streams = item.GetMediaStreams() ?? new List<MediaStream>();
                }

                return streams.Any(s => s != null
                    && (s.Type == MediaStreamType.Video || s.Type == MediaStreamType.Audio));
            }
            catch
            {
                return false;
            }
        }

        internal List<StrmDialogRow> GetDialogRows(string tab, string search)
        {
            return GetDialogData(tab, search, out _, out _);
        }

        /// <summary>
        /// 失效列表数据（只有「已确认失效」与「失败（未确认）」两类）。
        /// 正常（已成功探测）的 STRM 没有状态记录或 FailCount==0，不会出现在任何一类里。
        /// </summary>
        internal List<StrmDialogRow> GetDialogData(string tab, string search, out int confirmedCount, out int failedCount)
        {
            var live = BuildLivePaths();
            StrmProbeStateStore.PruneMissing(live);
            var entries = StrmProbeStateStore.GetEntriesSnapshot();
            confirmedCount = entries.Count(e => e.ConfirmedInvalid);
            failedCount = entries.Count(e => !e.ConfirmedInvalid && e.FailCount > 0);

            var normalizedTab = (tab ?? string.Empty).Trim().ToLowerInvariant();
            IEnumerable<StrmPathState> filtered;
            if (normalizedTab == "failed")
            {
                filtered = entries.Where(e => !e.ConfirmedInvalid && e.FailCount > 0);
            }
            else
            {
                filtered = entries.Where(e => e.ConfirmedInvalid);
            }

            var q = (search ?? string.Empty).Trim();
            if (q.Length > 0)
            {
                filtered = filtered.Where(e =>
                {
                    var path = e.Path ?? string.Empty;
                    var name = Path.GetFileName(path);
                    return path.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                        || (name != null && name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
                });
            }

            var rows = new List<StrmDialogRow>();
            foreach (var e in filtered.OrderBy(x => x.Path, StringComparer.Ordinal))
            {
                var hasOther = false;
                try
                {
                    var dir = Path.GetDirectoryName(e.Path);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    {
                        var full = Path.GetFullPath(e.Path);
                        hasOther = Directory.GetFiles(dir, "*.strm")
                            .Select(Path.GetFullPath)
                            .Any(f => !string.Equals(f, full, StringComparison.Ordinal));
                    }
                }
                catch
                {
                    hasOther = false;
                }

                rows.Add(new StrmDialogRow
                {
                    Path = e.Path,
                    FailKind = e.FailKind ?? string.Empty,
                    ConfirmedAtUtc = e.ConfirmedAtUtc,
                    HasOtherVersionSibling = hasOther,
                });
            }

            return rows;
        }

        internal string ExportCsv(List<StrmDialogRow> rows)
        {
            try
            {
                var path = StrmProbeStateStore.CsvFilePath;
                var sb = new StringBuilder();
                sb.AppendLine("path,failKind,confirmedAt");
                foreach (var row in rows ?? new List<StrmDialogRow>())
                {
                    sb.Append(CsvEscape(row.Path)).Append(',')
                        .Append(CsvEscape(row.FailKind ?? string.Empty)).Append(',')
                        .Append(row.ConfirmedAtUtc.HasValue
                            ? row.ConfirmedAtUtc.Value.ToString("o", CultureInfo.InvariantCulture)
                            : string.Empty)
                        .AppendLine();
                }

                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var tmp = path + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                File.Move(tmp, path, true);
                return path;
            }
            catch (Exception ex)
            {
                _logger?.Warn("[StrmProbe] export csv failed: {0}", ex.Message);
                return null;
            }
        }

        private static string CsvEscape(string value)
        {
            value = value ?? string.Empty;
            if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0) return value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        // ── 通用工具 ──

        private static int Clamp(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static string NormalizeDirectory(string path)
        {
            var full = Path.GetFullPath(path);
            return full.Length > 1 ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
        }

        private static bool IsPathUnderRoot(string fullPath, string root)
        {
            if (string.IsNullOrEmpty(root)) return false;
            var full = Path.GetFullPath(fullPath);
            if (string.Equals(full, root, StringComparison.Ordinal)) return true;
            return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }

        // ── 生命周期 ──

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

            try
            {
                _libraryManager.ItemAdded -= OnItemAdded;
                _libraryManager.ItemUpdated -= OnItemUpdated;
            }
            catch (Exception ex)
            {
                _logger?.Warn("[StrmProbe] unsubscribe events failed: {0}", ex.Message);
            }

            DisposeScheduleTimer();
            DisposeReplayTimer();
            DisposePendingEventTimer();
            try
            {
                _eventTimer?.Dispose();
            }
            catch
            {
                // ignore
            }

            try
            {
                lock (_roundLock)
                {
                    _currentRoundCts?.Cancel();
                }
            }
            catch
            {
                // ignore
            }

            try
            {
                _disposeCts.Cancel();
            }
            catch
            {
                // ignore
            }

            var running = _currentRoundTask;
            if (running != null)
            {
                try
                {
                    running.Wait(TimeSpan.FromMilliseconds(1500));
                }
                catch
                {
                    // 当前轮收尾超时：已取消，不阻塞 Dispose
                }
            }

            while (_eventQueue.TryDequeue(out _))
            {
                // 清空事件队列
            }

            try
            {
                _disposeCts.Dispose();
            }
            catch
            {
                // ignore
            }

            // 服务停止强制落盘并停掉节流定时器
            try
            {
                StrmProbeStateStore.Flush();
                StrmProbeStateStore.StopFlushTimer();
            }
            catch (Exception ex)
            {
                _logger?.Warn("[StrmProbe] final state flush failed: {0}", ex.Message);
            }

            _logger?.Info("[StrmProbe] service disposed");
        }
    }
}
