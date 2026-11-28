using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;

namespace EmbyAutoAllow
{
    public sealed class CheckPluginUpdateTask : IScheduledTask, IConfigurableScheduledTask
    {
        public string Name => "检查媒体封面助手更新";
        public string Key => "EmbyAutoAllowCheckUpdate";
        public string Category => "媒体封面助手";
        public string Description => "启用自动检查后查询 GitHub 正式版；仅检查，不自动安装或重启。";
        public bool IsEnabled => true;
        public bool IsHidden => false;
        public bool IsLogged => true;
        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            return new[] { new TaskTriggerInfo { Type = "IntervalTrigger", IntervalTicks = TimeSpan.FromDays(1).Ticks } };
        }
        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            if (Plugin.Instance.Configuration.AutoCheckUpdates)
            {
                await Plugin.Instance.Updater.CheckAsync(cancellationToken).ConfigureAwait(false);
            }
            progress?.Report(100);
        }
    }
}
