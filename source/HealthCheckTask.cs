using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;

namespace EmbyAutoAllow
{
    public sealed class HealthCheckTask : IScheduledTask, IConfigurableScheduledTask
    {
        public string Name => "媒体健康检查";
        public string Description =>
            "按媒体库检查 Emby 已保存的封面和视频媒体流信息；不运行 ffprobe，不读取 STRM 指向的视频，也不切换神医助手独占模式。";
        public string Category => "媒体封面助手";
        public string Key => "EmbyAutoAllowHealthCheck";
        public bool IsHidden => false;
        public bool IsEnabled => true;
        public bool IsLogged => true;

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            return Array.Empty<TaskTriggerInfo>();
        }

        public Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            var manager = EntryPoint.Current?.HealthCheck;
            if (manager == null)
                throw new InvalidOperationException("媒体封面助手尚未完成启动，请稍后重试或重启 Emby Server。");
            return manager.RunScheduledAsync(cancellationToken, progress);
        }
    }
}
