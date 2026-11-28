using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;

namespace EmbyAutoAllow
{
    // Delegates work to Pro's native scheduled task. No independent extraction queue.
    internal sealed class NativeCompletionManager : IDisposable
    {
        private readonly IApplicationHost _host;
        private readonly ILibraryManager _library;
        private readonly ITaskManager _tasks;
        private readonly StrmAssistantBridge _bridge;
        private readonly SemaphoreSlim _modeGate;
        private readonly ILogger _logger;
        private readonly object _sync = new object();
        private string _state = "Idle", _message = "使用神医 Pro 当前设置运行原生补齐计划任务。";
        private string _notice;
        private string[] _ids = Array.Empty<string>(), _names = Array.Empty<string>();
        private bool _running, _disposed;
        private Task _execution;
        private readonly NativeScopeJournal _journal;
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();

        internal NativeCompletionManager(IApplicationHost host, ILibraryManager library, ITaskManager tasks,
            StrmAssistantBridge bridge, SemaphoreSlim modeGate, ILogger logger)
            : this(host, library, tasks, bridge, modeGate, logger, new NativeScopeJournal()) { }

        internal NativeCompletionManager(IApplicationHost host, ILibraryManager library, ITaskManager tasks,
            StrmAssistantBridge bridge, SemaphoreSlim modeGate, ILogger logger, NativeScopeJournal journal)
        {
            _host = host; _library = library; _tasks = tasks; _bridge = bridge; _modeGate = modeGate; _logger = logger;
            _journal = journal;
            if (_journal.Pending) { _state = "Recovering"; _message = "等待恢复上次补齐前的神医媒体库范围。"; }
        }

        private IScheduledTaskWorker FindTask()
        {
            var found = (_tasks.ScheduledTasks ?? Array.Empty<IScheduledTaskWorker>())
                .Where(w => w != null && StrmTaskCoordinator.IsStrmTask(w) &&
                    w.ScheduledTask?.GetType().FullName == "StrmAssistant.ScheduledTask.ExtractMediaInfoTask").ToArray();
            if (found.Length != 1) throw new InvalidOperationException("未找到唯一的神医媒体信息提取任务，请确认已安装神医 Pro 3.x。");
            return found[0];
        }

        internal NativeCompletionStatus GetStatus()
        {
            lock (_sync)
            {
                var active = StrmTaskCoordinator.GetRunningNames(_tasks);
                IScheduledTaskWorker worker = null;
                try { worker = FindTask(); } catch (InvalidOperationException) { }
                var nativeRunning = worker != null && worker.State != TaskState.Idle;
                return new NativeCompletionStatus
                {
                    State = _running ? _state : nativeRunning ? "Running" : _state,
                    Message = !_running && nativeRunning ? "神医媒体信息提取任务正在运行。" : _message,
                    Notice = _notice,
                    Running = _running || nativeRunning || _journal.Pending, Progress = nativeRunning ? worker.CurrentProgress : null,
                    LibraryIds = (string[])_ids.Clone(), LibraryNames = (string[])_names.Clone(), RunningTasks = active
                };
            }
        }

