using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;
namespace EmbyAutoAllow
{
    public sealed class PosterRepairPreviewTask : IScheduledTask, IConfigurableScheduledTask
    {
        public string Name => "异常海报修复：只读预览";
        public string Description => "仅扫描独立选中的电影库并生成预览，不自动替换。默认没有定时触发器，可自行在 Emby 计划任务中添加。";
        public string Category => "媒体封面助手";
        public string Key => "EmbyAutoAllowPosterRepairPreview";
        public bool IsHidden => false;
        public bool IsEnabled => true;
        public bool IsLogged => true;
        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();
        public Task Execute(CancellationToken token, IProgress<double> progress)
        {
            var entry = EntryPoint.Current ?? throw new InvalidOperationException("插件尚未启动。");
            entry.EnsureNotRestarting();
            return entry.PosterRepair.RunScheduledPreview(token, progress);
        }
    }
}
