using MediaBrowser.Model.Tasks;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ViewMate.StrmProbe
{
    /// <summary>
    /// 计划任务面板入口：Name「STRM 媒体信息补全」、Category「ViewMate」。
    /// 定时由 StrmProbeService 内部定时器按 ScheduleTime 驱动；
    /// 本任务不声明自动触发器（GetDefaultTriggers 为空），仅供面板手动执行与查看进度/取消。
    /// </summary>
    public sealed class StrmProbeScheduledTask : IScheduledTask
    {
        public string Name => "STRM 媒体信息补全";

        public string Key => "ViewMateStrmProbeBackfill";

        public string Description =>
            "按 ScheduleTime 定时或手动补全未探测 .strm 条目的媒体信息（调用 Emby ffprobe 并写回媒体库）。";

        public string Category => "ViewMate";

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            // 定时由 StrmProbeService 内部定时器按运行期 ScheduleTime 驱动；
            // 这里返回空集合，避免与内部定时器重复触发。
            return new TaskTriggerInfo[0];
        }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            var service = Plugin.Instance != null ? Plugin.StrmProbe : null;
            if (service == null)
            {
                Plugin.Instance?.Logger?.Info("[StrmProbe] scheduled task skipped: service not started");
                return;
            }

            await service.RunScheduledTaskAsync(cancellationToken, progress).ConfigureAwait(false);
        }
    }
}
