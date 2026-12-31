using MediaBrowser.Model.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using System.Threading;

namespace ViewMate.StrmProbe
{
    /// <summary>
    /// STRM 探测状态与审计日志的 JSON 持久化（跨重启）。
    /// 位置与仓内其它插件数据文件同序探测：/config/plugins/ → plugins/ → ../plugins/。
    /// 原子写（.tmp + File.Move overwrite），UTF-8 无 BOM。
    /// </summary>
    internal static class StrmProbeStateStore
    {
        internal const string StateFileName = "viewmate-strm-probe-state.json";
        internal const string CleanupLogFileName = "viewmate-strm-probe-cleanup-log.json";
        internal const string CsvFileName = "viewmate-strm-probe-invalid-list.csv";
        internal const int MaxCleanupAuditEntries = 50;
        internal const int MaxPendingEventProbes = 200;

        /// <summary>逐条探测记录的状态落盘节流：距上次落盘满 5 秒，或累计约 50 条脏记录时写盘。</summary>
        private static readonly TimeSpan SaveThrottleInterval = TimeSpan.FromSeconds(5);
        private const int SaveThrottleBatchSize = 50;
        private const int FlushTimerPeriodMs = 1000;

        private static readonly object Gate = new object();
        private static StrmStateFile _state;
        private static ILogger _logger;
        private static bool _dirty;
        private static int _dirtyCount;
        private static DateTime _lastFlushUtc = DateTime.MinValue;
        private static long _flushCount;
        private static long _mutationVersion;
        private static Timer _flushTimer;

        private static readonly JsonSerializerOptions WriteOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };

