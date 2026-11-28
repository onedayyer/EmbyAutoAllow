using System;
using System.Linq;
using MediaBrowser.Model.Tasks;

namespace EmbyAutoAllow
{
    internal static class StrmTaskCoordinator
    {
        internal static string[] GetRunningNames(ITaskManager manager)
        {
            if (manager == null) throw new InvalidOperationException("无法读取计划任务状态。");
            return (manager.ScheduledTasks ?? Array.Empty<IScheduledTaskWorker>())
                .Where(t => t != null && (t.State == TaskState.Running || t.State == TaskState.Cancelling))
                .Where(t => IsStrmTask(t))
                .Select(t => string.IsNullOrWhiteSpace(t.Name) ? "神医计划任务" : t.Name)
                .Distinct().ToArray();
        }

        internal static bool IsStrmTask(IScheduledTaskWorker worker)
        {
            var task = worker.ScheduledTask;
            var assembly = task?.GetType().Assembly.GetName().Name ?? "";
            var category = task?.Category ?? worker.Category ?? "";
            return assembly.StartsWith("StrmAssistant", StringComparison.OrdinalIgnoreCase) ||
                category.IndexOf("Strm", StringComparison.OrdinalIgnoreCase) >= 0 ||
                category.IndexOf("神医", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
