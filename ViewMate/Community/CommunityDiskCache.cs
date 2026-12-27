using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using MediaBrowser.Model.Logging;

namespace ViewMate.Community
{
    /// <summary>
    /// 社区查询的 6 小时磁盘缓存：未命中也缓存（负缓存），避免反复打社区接口。
    /// 进程内字典为准 —— 首次使用时读盘一次，之后的 <see cref="Get"/>/<see cref="Set"/> 全走内存，
    /// 不再每次读写/反序列化整份缓存文件；<see cref="Set"/> 只标脏，按节流（≥5 秒或每约 200 次变更）
    /// 落盘，插件 Dispose / 显式 <see cref="Flush"/> 时强制落盘（崩溃最多丢最近一个窗口）。
    /// 位置与其它插件数据文件同序探测（/config/plugins/ → plugins/ → ../plugins/），
    /// 原子写（.tmp + File.Move(overwrite)）、UTF-8 无 BOM；任何失败只 Warn，不影响刷新管线。
    /// 文件格式与旧版一致（Version + Entries，旧缓存文件可直接读取）。
    /// </summary>
    internal static class CommunityDiskCache
    {
        internal static readonly TimeSpan Ttl = TimeSpan.FromHours(6);

        internal const string FileName = "viewmate-community-cache.json";

        /// <summary>两次节流落盘之间的最短间隔。</summary>
        internal static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(5);

        /// <summary>累计变更数达到该值即触发一次节流落盘。</summary>
        internal const int FlushChangeThreshold = 200;

        private static readonly string[] ProbePaths =
        {
            "/config/plugins/" + FileName,
            "plugins/" + FileName,
            "../plugins/" + FileName,
        };

        private static readonly object Gate = new object();
        private static readonly object WriteGate = new object();

        private static readonly JsonSerializerOptions WriteOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        };

