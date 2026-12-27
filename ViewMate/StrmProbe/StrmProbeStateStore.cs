using MediaBrowser.Model.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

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

        private static readonly object Gate = new object();
        private static StrmStateFile _state;
        private static ILogger _logger;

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
                        if (loaded.Version != StrmStateFile.CurrentSchemaVersion)
                        {
                            _logger?.Warn("[StrmProbe] 状态文件 schema 版本为 {0}（当前 {1}），按兼容方式读取",
                                loaded.Version, StrmStateFile.CurrentSchemaVersion);
                        }

                        _state = loaded;
                        _state.Version = StrmStateFile.CurrentSchemaVersion;
                        _state.Entries ??= new Dictionary<string, StrmPathState>(StringComparer.Ordinal);
                        _state.Connectivity ??= new List<OriginConnectivityRecord>();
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
            }
            catch (Exception ex)
            {
                _logger?.Warn("[StrmProbe] 写入状态文件失败：{0}", ex.Message);
            }
        }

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
                entry.FirstFailUtc = null;
                entry.LastFailUtc = null;
                entry.ConfirmedInvalid = false;
                entry.ConfirmedAtUtc = null;
                SaveLocked();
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
                if (!string.Equals(entry.FailKind, kind, StringComparison.Ordinal) || entry.FailCount <= 0)
                {
                    entry.FailKind = kind;
                    entry.FailCount = 1;
                    entry.FirstFailUtc = nowUtc;
                }
                else
                {
                    entry.FailCount = entry.FailCount + 1;
                    if (!entry.FirstFailUtc.HasValue)
                    {
                        entry.FirstFailUtc = nowUtc;
                    }
                }

                entry.LastFailUtc = nowUtc;

                if (StrmProbeFailKinds.IsHardFailure(kind) && entry.FailCount >= 3)
                {
                    if (!entry.ConfirmedInvalid)
                    {
                        entry.ConfirmedInvalid = true;
                        entry.ConfirmedAtUtc = nowUtc;
                    }
                }

                SaveLocked();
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
                FirstFailUtc = e.FirstFailUtc,
                LastFailUtc = e.LastFailUtc,
                ConfirmedInvalid = e.ConfirmedInvalid,
                ConfirmedAtUtc = e.ConfirmedAtUtc,
            };
        }
    }
}
