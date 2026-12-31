using System;
using System.Collections.Generic;

namespace ViewMate.StrmProbe
{
    /// <summary>单条 .strm 探测失败归类。字符串写入状态文件与日志。</summary>
    internal static class StrmProbeFailKinds
    {
        internal const string None = "";
        internal const string InvalidStrm = "InvalidStrm";
        internal const string ServiceDown = "ServiceDown";
        internal const string RedirectError = "RedirectError";
        internal const string UpstreamError = "UpstreamError";
        internal const string UpstreamTransient = "UpstreamTransient";
        internal const string NotMedia = "NotMedia";
        internal const string Timeout = "Timeout";
        internal const string Other = "Other";

        /// <summary>
        /// 硬失败：只有这些会计入 ConfirmedInvalid。
        /// Timeout / ServiceDown / Other / UpstreamTransient 永不计入。
        /// RedirectError 仅保留给旧状态文件读取，不再新增产出。
        /// </summary>
        internal static bool IsHardFailure(string failKind)
        {
            return string.Equals(failKind, InvalidStrm, StringComparison.Ordinal)
                || string.Equals(failKind, UpstreamError, StringComparison.Ordinal)
                || string.Equals(failKind, NotMedia, StringComparison.Ordinal);
        }
    }

    internal static class StrmConnectivityStates
    {
        internal const string Ok = "Ok";
        internal const string CertError = "CertError";
        internal const string Unreachable = "Unreachable";
    }

    /// <summary>每条 Path 一条状态记录（跨重启持久化）。</summary>
    public sealed class StrmPathState
    {
        public string Path { get; set; } = string.Empty;
        public string ItemId { get; set; } = string.Empty;
        public long InternalId { get; set; }
        public string LastUrlHash { get; set; } = string.Empty;
        public DateTime? LastProbeUtc { get; set; }
        public string FailKind { get; set; } = string.Empty;
        public int FailCount { get; set; }
        /// <summary>独立硬失败累计计数（仅 InvalidStrm/UpstreamError/NotMedia 累加，软失败不加也不清零）。</summary>
        public int HardFailCount { get; set; }
        public DateTime? FirstFailUtc { get; set; }
        public DateTime? LastFailUtc { get; set; }
        public bool ConfirmedInvalid { get; set; }
        public DateTime? ConfirmedAtUtc { get; set; }
    }

    public sealed class OriginConnectivityRecord
    {
        public string Origin { get; set; } = string.Empty;
        public string Display { get; set; } = string.Empty;
        public string Scheme { get; set; } = string.Empty;
        public string Host { get; set; } = string.Empty;
        public int Port { get; set; }
        public int StrmCount { get; set; }
        public string State { get; set; } = StrmConnectivityStates.Unreachable;
        public int LatencyMs { get; set; }
        public bool Ok { get; set; }
        public DateTime LastCheckedUtc { get; set; }
    }

    public sealed class StrmRoundSummary
    {
        public string Type { get; set; } = string.Empty;
        public DateTime StartedUtc { get; set; }
        public DateTime FinishedUtc { get; set; }
        public int Candidates { get; set; }
        public int Success { get; set; }
        public int Failed { get; set; }
        public int Skipped { get; set; }
        public int SkippedCooldown { get; set; }
        public int SkippedProbed { get; set; }
        public int MaxConcurrent { get; set; }
        public long DurationMs { get; set; }
        public bool Canceled { get; set; }
        public string AbortedReason { get; set; } = string.Empty;
    }

    public sealed class StrmCleanupSummary
    {
        public DateTime TimeUtc { get; set; }
        public int Deleted { get; set; }
        public int Skipped { get; set; }
        public int FolderRemoved { get; set; }
    }

    public sealed class StrmCleanupLogEntry
    {
        public DateTime Time { get; set; }
        public string Path { get; set; } = string.Empty;
        public string ItemId { get; set; } = string.Empty;
        public string StrmContent { get; set; } = string.Empty;
        public List<string> RemovedFiles { get; set; } = new List<string>();
        public bool FolderRemoved { get; set; }
    }

    /// <summary>
    /// 定时轮撞媒体库扫描被跳过后的「待补跑」状态（跨重启持久化）：
    /// 记录触发时间（等待起点）、最晚补跑截止时间与来源轮次。
    /// </summary>
    public sealed class StrmPendingScheduledReplay
    {
        public DateTime TriggerUtc { get; set; }
        public DateTime DeadlineUtc { get; set; }
        public string SourceRoundType { get; set; } = string.Empty;
    }

    public sealed class StrmPendingEventProbe
    {
        public string Path { get; set; } = string.Empty;
        public long InternalId { get; set; }
        public bool ForceReprobe { get; set; }
        public string Source { get; set; } = string.Empty;
        public DateTime EnqueuedUtc { get; set; }
    }

    public sealed class StrmStateFile
    {
        /// <summary>schema 3：新增扫描忙时延后的入库事件探测队列；schema 1/2 旧文件按兼容方式读取并迁移。</summary>
        public const int CurrentSchemaVersion = 3;

        public int Version { get; set; } = CurrentSchemaVersion;
        public Dictionary<string, StrmPathState> Entries { get; set; } = new Dictionary<string, StrmPathState>(StringComparer.Ordinal);
        public List<OriginConnectivityRecord> Connectivity { get; set; } = new List<OriginConnectivityRecord>();
        public StrmRoundSummary LastRound { get; set; }
        public StrmCleanupSummary LastCleanup { get; set; }
        public StrmPendingScheduledReplay PendingScheduledReplay { get; set; }
        public List<StrmPendingEventProbe> PendingEventProbes { get; set; } = new List<StrmPendingEventProbe>();
    }

    internal sealed class StrmProbeTarget
    {
        internal string FirstLine { get; set; } = string.Empty;
        internal string TargetValue { get; set; } = string.Empty;
        internal bool IsRemote { get; set; }
        internal bool IsHttp { get; set; }
        internal bool Valid { get; set; }
        internal string UrlHash { get; set; } = string.Empty;
    }

    internal sealed class StrmCleanupOutcome
    {
        internal bool Busy { get; set; }
        internal int Deleted { get; set; }
        internal int Skipped { get; set; }
        internal int Rejected { get; set; }
        internal int FolderRemoved { get; set; }
        internal List<string> Messages { get; set; } = new List<string>();
    }
}