        private static readonly JsonSerializerOptions ReadOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
        };

        internal static void SetLogger(ILogger logger)
        {
            _logger = logger;
        }

        internal static string ResolvePluginDirectory()
        {
            var candidates = new[]
            {
                "/config/plugins",
                "plugins",
                "../plugins",
            };

            foreach (var dir in candidates)
            {
                try
                {
                    if (Directory.Exists(dir))
                    {
                        return dir;
                    }
                }
                catch
                {
                    // 探测目录失败时继续下一个候选
                }
            }

            return candidates[0];
        }

        internal static string StateFilePath => Path.Combine(ResolvePluginDirectory(), StateFileName);

        internal static string CleanupLogFilePath => Path.Combine(ResolvePluginDirectory(), CleanupLogFileName);

        internal static string CsvFilePath => Path.Combine(ResolvePluginDirectory(), CsvFileName);

        internal static StrmStateFile Loaded
        {
            get
            {
                lock (Gate)
                {
                    EnsureLoadedLocked();
                    return _state;
                }
            }
        }

        private static void EnsureLoadedLocked()
        {
            if (_state != null) return;

            try
            {
                var path = StateFilePath;
                if (File.Exists(path))
                {
                    var json = File.ReadAllText(path, Encoding.UTF8);
                    var loaded = JsonSerializer.Deserialize<StrmStateFile>(json, ReadOptions);
                    if (loaded != null)
                    {
                        var fileVersion = loaded.Version;
                        if (fileVersion != StrmStateFile.CurrentSchemaVersion)
                        {
                            _logger?.Warn("[StrmProbe] 状态文件 schema 版本为 {0}（当前 {1}），按兼容方式读取",
                                fileVersion, StrmStateFile.CurrentSchemaVersion);
                        }

                        _state = loaded;
                        _state.Version = StrmStateFile.CurrentSchemaVersion;
                        _state.Entries ??= new Dictionary<string, StrmPathState>(StringComparer.Ordinal);
                        _state.Connectivity ??= new List<OriginConnectivityRecord>();
                        MigrateLoadedLocked(fileVersion);
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.Warn("[StrmProbe] 读取状态文件失败，按空状态继续：{0}", ex.Message);
            }

            _state = new StrmStateFile();
        }

        /// <summary>
        /// 旧 state 兼容迁移：
        /// - failKind=RedirectError 归一为现行上游临时类（仅读兼容，不再产出）；
        /// - schema 1 条目的硬失败计数按旧 FailCount 回填（软失败为 0，已 ConfirmedInvalid 原样保留）；v2→v3 不重算。
        /// </summary>
        private static void MigrateLoadedLocked(int fileVersion)
        {
            var legacySchema = fileVersion < 2;
            _state.PendingEventProbes ??= new List<StrmPendingEventProbe>();
            _state.PendingEventProbes.RemoveAll(p => p == null || string.IsNullOrEmpty(p.Path));
            var redirectNormalized = 0;
            var hardMigrated = 0;
            foreach (var entry in _state.Entries.Values)
            {
                if (entry == null) continue;

                if (string.Equals(entry.FailKind, StrmProbeFailKinds.RedirectError, StringComparison.Ordinal))
                {
                    entry.FailKind = StrmProbeFailKinds.UpstreamTransient;
                    redirectNormalized++;
                }

                if (legacySchema && entry.HardFailCount == 0 && StrmProbeFailKinds.IsHardFailure(entry.FailKind))
                {
                    entry.HardFailCount = entry.FailCount;
                    hardMigrated++;
                }
            }

            if (redirectNormalized > 0 || hardMigrated > 0)
            {
                _logger?.Info("[StrmProbe] state migrated: schema={0} redirectErrorNormalized={1} hardFailCountMigrated={2}",
                    fileVersion, redirectNormalized, hardMigrated);
            }

            if (legacySchema || redirectNormalized > 0 || fileVersion < StrmStateFile.CurrentSchemaVersion)
            {
                MarkDirtyLocked();
            }
        }

        private static void SaveLocked()
        {
            try
            {
                _state.Version = StrmStateFile.CurrentSchemaVersion;
                var path = StateFilePath;
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var json = JsonSerializer.Serialize(_state, WriteOptions);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                File.Move(tmp, path, true);

                _dirty = false;
                _dirtyCount = 0;
                _lastFlushUtc = DateTime.UtcNow;
                _flushCount++;
                Interlocked.Increment(ref _mutationVersion);
            }
            catch (Exception ex)
            {
                _logger?.Warn("[StrmProbe] 写入状态文件失败：{0}", ex.Message);
            }
        }

        /// <summary>
        /// 高吞吐写入（逐条探测结果）只改内存并标脏；满足 5 秒或约 50 条节流阈值时才整份落盘。
        /// </summary>
        private static void MarkDirtyLocked()
        {
            _dirty = true;
            _dirtyCount++;
            Interlocked.Increment(ref _mutationVersion);
            EnsureFlushTimerLocked();

            if (_dirtyCount >= SaveThrottleBatchSize
                || (DateTime.UtcNow - _lastFlushUtc) >= SaveThrottleInterval)
            {
                SaveLocked();
            }
        }

        private static void EnsureFlushTimerLocked()
        {
            if (_flushTimer != null) return;
            _flushTimer = new Timer(OnFlushTimer, null, FlushTimerPeriodMs, FlushTimerPeriodMs);
        }

        private static void OnFlushTimer(object state)
        {
            try
            {
                lock (Gate)
                {
                    if (_state == null || !_dirty) return;
                    if ((DateTime.UtcNow - _lastFlushUtc) >= SaveThrottleInterval)
                    {
                        SaveLocked();
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.Warn("[StrmProbe] 节流落盘失败：{0}", ex.Message);
            }
        }

        /// <summary>强制把未落盘的状态变更立即写盘（轮末/清理末/PruneMissing/Dispose/服务停止）。</summary>
        internal static void Flush()
        {
            lock (Gate)
            {
                if (_state == null || !_dirty) return;
                SaveLocked();
            }
        }

        internal static void StopFlushTimer()
        {
            lock (Gate)
            {
                var timer = _flushTimer;
                _flushTimer = null;
                if (timer != null)
                {
                    try { timer.Dispose(); } catch { }
                }
            }
        }

        internal static long FlushCount
        {
            get
            {
                lock (Gate)
                {
                    return _flushCount;
                }
            }
        }

        internal static long MutationVersion => Interlocked.Read(ref _mutationVersion);

        internal static StrmPathState GetEntry(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;

            lock (Gate)
            {
                EnsureLoadedLocked();
                if (_state.Entries.TryGetValue(path, out var entry) && entry != null)
                {
                    return CloneEntry(entry);
                }

                return null;
            }
        }

        internal static List<StrmPathState> GetEntriesSnapshot()
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                return _state.Entries.Values.Where(e => e != null).Select(CloneEntry).ToList();
            }
        }

        internal static StrmPathState RecordSuccess(string path, string itemId, long internalId, string urlHash, DateTime nowUtc)
        {
            if (string.IsNullOrEmpty(path)) return null;

            lock (Gate)
            {
                EnsureLoadedLocked();
                if (!_state.Entries.TryGetValue(path, out var entry) || entry == null)
                {
                    entry = new StrmPathState { Path = path };
                    _state.Entries[path] = entry;
                }

                entry.Path = path;
                entry.ItemId = itemId ?? string.Empty;
                entry.InternalId = internalId;
                entry.LastUrlHash = urlHash ?? string.Empty;
                entry.LastProbeUtc = nowUtc;
                entry.FailKind = StrmProbeFailKinds.None;
                entry.FailCount = 0;
                entry.HardFailCount = 0;
                entry.FirstFailUtc = null;
                entry.LastFailUtc = null;
                entry.ConfirmedInvalid = false;
                entry.ConfirmedAtUtc = null;
                MarkDirtyLocked();
                return CloneEntry(entry);
            }
        }

        internal static StrmPathState RecordFailure(
            string path,
            string itemId,
            long internalId,
            string urlHash,
            string failKind,
            bool probed,
            DateTime nowUtc)
        {
            if (string.IsNullOrEmpty(path)) return null;

            lock (Gate)
            {
                EnsureLoadedLocked();
                if (!_state.Entries.TryGetValue(path, out var entry) || entry == null)
                {
                    entry = new StrmPathState { Path = path };
                    _state.Entries[path] = entry;
                }

                entry.Path = path;
                entry.ItemId = itemId ?? string.Empty;
                entry.InternalId = internalId;
                entry.LastUrlHash = urlHash ?? string.Empty;
                if (probed)
                {
                    entry.LastProbeUtc = nowUtc;
                }

                var kind = failKind ?? StrmProbeFailKinds.Other;
                // FailKind 变化（含硬↔软）不再把累计计数重置为 1
                entry.FailKind = kind;
                entry.FailCount = entry.FailCount > 0 ? entry.FailCount + 1 : 1;
                if (!entry.FirstFailUtc.HasValue)
                {
                    entry.FirstFailUtc = nowUtc;
                }

                entry.LastFailUtc = nowUtc;

                // 仅硬失败累加独立计数；软失败既不加也不清零
                if (StrmProbeFailKinds.IsHardFailure(kind))
                {
                    entry.HardFailCount = entry.HardFailCount + 1;
                }

                if (entry.HardFailCount >= 3)
                {
                    if (!entry.ConfirmedInvalid)
                    {
                        entry.ConfirmedInvalid = true;
                        entry.ConfirmedAtUtc = nowUtc;
                    }
                }

                MarkDirtyLocked();
                return CloneEntry(entry);
            }
        }

        internal static bool RemoveEntry(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;

            lock (Gate)
            {
                EnsureLoadedLocked();
                if (_state.Entries.Remove(path))
                {
                    SaveLocked();
                    return true;
                }

                return false;
            }
        }

        /// <summary>
        /// 惰性剔除：item 已不存在 / 文件已不存在的记录从状态里移除，避免僵尸计数。
        /// </summary>
        internal static int PruneMissing(ISet<string> livePaths)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                var stale = new List<string>();
                foreach (var pair in _state.Entries)
                {
                    if (pair.Value == null || string.IsNullOrEmpty(pair.Key) || livePaths == null || !livePaths.Contains(pair.Key))
                    {
                        stale.Add(pair.Key);
                    }
                }

                foreach (var path in stale)
                {
                    _state.Entries.Remove(path);
                }

                if (stale.Count > 0)
                {
                    SaveLocked();
                }

                return stale.Count;
            }
        }

        internal static void SetConnectivity(List<OriginConnectivityRecord> records)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                _state.Connectivity = records ?? new List<OriginConnectivityRecord>();
                SaveLocked();
            }
        }

        internal static List<OriginConnectivityRecord> GetConnectivitySnapshot()
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                return _state.Connectivity.Select(r => new OriginConnectivityRecord
                {
                    Origin = r.Origin,
                    Display = r.Display,
                    Scheme = r.Scheme,
                    Host = r.Host,
                    Port = r.Port,
                    StrmCount = r.StrmCount,
                    State = r.State,
                    LatencyMs = r.LatencyMs,
                    Ok = r.Ok,
                    LastCheckedUtc = r.LastCheckedUtc,
                }).ToList();
            }
        }

        internal static void SetLastRound(StrmRoundSummary summary)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                _state.LastRound = summary;
                SaveLocked();
            }
        }

        internal static StrmRoundSummary GetLastRound()
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                var r = _state.LastRound;
                if (r == null) return null;
                return new StrmRoundSummary
                {
                    Type = r.Type,
                    StartedUtc = r.StartedUtc,
                    FinishedUtc = r.FinishedUtc,
                    Candidates = r.Candidates,
                    Success = r.Success,
                    Failed = r.Failed,
                    Skipped = r.Skipped,
                    SkippedCooldown = r.SkippedCooldown,
                    SkippedProbed = r.SkippedProbed,
                    MaxConcurrent = r.MaxConcurrent,
                    DurationMs = r.DurationMs,
                    Canceled = r.Canceled,
                    AbortedReason = r.AbortedReason,
                };
            }
        }

        internal static void SetLastCleanup(StrmCleanupSummary summary)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                _state.LastCleanup = summary;
                SaveLocked();
            }
        }

        internal static StrmCleanupSummary GetLastCleanup()
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                var c = _state.LastCleanup;
                if (c == null) return null;
                return new StrmCleanupSummary
                {
                    TimeUtc = c.TimeUtc,
                    Deleted = c.Deleted,
                    Skipped = c.Skipped,
                    FolderRemoved = c.FolderRemoved,
                };
            }
        }

        internal static StrmPendingScheduledReplay GetPendingScheduledReplay()
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                var p = _state.PendingScheduledReplay;
                if (p == null) return null;
                return new StrmPendingScheduledReplay
                {
                    TriggerUtc = p.TriggerUtc,
                    DeadlineUtc = p.DeadlineUtc,
                    SourceRoundType = p.SourceRoundType ?? string.Empty,
                };
            }
        }

        internal static void SetPendingScheduledReplay(StrmPendingScheduledReplay pending)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                _state.PendingScheduledReplay = pending == null
                    ? null
                    : new StrmPendingScheduledReplay
                    {
                        TriggerUtc = pending.TriggerUtc,
                        DeadlineUtc = pending.DeadlineUtc,
                        SourceRoundType = pending.SourceRoundType ?? string.Empty,
                    };
                SaveLocked();
            }
        }

        internal static List<StrmPendingEventProbe> GetPendingEventProbes()
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                return _state.PendingEventProbes
                    .Where(p => p != null && !string.IsNullOrEmpty(p.Path))
                    .Select(ClonePendingEventProbe)
                    .ToList();
            }
        }

        internal static int MergePendingEventProbes(IEnumerable<StrmPendingEventProbe> items)
        {
            if (items == null)
            {
                lock (Gate)
                {
                    EnsureLoadedLocked();
                    return _state.PendingEventProbes.Count;
                }
            }

            lock (Gate)
            {
                EnsureLoadedLocked();
                var list = _state.PendingEventProbes;
                var changed = false;
                foreach (var item in items)
                {
                    if (item == null || string.IsNullOrEmpty(item.Path)) continue;

                    var forceReprobe = item.ForceReprobe;
                    var existingIndex = list.FindIndex(p => p != null
                        && string.Equals(p.Path, item.Path, StringComparison.Ordinal));
                    if (existingIndex >= 0)
                    {
                        forceReprobe = forceReprobe || list[existingIndex].ForceReprobe;
                        list.RemoveAt(existingIndex);
                    }

                    list.Add(new StrmPendingEventProbe
                    {
                        Path = item.Path,
                        InternalId = item.InternalId,
                        ForceReprobe = forceReprobe,
                        Source = item.Source ?? string.Empty,
                        EnqueuedUtc = item.EnqueuedUtc,
                    });
                    changed = true;
                }

                var dropped = 0;
                while (list.Count > MaxPendingEventProbes)
                {
                    list.RemoveAt(0);
                    dropped++;
                }

                if (dropped > 0)
                {
                    _logger?.Warn("[StrmProbe] pending event probes truncated: dropped={0} limit={1}",
                        dropped, MaxPendingEventProbes);
                }

                if (changed || dropped > 0)
                {
                    SaveLocked();
                }

                return list.Count;
            }
        }

        internal static bool RemovePendingEventProbe(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;

            lock (Gate)
            {
                EnsureLoadedLocked();
                var removed = _state.PendingEventProbes.RemoveAll(p => p != null
                    && string.Equals(p.Path, path, StringComparison.Ordinal));
                if (removed > 0)
                {
                    SaveLocked();
                    return true;
                }

                return false;
            }
        }

        internal static void ClearPendingEventProbes()
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                if (_state.PendingEventProbes.Count == 0) return;
                _state.PendingEventProbes.Clear();
                SaveLocked();
            }
        }

        internal static void AppendCleanupAudit(StrmCleanupLogEntry entry)
        {
            if (entry == null) return;

            lock (Gate)
            {
                try
                {
                    var path = CleanupLogFilePath;
                    var list = ReadCleanupAuditLocked();
                    list.Add(entry);
                    if (list.Count > MaxCleanupAuditEntries)
                    {
                        list = list.Skip(list.Count - MaxCleanupAuditEntries).ToList();
                    }

                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    var json = JsonSerializer.Serialize(list, WriteOptions);
                    var tmp = path + ".tmp";
                    File.WriteAllText(tmp, json, new UTF8Encoding(false));
                    File.Move(tmp, path, true);
                }
                catch (Exception ex)
                {
                    _logger?.Warn("[StrmProbe] 写入失效清理审计日志失败：{0}", ex.Message);
                }
            }
        }

        internal static List<StrmCleanupLogEntry> ReadCleanupAudit()
        {
            lock (Gate)
            {
                return ReadCleanupAuditLocked();
            }
        }

        private static List<StrmCleanupLogEntry> ReadCleanupAuditLocked()
        {
            try
            {
                var path = CleanupLogFilePath;
                if (!File.Exists(path)) return new List<StrmCleanupLogEntry>();
                var json = File.ReadAllText(path, Encoding.UTF8);
                var list = JsonSerializer.Deserialize<List<StrmCleanupLogEntry>>(json, ReadOptions);
                return list ?? new List<StrmCleanupLogEntry>();
            }
            catch (Exception ex)
            {
                _logger?.Warn("[StrmProbe] 读取失效清理审计日志失败：{0}", ex.Message);
                return new List<StrmCleanupLogEntry>();
            }
        }

        private static StrmPendingEventProbe ClonePendingEventProbe(StrmPendingEventProbe p)
        {
            return new StrmPendingEventProbe
            {
                Path = p.Path ?? string.Empty,
                InternalId = p.InternalId,
                ForceReprobe = p.ForceReprobe,
                Source = p.Source ?? string.Empty,
                EnqueuedUtc = p.EnqueuedUtc,
            };
        }

        private static StrmPathState CloneEntry(StrmPathState e)
        {
            if (e == null) return null;
            return new StrmPathState
            {
                Path = e.Path,
                ItemId = e.ItemId,
                InternalId = e.InternalId,
                LastUrlHash = e.LastUrlHash,
                LastProbeUtc = e.LastProbeUtc,
                FailKind = e.FailKind,
                FailCount = e.FailCount,
                HardFailCount = e.HardFailCount,
                FirstFailUtc = e.FirstFailUtc,
                LastFailUtc = e.LastFailUtc,
                ConfirmedInvalid = e.ConfirmedInvalid,
                ConfirmedAtUtc = e.ConfirmedAtUtc,
            };
        }
    }
}
