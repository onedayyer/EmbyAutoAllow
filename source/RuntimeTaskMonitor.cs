using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Model.Events;
using MediaBrowser.Model.Tasks;

namespace EmbyAutoAllow
{
    public sealed class RuntimeTaskDetail
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Category { get; set; }
        public string Description { get; set; }
        public string State { get; set; }
        public double? Progress { get; set; }
        public DateTime StartedUtc { get; set; }
        public double ElapsedSeconds { get; set; }
        public bool StartTimeObserved { get; set; }
        public string[] LibraryNames { get; set; } = Array.Empty<string>();
        public string LibraryScopeDescription { get; set; }
        public bool LibraryScopeCapturedAtStart { get; set; }
    }
    public sealed class RuntimeLibraryScope
    {
        public string[] Names { get; set; } = Array.Empty<string>();
        public string Description { get; set; }
    }
    public sealed class RuntimeTaskStatus
    {
        public bool StatusKnown { get; set; }
        public DateTime CapturedUtc { get; set; }
        public RuntimeTaskDetail[] Tasks { get; set; } = Array.Empty<RuntimeTaskDetail>();
        public string[] Activities { get; set; } = Array.Empty<string>();
        public string[] Errors { get; set; } = Array.Empty<string>();
        public string RefreshPolicy { get; set; }
    }
    internal sealed class RuntimeTaskMonitor : IDisposable
    {
        private sealed class StartStamp { internal DateTime Time; internal bool Observed; internal RuntimeLibraryScope Scope; }
        private readonly ITaskManager _manager;
        private readonly object _sync = new object();
        private readonly Dictionary<IScheduledTaskWorker, StartStamp> _starts = new Dictionary<IScheduledTaskWorker, StartStamp>();
        private bool _started;
        internal RuntimeTaskMonitor(ITaskManager manager) { _manager = manager; }
        internal Func<IScheduledTaskWorker, RuntimeLibraryScope> ReadScope { get; set; }
        private RuntimeLibraryScope CaptureScope(IScheduledTaskWorker worker)
        {
            try { return ReadScope?.Invoke(worker) ?? new RuntimeLibraryScope { Description = "此任务未提供媒体库范围。" }; }
            catch (Exception ex) { return new RuntimeLibraryScope { Description = "媒体库范围暂不可读：" + ex.GetBaseException().Message }; }
        }
        internal void Start()
        {
            lock (_sync)
            {
                if (_started || _manager == null) return;
                _started = true;
                _manager.TaskExecuting += OnExecuting; _manager.TaskCompleted += OnCompleted;
            }
        }
        private void OnExecuting(object sender, GenericEventArgs<IScheduledTaskWorker> args)
        {
            if (args?.Argument == null) return;
            var scope = CaptureScope(args.Argument);
            lock (_sync) if (_started) _starts[args.Argument] = new StartStamp { Time = DateTime.UtcNow, Scope = scope };
        }
        private void OnCompleted(object sender, TaskCompletionEventArgs args)
        { if (args?.Task != null) lock (_sync) _starts.Remove(args.Task); }
        internal RuntimeTaskStatus Read()
        {
            var now = DateTime.UtcNow;
            var rows = new List<RuntimeTaskDetail>(); var errors = new List<string>();
            var active = new HashSet<IScheduledTaskWorker>();
            try
            {
                var workers = _manager?.ScheduledTasks?.ToArray() ?? throw new InvalidOperationException("Emby 计划任务列表尚未就绪。");
                foreach (var worker in workers)
                {
                    try
                    {
                        if (worker == null) throw new InvalidOperationException("有计划任务实例暂不可读。");
                        var state = worker.State;
                        if (state != TaskState.Running && state != TaskState.Cancelling) continue;
                        active.Add(worker);
                        StartStamp start;
                        lock (_sync)
                        {
                            if (!_starts.TryGetValue(worker, out start))
                                _starts[worker] = start = new StartStamp { Time = now, Observed = true, Scope = CaptureScope(worker) };
                        }
                        var progress = worker.CurrentProgress;
                        if (progress.HasValue && (double.IsNaN(progress.Value) || double.IsInfinity(progress.Value))) progress = null;
                        rows.Add(new RuntimeTaskDetail {
                            Id = worker.Id, Name = string.IsNullOrWhiteSpace(worker.Name) ? "未命名计划任务" : worker.Name,
                            Category = worker.Category, Description = worker.Description, State = state.ToString(),
                            Progress = progress.HasValue ? Math.Max(0, Math.Min(100, progress.Value)) : (double?)null,
                            StartedUtc = start.Time, ElapsedSeconds = Math.Max(0, (now - start.Time).TotalSeconds), StartTimeObserved = start.Observed,
                            LibraryNames = start.Scope?.Names ?? Array.Empty<string>(), LibraryScopeDescription = start.Scope?.Description,
                            LibraryScopeCapturedAtStart = !start.Observed
                        });
                    }
                    catch (Exception ex) { errors.Add("某个计划任务状态读取失败：" + ex.GetBaseException().Message); }
                }
                lock (_sync) foreach (var old in _starts.Keys.Where(w => !active.Contains(w)).ToArray()) _starts.Remove(old);
            }
            catch (Exception ex) { errors.Add(ex.GetBaseException().Message); }
            return new RuntimeTaskStatus { StatusKnown = errors.Count == 0, CapturedUtc = now,
                Tasks = rows.OrderBy(r => r.Category).ThenBy(r => r.Name).ToArray(), Errors = errors.ToArray() };
        }
        public void Dispose()
        {
            lock (_sync)
            {
                if (!_started) return;
                _started = false; _manager.TaskExecuting -= OnExecuting; _manager.TaskCompleted -= OnCompleted; _starts.Clear();
            }
        }
    }
}
