using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Events;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;

namespace EmbyAutoAllow
{
    public sealed class AutoRecheckJob
    {
        public string LibraryId { get; set; }
        public long Revision { get; set; } = 1;
        public string ScanId { get; set; }
        public long ScanRevision { get; set; }
    }

    public sealed class AutoRecheckQueue
    {
        public int SchemaVersion { get; set; } = 1;
        public List<AutoRecheckJob> Jobs { get; set; } = new List<AutoRecheckJob>();
        public string Message { get; set; }
    }

    // Reads saved Emby metadata only; never starts another native extraction task.
    internal sealed class NativeHealthRecheck : IDisposable
    {
        private readonly HealthCheckManager _health;
        private readonly ILibraryManager _library;
        private readonly IApplicationHost _host;
        private readonly ITaskManager _tasks;
        private readonly IJsonSerializer _json;
        private readonly ILogger _logger;
        private readonly Func<string> _readScope;
        private readonly string _path;
        private readonly TimeSpan _delay;
        private readonly object _sync = new object();
        private readonly Dictionary<IScheduledTaskWorker, string[]> _scopes = new Dictionary<IScheduledTaskWorker, string[]>();
        private readonly Dictionary<IScheduledTaskWorker, TaskResult> _lastResults = new Dictionary<IScheduledTaskWorker, TaskResult>();
        private readonly SemaphoreSlim _wake = new SemaphoreSlim(0, 1);
        private readonly CancellationTokenSource _shutdown = new CancellationTokenSource();
        private AutoRecheckQueue _queue;
        private Task _worker = Task.CompletedTask;
        private bool _started, _disposed, _dirty;
        private string _loadError, _lastError;

        internal NativeHealthRecheck(HealthCheckManager health, ILibraryManager library, IApplicationHost host,
            ITaskManager tasks, IApplicationPaths paths, IJsonSerializer json, ILogger logger, Func<string> readScope,
            TimeSpan? delay = null)
        {
            _health = health; _library = library; _host = host; _tasks = tasks; _json = json;
            _logger = logger; _readScope = readScope; _delay = delay ?? TimeSpan.FromSeconds(2);
            _path = Path.Combine(paths.PluginConfigurationsPath, "EmbyAutoAllow-auto-recheck.json");
            _queue = Load();
        }

        internal void Start()
        {
            lock (_sync)
            {
                if (_started || _disposed) return;
                _started = true;
                _tasks.TaskExecuting += OnExecuting;
                _tasks.TaskCompleted += OnCompleted;
                Publish(_loadError != null ? "Failed" : _queue.Jobs.Count > 0 ? "Waiting" : "Idle",
                    _loadError ?? _queue.Message ?? "神医媒体信息提取任务结束后，自动复查已有报告的相关媒体库。");
                _worker = Task.Run(() => WorkAsync(_shutdown.Token));
                Signal();
            }
        }

        private static bool IsExtraction(IScheduledTaskWorker worker) => worker != null &&
            worker.ScheduledTask?.GetType().FullName == "StrmAssistant.ScheduledTask.ExtractMediaInfoTask" &&
            StrmTaskCoordinator.IsStrmTask(worker);