        private static readonly JsonSerializerOptions ReadOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
        };

        // ── 进程内状态（Gate 保护）──
        private static Dictionary<string, CacheEntry> _entries;
        private static bool _loaded;
        private static bool _dirty;
        private static int _changesSinceFlush;
        private static DateTime _lastFlushUtc = DateTime.UtcNow;

        // ── 可观测指标（供验收与日志汇总；进程内单调递增）──
        internal static long MemoryLookups { get; private set; }
        internal static long FileReads { get; private set; }
        internal static long FileWrites { get; private set; }

        private class CacheFile
        {
            public int Version { get; set; } = 1;

            public Dictionary<string, CacheEntry> Entries { get; set; } = new Dictionary<string, CacheEntry>();
        }

        private class CacheEntry
        {
            public string At { get; set; }

            public CommunityLookupResult Result { get; set; }
        }

        /// <summary>探测当前生效的缓存文件路径；候选目录都不存在时回退到 /config/plugins/。</summary>
        internal static string ResolvePath()
        {
            foreach (var path in ProbePaths)
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                {
                    return path;
                }
            }

            return ProbePaths[0];
        }

        /// <summary>
        /// 取缓存；未命中或已过期（&gt;6h）返回 null。**纯内存**，不碰文件。
        /// 返回的是缓存内的共享结果实例，调用方只读、不得修改。
        /// </summary>
        internal static CommunityLookupResult Get(string cacheKey, ILogger logger = null)
        {
            if (string.IsNullOrEmpty(cacheKey))
            {
                return null;
            }

            lock (Gate)
            {
                EnsureLoadedLocked(logger);
                MemoryLookups++;

                if (!_entries.TryGetValue(cacheKey, out var entry) || entry?.Result == null)
                {
                    return null;
                }

                if (!DateTime.TryParse(entry.At, out var at) || DateTime.UtcNow - at.ToUniversalTime() > Ttl)
                {
                    return null;
                }

                return entry.Result;
            }
        }

        /// <summary>写缓存（含未命中结果）：只改内存并标脏，节流条件满足时落盘；失败只 Warn。</summary>
        internal static void Set(string cacheKey, CommunityLookupResult result, ILogger logger = null)
        {
            if (string.IsNullOrEmpty(cacheKey) || result == null)
            {
                return;
            }

            CacheFile snapshot = null;
            lock (Gate)
            {
                EnsureLoadedLocked(logger);
                _entries[cacheKey] = new CacheEntry
                {
                    At = DateTime.UtcNow.ToString("o"),
                    Result = result,
                };

                // 顺手清理过期条目，避免缓存无限增长（与旧实现同语义，纯内存扫描）。
                PurgeStaleLocked();

                _dirty = true;
                _changesSinceFlush++;

                var now = DateTime.UtcNow;
                if (_changesSinceFlush >= FlushChangeThreshold || now - _lastFlushUtc >= FlushInterval)
                {
                    snapshot = TakeSnapshotLocked(now);
                }
            }

            if (snapshot != null)
            {
                WriteSnapshot(snapshot, logger);
            }
        }

        /// <summary>强制把当前内存状态落盘（插件 Dispose / 服务停止 / 验收用）；无变更时不写文件。</summary>
        internal static void Flush(ILogger logger = null)
        {
            CacheFile snapshot;
            lock (Gate)
            {
                EnsureLoadedLocked(logger);
                if (!_dirty)
                {
                    return;
                }

                snapshot = TakeSnapshotLocked(DateTime.UtcNow);
            }

            WriteSnapshot(snapshot, logger);
        }

        /// <summary>缓存条目数（内存口径，供校验用）。</summary>
        internal static int Count(ILogger logger = null)
        {
            lock (Gate)
            {
                EnsureLoadedLocked(logger);
                return _entries.Count;
            }
        }

        /// <summary>首次使用时读盘一次（旧格式兼容）；失败只 Warn，按空缓存继续。</summary>
        private static void EnsureLoadedLocked(ILogger logger)
        {
            if (_loaded)
            {
                return;
            }

            _entries = ReadFile(logger);
            _loaded = true;
            _lastFlushUtc = DateTime.UtcNow;
        }

        private static void PurgeStaleLocked()
        {
            List<string> stale = null;
            foreach (var pair in _entries)
            {
                if (!DateTime.TryParse(pair.Value?.At, out var at) || DateTime.UtcNow - at.ToUniversalTime() > Ttl)
                {
                    (stale ??= new List<string>()).Add(pair.Key);
                }
            }

            if (stale == null)
            {
                return;
            }

            foreach (var key in stale)
            {
                _entries.Remove(key);
            }
        }

        private static CacheFile TakeSnapshotLocked(DateTime nowUtc)
        {
            _dirty = false;
            _changesSinceFlush = 0;
            _lastFlushUtc = nowUtc;
            return new CacheFile
            {
                Version = 1,
                Entries = new Dictionary<string, CacheEntry>(_entries),
            };
        }

        private static Dictionary<string, CacheEntry> ReadFile(ILogger logger)
        {
            FileReads++;
            var path = ResolvePath();
            try
            {
                if (!File.Exists(path))
                {
                    return new Dictionary<string, CacheEntry>();
                }

                var raw = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(raw))
                {
                    return new Dictionary<string, CacheEntry>();
                }

                var file = JsonSerializer.Deserialize<CacheFile>(raw, ReadOptions);
                return file?.Entries ?? new Dictionary<string, CacheEntry>();
            }
            catch (Exception ex)
            {
                logger?.Warn("[Community] 读取缓存失败（按空缓存继续）：{0}", ex.Message);
                return new Dictionary<string, CacheEntry>();
            }
        }

        private static void WriteSnapshot(CacheFile file, ILogger logger)
        {
            lock (WriteGate)
            {
                var path = ResolvePath();
                var tmp = path + ".tmp";
                try
                {
                    FileWrites++;
                    File.WriteAllText(tmp, JsonSerializer.Serialize(file, WriteOptions), new UTF8Encoding(false));
                    File.Move(tmp, path, true);
                    logger?.Debug("[Community] 缓存落盘：{0} 条（读盘 {1} 次 / 写盘 {2} 次 / 内存查询 {3} 次）",
                        file.Entries?.Count ?? 0, FileReads, FileWrites, MemoryLookups);
                }
                catch (Exception ex)
                {
                    logger?.Warn("[Community] 写入缓存失败（忽略）：{0}", ex.Message);
                    try
                    {
                        if (File.Exists(tmp))
                        {
                            File.Delete(tmp);
                        }
                    }
                    catch (Exception)
                    {
                        // 清理 tmp 失败无关紧要（IO/权限异常都忽略）。
                    }
                }
            }
        }
    }
}