        // libraryIds is retained in the method signature for compatibility with an older web page.
        // It is deliberately ignored: manual completion must use Pro's current scope unchanged.
        internal NativeCompletionStatus Start(string libraryIds)
        {
            lock (_sync)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(NativeCompletionManager));
                if (_running) throw new InvalidOperationException("已经提交补齐任务，请勿重复启动。");
                if (_journal.Pending) throw new InvalidOperationException("正在恢复上次补齐前的神医媒体库范围，请稍后重试。" + _journal.LoadError);
                if (!_host.IsStartupComplete) throw new InvalidOperationException("Emby 正在启动，请稍后重试。");
                // This also excludes the live allow/refresh cycle and startup recovery.
                if (!_modeGate.Wait(0)) throw new InvalidOperationException("插件正在处理新入库视频或恢复模式，请稍后启动补齐。");
                var handedOff = false;
                try
                {
                    var busy = StrmTaskCoordinator.GetRunningNames(_tasks);
                    if (busy.Length > 0) throw new InvalidOperationException("神医任务正在运行：" + string.Join("、", busy) + "。请结束后再启动补齐。");
                    if (_library.IsScanRunning) throw new InvalidOperationException("Emby 正在扫描媒体库，请扫描结束后再启动补齐。");
                    var worker = FindTask();
                    var enabled = worker.ScheduledTask.GetType().GetProperty("IsEnabled");
                    if (enabled?.PropertyType == typeof(bool) && !(bool)enabled.GetValue(worker.ScheduledTask))
                        throw new InvalidOperationException("神医媒体信息提取任务当前不可用，请先检查神医授权和设置。");
                    _notice = !_bridge.ReadImageCaptureEnabled() ? "神医的视频截图开关已关闭，本次只运行媒体信息提取。" :
                        "神医将按当前截图和媒体库设置运行；本插件不会修改这些设置。";
                    // Recheck immediately before launching the native task. No Pro option is changed.
                    if (StrmTaskCoordinator.GetRunningNames(_tasks).Length > 0)
                        throw new InvalidOperationException("神医刚开始运行其他任务，请稍后重试。");
                    _ids = Array.Empty<string>();
                    _names = Array.Empty<string>();
                    _running = true; _state = "Starting";
                    _message = "正在启动神医原生补齐计划任务；神医媒体库范围保持不变。";
                    _execution = ExecuteAsync(worker);
                    handedOff = true;
                    _logger.Info("Starting native MediaInfo task without changing StrmAssistant LibraryScope.");
                }
                catch { throw; }
                finally { if (!handedOff) _modeGate.Release(); }
                return GetStatus();
            }
        }

        private async Task ExecuteAsync(IScheduledTaskWorker worker)
        {
            try
            {
                lock (_sync)
                {
                    if (_disposed) { _state = "Interrupted"; _message = "Emby 正在关闭，未启动神医任务。"; return; }
                    // A direct native launch can race a dashboard launch; do not cancel/requeue it.
                    if (worker.State != TaskState.Idle)
                        throw new InvalidOperationException("神医任务已从其他入口启动，未重复提交。");
                    _state = "Running";
                    _message = "神医正在执行原生补齐计划任务。截图和媒体库范围按神医现有设置执行。";
                }
                await _tasks.Execute(worker, new TaskOptions()).ConfigureAwait(false);
                lock (_sync)
                {
                    var result = worker.LastExecutionResult;
                    var outcome = result?.Status.ToString() ?? "Unknown";
                    _state = outcome == "Completed" ? "Completed" : outcome == "Cancelled" ? "Cancelled" : "Stopped";
                    _message = outcome == "Completed" ? "神医任务已结束；已扫描过的相关媒体库将自动复查并更新缺失数量，任务完成不代表所有视频都成功。" :
                        "神医任务已停止（" + outcome + "），请查看 Emby 计划任务和日志。";
                }
            }
            catch (Exception ex)
            {
                _logger.ErrorException("Native MediaInfo task launch/execution failed.", ex);
                lock (_sync) { _state = "Failed"; _message = "神医任务启动或执行失败：" + ex.GetBaseException().Message; }
            }
            finally
            {
                try
                {
                    // New completion runs never create a scope journal. A pending journal here can
                    // only come from an older plugin version and must still be restored safely.
                    if (_journal.Pending) await RestoreUntilReadyAsync(_lifetime.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                finally { lock (_sync) _running = false; _modeGate.Release(); }
            }
        }

        internal NativeCompletionStatus RejectStart(string message)
        {
            lock (_sync)
            {
                if (!_running && !_journal.Pending) { _state = "Failed"; _message = "未能启动补齐：" + message; }
                var status = GetStatus();
                status.Message = "未能启动补齐：" + message;
                return status;
            }
        }

        internal async Task RecoverAsync(CancellationToken token)
        {
            if (!_journal.Pending) return;
            await _modeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_journal.Record.RestoreBlockedMode || Plugin.Instance?.Configuration?.RecoveryNeeded == true)
                    await RestoreBlockedUntilReadyAsync(token).ConfigureAwait(false);
                await RestoreUntilReadyAsync(token).ConfigureAwait(false);
            }
            finally { _modeGate.Release(); }
        }

        private async Task RestoreBlockedUntilReadyAsync(CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (_host.IsStartupComplete && StrmTaskCoordinator.GetRunningNames(_tasks).Length == 0)
                    {
                        if (!_bridge.TrySetBlocked(out var detail)) throw new InvalidOperationException(detail);
                        Plugin.Instance.Configuration.RecoveryNeeded = false;
                        Plugin.Instance.SaveConfiguration();
                        _logger.Info("Temporary native arrival allow cycle restored CatchAllBlock.");
                        return;
                    }
                    lock (_sync) { _state = "Restoring"; _message = "等待神医任务空闲，再恢复默认阻止；未完成记录保留。"; }
                }
                catch (Exception ex)
                {
                    _logger.ErrorException("Native arrival mode restoration will retry.", ex);
                    lock (_sync) { _state = "Restoring"; _message = "恢复默认阻止失败，将重试：" + ex.GetBaseException().Message; }
                }
                await Task.Delay(2000, token).ConfigureAwait(false);
            }
        }

        private async Task RestoreUntilReadyAsync(CancellationToken token)
        {
            string outcome, message;
            lock (_sync) { outcome = _state; message = _message; }
            while (_journal.Pending)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (_journal.LoadError != null) throw new InvalidOperationException(_journal.LoadError);
                    if (!_host.IsStartupComplete || StrmTaskCoordinator.GetRunningNames(_tasks).Length > 0 || _library.IsScanRunning)
                    {
                        lock (_sync) { _state = "Restoring"; _message = "等待 Emby 和神医任务空闲，再恢复补齐前的媒体库范围。"; }
                    }
                    else
                    {
                        var record = _journal.Record;
                        var restored = _bridge.RestoreTaskLibraryScope(record.OriginalScope, record.TemporaryScope, !record.ApplyVerified);
                        _journal.Complete();
                        lock (_sync)
                        {
                            _state = outcome == "Recovering" || outcome == "Restoring" ? "Interrupted" : outcome;
                            _message = (outcome == "Recovering" || outcome == "Restoring" ? "上次补齐被中断。" : message + " ") +
                                (restored ? "已恢复补齐前的神医媒体库范围。" : "检测到神医媒体库范围已另行修改，保留你的最新选择。");
                        }
                        _logger.Info("Native task scope recovery completed. RestoredOriginal={0}", restored);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    _logger.ErrorException("Cannot restore native task library scope; recovery record retained.", ex);
                    lock (_sync) { _state = "Restoring"; _message = "恢复神医原媒体库范围失败，将自动重试：" + ex.GetBaseException().Message; }
                }
                await Task.Delay(5000, token).ConfigureAwait(false);
            }
        }

        // The native task belongs to Emby. Closing our plugin must not cancel it.
        public void Dispose() { lock (_sync) _disposed = true; _lifetime.Cancel(); }
    }
}