        private string[] ReportedScope()
        {
            var reported = _health.GetStatus().Libraries.Select(l => l.LibraryId).ToArray();
            try
            {
                var scope = (_readScope() ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
                if (scope.Length == 0) return reported;
                var selected = new HashSet<string>(StringComparer.Ordinal);
                foreach (var vf in _library.GetVirtualFolders())
                {
                    if (!scope.Contains(vf.ItemId) && !scope.Contains(vf.Id)) continue;
                    var external = vf.ItemId ?? vf.Id;
                    var item = long.TryParse(external, out var id) ? _library.GetItemById(id) :
                        Guid.TryParse(external, out var guid) ? _library.GetItemById(guid) : null;
                    if (item is Folder folder) selected.Add(folder.InternalId.ToString());
                }
                // An unknown scope token (e.g. native smart scope) must not silently miss an old report.
                return selected.Count == 0 ? reported : reported.Where(selected.Contains).ToArray();
            }
            catch (Exception ex)
            {
                _logger.Warn("Cannot resolve native extraction scope; rechecking existing reports only: {0}", ex.Message);
                return reported;
            }
        }

        private void OnExecuting(object sender, GenericEventArgs<IScheduledTaskWorker> args)
        {
            try
            {
                if (!IsExtraction(args.Argument)) return;
                var scope = ReportedScope();
                lock (_sync)
                {
                    if (_disposed) return;
                    _lastResults.Remove(args.Argument);
                    _scopes[args.Argument] = scope;
                }
            }
            catch (Exception ex) { _logger.ErrorException("Cannot capture native recheck scope.", ex); }
        }

        private void OnCompleted(object sender, TaskCompletionEventArgs args)
        {
            try
            {
                if (!IsExtraction(args.Task) || args.Result == null) return;
                string[] ids;
                lock (_sync)
                {
                    if (_disposed || _loadError != null) return;
                    if (_lastResults.TryGetValue(args.Task, out var previous) && ReferenceEquals(previous, args.Result)) return;
                    _lastResults[args.Task] = args.Result;
                    if (!_scopes.TryGetValue(args.Task, out ids)) ids = null;
                    _scopes.Remove(args.Task);
                }
                ids = ids ?? _health.GetStatus().Libraries.Select(l => l.LibraryId).ToArray();
                lock (_sync)
                {
                    if (_disposed) return;
                    foreach (var id in ids.Distinct())
                    {
                        var job = _queue.Jobs.FirstOrDefault(j => j.LibraryId == id);
                        if (job == null) _queue.Jobs.Add(new AutoRecheckJob { LibraryId = id });
                        else job.Revision++;
                    }
                    _queue.Message = ids.Length > 0 ? "神医任务已结束（" + args.Result.Status + "），已有报告的相关媒体库已排队自动复查。" :
                        "神医任务已结束；相关媒体库尚无扫描报告，请先执行缺失检查。";
                    _dirty = true;
                    try { SaveLocked(); Publish("Waiting", _queue.Message); }
                    catch (Exception ex) { Publish("Failed", "自动复查排队保存失败，将重试：" + ex.Message); }
                    Signal();
                }
            }
            catch (Exception ex) { _logger.ErrorException("Cannot queue native post-task recheck.", ex); }
        }

        private async Task WorkAsync(CancellationToken token)
        {
            try
            {
                while (true)
                {
                    await _wake.WaitAsync(token).ConfigureAwait(false);
                    while (!token.IsCancellationRequested && _loadError == null)
                    {
                        AutoRecheckJob job;
                        lock (_sync)
                        {
                            job = _queue.Jobs.FirstOrDefault();
                            if (job == null) break;
                            job = new AutoRecheckJob { LibraryId = job.LibraryId, Revision = job.Revision,
                                ScanId = job.ScanId, ScanRevision = job.ScanRevision };
                        }
                        try
                        {
                            lock (_sync) SaveLocked(); // Retry failed durable enqueues before starting work.
                            var status = _health.GetStatus();
                            if (_health.IsRunning || !_host.IsStartupComplete || _library.IsScanRunning ||
                                StrmTaskCoordinator.GetRunningNames(_tasks).Length > 0)
                            { Publish("Waiting", "自动复查已排队，等待当前检查、Emby 扫库或神医任务结束。"); await Task.Delay(_delay, token).ConfigureAwait(false); continue; }
                            if (job.ScanId != null && status.ScanId == job.ScanId && status.Status == "Completed")
                            { Complete(job); continue; }
                            if (!status.Libraries.Any(l => l.LibraryId == job.LibraryId) && status.Status == "Completed")
                            { Complete(job, "报告中已不包含该媒体库，已跳过：" + job.LibraryId); continue; }
                            if (!LibraryExists(job.LibraryId))
                            { Complete(job, "媒体库已删除，已跳过自动复查：" + job.LibraryId); continue; }
                            var resuming = status.AutomaticRecheck && status.Status == "Interrupted" && status.TargetLibraryId == job.LibraryId;
                            var scanRevision = resuming ? (job.ScanId == status.ScanId ? job.ScanRevision : 0) : job.Revision;
                            var scan = _health.TryStartAutomaticRecheck(job.LibraryId, token);
                            if (scan == null)
                            { Publish("Paused", "自动复查已排队；当前检查尚未完成或已暂停，请先继续并完成当前扫描。"); await Task.Delay(_delay, token).ConfigureAwait(false); continue; }
                            var scanId = _health.GetStatus().ScanId;
                            lock (_sync)
                            {
                                var current = _queue.Jobs.First(j => j.LibraryId == job.LibraryId);
                                current.ScanId = job.ScanId = scanId; current.ScanRevision = job.ScanRevision = scanRevision;
                                _dirty = true; SaveLocked();
                            }
                            var name = status.Libraries.FirstOrDefault(l => l.LibraryId == job.LibraryId)?.LibraryName ?? job.LibraryId;
                            Publish("Running", "正在自动复查：" + name + "，更新缺失封面和媒体信息的数量与明细。");
                            await scan.ConfigureAwait(false);
                            Complete(job);
                            _lastError = null;
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            var message = "自动复查未完成，队列已保留：" + ex.GetBaseException().Message;
                            Publish("Failed", message);
                            if (_lastError != message) _logger.ErrorException(message, ex);
                            _lastError = message;
                            await Task.Delay(_delay, token).ConfigureAwait(false);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        private void Complete(AutoRecheckJob finished, string message = null)
        {
            lock (_sync)
            {
                var job = _queue.Jobs.First(j => j.LibraryId == finished.LibraryId);
                if (job.Revision == (finished.ScanId == null ? finished.Revision : finished.ScanRevision)) _queue.Jobs.Remove(job);
                else { job.ScanId = null; job.ScanRevision = 0; }
                _queue.Message = message ?? "神医任务后的自动复查已完成，缺失数量和明细已更新。";
                _dirty = true; SaveLocked();
                Publish(_queue.Jobs.Count == 0 ? "Completed" : "Waiting", _queue.Message);
            }
        }

        private void Publish(string state, string message)
        { lock (_sync) _health.SetAutoRecheckStatus(state, message, _queue.Jobs.Count); }

        private void Signal() { try { _wake.Release(); } catch (SemaphoreFullException) { } }

        private bool LibraryExists(string libraryId)
        {
            var unknown = false;
            foreach (var vf in _library.GetVirtualFolders() ?? throw new IOException("媒体库列表暂未就绪。"))
            {
                var external = vf.ItemId ?? vf.Id;
                var item = long.TryParse(external, out var id) ? _library.GetItemById(id) :
                    Guid.TryParse(external, out var guid) ? _library.GetItemById(guid) : null;
                if (item is Folder folder && folder.InternalId.ToString() == libraryId) return true;
                if (item == null) unknown = true;
            }
            if (unknown) throw new IOException("媒体库暂不可读取，保留待复查范围：" + libraryId);
            return false;
        }

        private AutoRecheckQueue Load()
        {
            var existed = false;
            foreach (var path in new[] { _path, _path + ".bak" })
            {
                if (!File.Exists(path)) continue;
                existed = true;
                try
                {
                    var result = _json.DeserializeFromFile<AutoRecheckQueue>(path);
                    if (result?.SchemaVersion != 1 || result.Jobs == null || result.Jobs.Any(j =>
                        j == null || !long.TryParse(j.LibraryId, out var id) || id <= 0 || j.Revision <= 0) ||
                        result.Jobs.Select(j => j.LibraryId).Distinct().Count() != result.Jobs.Count)
                        throw new InvalidDataException("复查队列内容无效。");
                    return result;
                }
                catch (Exception ex) { _logger.ErrorException("Cannot read automatic recheck queue.", ex); }
            }
            if (existed) _loadError = "自动复查队列损坏，已保留原文件；可先手动复查并检查 Emby 日志。";
            return new AutoRecheckQueue();
        }

        private void SaveLocked()
        {
            if (!_dirty) return;
            var temp = _path + ".tmp";
            try
            {
                _json.SerializeToFile(_queue, temp);
                if (File.Exists(_path)) File.Replace(temp, _path, _path + ".bak", true); else File.Move(temp, _path);
                _dirty = false;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                if (_started) { _tasks.TaskExecuting -= OnExecuting; _tasks.TaskCompleted -= OnCompleted; }
                _shutdown.Cancel();
                _ = _worker.ContinueWith(t => { _wake.Dispose(); _shutdown.Dispose(); }, TaskScheduler.Default);
            }
        }
    }
}
