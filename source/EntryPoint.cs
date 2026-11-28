using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Events;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;

namespace EmbyAutoAllow
{
    public sealed class EntryPoint : IServerEntryPoint
    {
        internal static EntryPoint Current { get; private set; }

        internal HealthCheckManager HealthCheck { get; }
        internal PosterRepairManager PosterRepair { get; }
        internal NativeCompletionManager Completion { get; private set; }
        internal AutoRestartManager AutomaticRestart { get; }
        private volatile bool _restartCommitted;
        private readonly NativeHealthRecheck _automaticHealth;

        internal string[] GetActiveTaskNames()
        {
            var names = new List<string>();
            if (HealthCheck.IsRunning) names.Add("媒体健康检查");
            if (PosterRepair?.IsRunning == true) names.Add("异常海报修复");
            if (_modeGate.CurrentCount == 0 || _ordinaryMode.Pending || Plugin.Instance?.Configuration?.RecoveryNeeded == true)
                names.Add("媒体封面助手模式切换或处理");
            if (_libraryManager.IsScanRunning) names.Add("媒体库扫描");
            if (HasActiveProviderRefreshes()) names.Add("图片或元数据刷新");
            var native = _bridge?.ReadNativeCatchup();
            if (native?.Supported == true && (native.Busy || native.QueuedIds.Length > 0))
                names.Add("神医原生媒体信息追更：队列 " + native.QueuedIds.Length + " 个" + (native.Busy ? "，正在处理" : "，等待神医批次调度"));
            return names.ToArray();
        }

        private readonly IApplicationHost _applicationHost;
        private readonly ILibraryManager _libraryManager;
        private readonly IProviderManager _providerManager;
        private readonly IHttpClient _httpClient;
        private readonly IServerConfigurationManager _configurationManager;
        private readonly IFileSystem _fileSystem;
        private readonly ILogger _logger;
        private readonly ITaskManager _taskManager;
        private readonly IMediaSourceManager _mediaSources;
        private readonly PersistentItemQueue _pendingItems;
        private readonly NativeScopeJournal _nativeScope;
        private readonly OrdinaryModeJournal _ordinaryMode;
        private readonly RuntimeTaskMonitor _runtimeTasks;
        private bool? _ordinaryAllowPolicy;
        private readonly string _catchupSession = Guid.NewGuid().ToString("N");
        private DateTime _nativeQuietSinceUtc = DateTime.MinValue;
        private readonly SemaphoreSlim _modeGate = new SemaphoreSlim(1, 1);
        private Task _startupTask = Task.CompletedTask;
        private readonly object _statusGate = new object();
        private string _processingState = "Idle", _processingMessage = "等待新入库视频。", _currentItemName, _lastFailure;
        private long? _currentItemId;
        private int _currentRetry;
        private int _restoredItems;
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        private readonly object _workerLock = new object();
        private readonly object _providerActivityLock = new object();

        private StrmAssistantBridge _bridge;
        private Task _workerTask;
        private DateTime _lastQueuedUtc = DateTime.MinValue;
        private DateTime _lastProviderActivityUtc = DateTime.MinValue;
        private int _activeProviderRefreshes;
        private bool _disposed;
        private DateTime _lastTaskReadWarningUtc = DateTime.MinValue;

        public EntryPoint(
            IApplicationHost applicationHost,
            ILibraryManager libraryManager,
            IProviderManager providerManager,
            IHttpClient httpClient,
            IServerConfigurationManager configurationManager,
            IFileSystem fileSystem,
            IMediaSourceManager mediaSourceManager,
            IApplicationPaths applicationPaths,
            IJsonSerializer jsonSerializer,
            ILogManager logManager,
            ITaskManager taskManager)
        {
            _taskManager = taskManager;
            _runtimeTasks = new RuntimeTaskMonitor(taskManager);
            _runtimeTasks.ReadScope = ReadScheduledTaskScope;
            _mediaSources = mediaSourceManager;
            _applicationHost = applicationHost;
            _libraryManager = libraryManager;
            _providerManager = providerManager;
            _httpClient = httpClient;
            _configurationManager = configurationManager;
            _fileSystem = fileSystem;
            _logger = logManager.GetLogger("EmbyAutoAllow");
            _pendingItems = new PersistentItemQueue(applicationPaths.PluginConfigurationsPath, jsonSerializer, _logger);
            _nativeScope = new NativeScopeJournal(applicationPaths.PluginConfigurationsPath, jsonSerializer);
            _ordinaryMode = new OrdinaryModeJournal(applicationPaths.PluginConfigurationsPath, jsonSerializer);
            AutomaticRestart = new AutoRestartManager(applicationPaths.PluginConfigurationsPath, jsonSerializer, _logger,
                () => Plugin.Instance.Configuration.AutoRestartAfterUpdate, ReadRestartReadiness,
                TryReserveRestart, () => _applicationHost.Restart());
            _restoredItems = _pendingItems.Count;
            HealthCheck = new HealthCheckManager(_libraryManager, mediaSourceManager,
                applicationPaths, jsonSerializer, _logger);
            PosterRepair = new PosterRepairManager(_libraryManager, applicationHost as MediaBrowser.Controller.IServerApplicationHost,
                applicationPaths, jsonSerializer, _logger, _modeGate,
                () => !_applicationHost.IsStartupComplete || _restartCommitted || _libraryManager.IsScanRunning ||
                    HealthCheck.IsRunning || HasRunningStrmTasks() || HasActiveProviderRefreshes() || IsNativeCatchupBusy());
            _automaticHealth = new NativeHealthRecheck(HealthCheck, _libraryManager, _applicationHost,
                _taskManager, applicationPaths, jsonSerializer, _logger, () => _bridge.ReadLibraryScope());
        }

        public void Run()
        {
            Current = this;
            _bridge = new StrmAssistantBridge(_applicationHost, _logger);
            Completion = new NativeCompletionManager(_applicationHost, _libraryManager, _taskManager, _bridge, _modeGate, _logger, _nativeScope);
            _runtimeTasks.Start();
            AutomaticRestart.Start();
            _automaticHealth.Start();
            _providerManager.RefreshStarted += OnAnyRefreshStarted;
            _providerManager.RefreshCompleted += OnAnyRefreshCompleted;
            _startupTask = RecoverBlockedModeAsync(_cancellation.Token);
            _libraryManager.ItemAdded += OnItemAdded;
            _libraryManager.ItemRemoved += OnItemRemoved;
            _logger.Info("Loaded {0} unfinished new-item queue record(s) from disk. QueueError={1}", _restoredItems, _pendingItems.LastError ?? "none");
            if (!_pendingItems.IsEmpty || _ordinaryMode.Pending || Plugin.Instance.Configuration.RecoveryNeeded) EnsureWorkerRunning();
            _logger.Info("Started. Waiting for new items in configured libraries.");
        }

        private void OnAnyRefreshStarted(object sender, GenericEventArgs<RefreshProgressInfo> eventArgs)
        {
            lock (_providerActivityLock)
            {
                _activeProviderRefreshes++;
                _lastProviderActivityUtc = DateTime.UtcNow;
            }
        }

        private void OnAnyRefreshCompleted(object sender, GenericEventArgs<RefreshProgressInfo> eventArgs)
        {
            lock (_providerActivityLock)
            {
                if (_activeProviderRefreshes > 0)
                {
                    _activeProviderRefreshes--;
                }

                _lastProviderActivityUtc = DateTime.UtcNow;
            }
        }

        private async Task RecoverBlockedModeAsync(CancellationToken cancellationToken)
        {
            if (Completion != null) await Completion.RecoverAsync(cancellationToken).ConfigureAwait(false);
            await WaitForServerStartupAsync(cancellationToken).ConfigureAwait(false);
            await _modeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                SetProcessingStatus("Recovering", "正在恢复神医全阻止模式。");
                for (var attempt = 1; attempt <= 12 && !cancellationToken.IsCancellationRequested; attempt++)
                {
                    try
                    {
                        await WaitForStrmIdleAsync(cancellationToken).ConfigureAwait(false);
                        if (_bridge.TrySetBlocked(out var detail))
                        {
                            _ordinaryMode.Write(false);
                            if (Plugin.Instance.Configuration.RecoveryNeeded)
                            {
                                Plugin.Instance.Configuration.RecoveryNeeded = false;
                                Plugin.Instance.SaveConfiguration();
                            }

                            _logger.Info("Startup safety check: CatchAllBlock is active. {0}", detail);
                            SetProcessingStatus("Idle", "启动恢复完成，等待新入库视频。");
                            return;
                        }

                        _logger.Warn("Startup safety check attempt {0}/12 did not find a writable StrmAssistant Pro settings store: {1}",
                            attempt, detail);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        _logger.ErrorException("Startup safety check failed.", ex);
                    }

                    await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                }
                SetFailure("启动时未能恢复神医全阻止模式，请检查神医 Pro 独占模式设置和日志。");
                SetProcessingStatus("RecoveryFailed", "启动恢复失败；待处理项目会在模式可写后重试。");
            }
            finally { _modeGate.Release(); }
        }

        private void OnItemAdded(object sender, ItemChangeEventArgs eventArgs)
        {
            try
            {
                var configuration = Plugin.Instance.Configuration;
                if (!(eventArgs.Item is Video))
                {
                    return;
                }

                if (!configuration.Enabled) return;
                // Every new video is durable; library selection only controls exclusive mode.
                if (!_pendingItems.Add(eventArgs.Item.InternalId, eventArgs.Item.Name)) return;
                UpdateArrivalDetails(_pendingItems.Find(eventArgs.Item.InternalId), eventArgs.Item);
                _lastQueuedUtc = DateTime.UtcNow;
                _logger.Info("Queued new item: {0} ({1})", eventArgs.Item.Name, eventArgs.Item.Path);
                EnsureWorkerRunning();
            }
            catch (Exception ex)
            {
                _logger.ErrorException("Failed while handling ItemAdded.", ex);
            }
        }

        private void OnItemRemoved(object sender, ItemChangeEventArgs eventArgs)
        {
            // An explicit removal event is stronger evidence than a temporarily null lookup.
            // Remove only the captured token; a later ItemAdded event gets its own token.
            try
            {
                var id = eventArgs?.Item?.InternalId;
                if (!id.HasValue) return;
                var queued = _pendingItems.Find(id.Value);
                if (queued != null) _pendingItems.Complete(queued);
            }
            catch (Exception ex) { _logger.ErrorException("Cannot record explicit queued item removal.", ex); }
        }

        private enum QueueDisposition { Ready, Deferred, Discard }

        private QueueDisposition GetQueueDisposition(BaseItem item, PluginConfiguration configuration)
        {
            if (!configuration.Enabled) return QueueDisposition.Deferred;
            if (item == null) return QueueDisposition.Deferred;
            if (!(item is Video)) return QueueDisposition.Discard;
            var folders = _libraryManager.GetCollectionFolders(item)?.ToArray();
            if (folders == null || folders.Length == 0) return QueueDisposition.Deferred;
            return QueueDisposition.Ready;
        }

        private BaseItem ReadQueuedItem(long itemId, out QueueDisposition disposition)
        {
            try
            {
                var item = _libraryManager.GetItemById(itemId);
                disposition = GetQueueDisposition(item, Plugin.Instance.Configuration);
                return item;
            }
            catch (Exception ex)
            { throw new UnavailableItemException("暂时无法查询视频或媒体库归属：" + ex.Message); }
        }

        private async Task WaitForServerStartupAsync(CancellationToken cancellationToken)
        {
            var lastLog = DateTime.MinValue;
            while (_applicationHost != null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { if (_applicationHost.IsStartupComplete) return; }
                catch (Exception ex)
                {
                    if (DateTime.UtcNow - lastLog >= TimeSpan.FromSeconds(30))
                        _logger.Warn("Cannot read server startup state yet: {0}", ex.Message);
                }
                SetProcessingStatus("WaitingStartup", "等待 Emby 启动完成，未完成的新视频队列已保留。");
                if (DateTime.UtcNow - lastLog >= TimeSpan.FromSeconds(30))
                {
                    _logger.Info("Waiting for Emby startup before recovering {0} queued item(s).", _pendingItems.Count);
                    lastLog = DateTime.UtcNow;
                }
                await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
            }
        }

        private bool IsInTargetLibrary(BaseItem item, PluginConfiguration configuration)
        {
            if (item == null) return false;
            var folders = _libraryManager.GetCollectionFolders(item) ?? Array.Empty<CollectionFolder>();
            return MatchesLibrarySelection(configuration,
                folders.Select(folder => folder.InternalId.ToString()), folders.Select(folder => folder.Name));
        }

        internal static bool MatchesLibrarySelection(PluginConfiguration configuration,
            IEnumerable<string> collectionIds, IEnumerable<string> collectionNames)
        {
            var targetIds = ParseLibraryIds(configuration.TargetLibraryIds);
            if (targetIds.Count > 0) return collectionIds.Any(id => targetIds.Contains(id));
            // Retain name-based selection for configurations created before stable IDs.
            var targetNames = ParseLibraryNames(configuration.TargetLibraryNames);
            return collectionNames.Any(name => targetNames.Contains(name));
        }

        private static HashSet<string> ParseLibraryIds(string value)
        {
            return new HashSet<string>(
                (value ?? string.Empty)
                    .Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(id => id.Trim())
                    .Where(id => id.Length > 0),
                StringComparer.OrdinalIgnoreCase);
        }

        private static HashSet<string> ParseLibraryNames(string value)
        {
            return new HashSet<string>(
                (value ?? string.Empty)
                    .Split(new[] { ',', '，', ';', '；', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(name => name.Trim())
                    .Where(name => name.Length > 0),
                StringComparer.OrdinalIgnoreCase);
        }

        private void EnsureWorkerRunning()
        {
            if (_restartCommitted) return; // Arrival records are already durable; resume after restart.
            lock (_workerLock)
            {
                if (_workerTask == null || _workerTask.IsCompleted)
                {
                    _workerTask = ProcessQueueAsync(_cancellation.Token);
                    _ = _workerTask.ContinueWith(
                        completedTask =>
                        {
                            if (completedTask.IsFaulted)
                            {
                                _logger.ErrorException(
                                    "Queue worker stopped unexpectedly.",
                                    completedTask.Exception?.GetBaseException() ?? completedTask.Exception);
                            }

                            // An ItemAdded event can land in the tiny interval between the worker's
                            // final empty check and task completion. Start a successor so that item
                            // can never remain stranded in the queue.
                            if (!_cancellation.IsCancellationRequested && (!_pendingItems.IsEmpty || _ordinaryMode.Pending || Plugin.Instance.Configuration.RecoveryNeeded))
                            {
                                EnsureWorkerRunning();
                            }
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
        }

        private async Task ProcessQueueAsync(CancellationToken cancellationToken)
        {
            try
            {
                await _startupTask.ConfigureAwait(false);
                while (!cancellationToken.IsCancellationRequested && (!_pendingItems.IsEmpty || _ordinaryMode.Pending || Plugin.Instance.Configuration.RecoveryNeeded))
                {
                    if (_ordinaryMode.Pending || Plugin.Instance.Configuration.RecoveryNeeded)
                    {
                        await _modeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                        try { await WaitForStrmIdleAsync(cancellationToken).ConfigureAwait(false); RestoreBlockedMode(); }
                        finally { _modeGate.Release(); }
                        if (_ordinaryMode.Pending || Plugin.Instance.Configuration.RecoveryNeeded) await Task.Delay(5000, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    if (!Plugin.Instance.Configuration.Enabled)
                    {
                        SetProcessingStatus("Paused", "自动处理已关闭，未完成项目保留；重新启用后继续。");
                        await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    if (!_pendingItems.TryRecover())
                    {
                        SetProcessingStatus("QueueError", _pendingItems.LastError);
                        await Task.Delay(5000, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    await WaitForReadyItemAsync(cancellationToken).ConfigureAwait(false);
                    ReconcileCatchupArrivals();
                    if (_pendingItems.IsEmpty || !HasReadyPendingItems()) continue;
                    await WaitForQuietPeriodAsync(Plugin.Instance.Configuration, cancellationToken).ConfigureAwait(false);
                    if (!Plugin.Instance.Configuration.Enabled) continue;
                    await WaitForProviderIdleAsync(cancellationToken).ConfigureAwait(false);
                    if (!Plugin.Instance.Configuration.Enabled) continue;
                    await ProcessOrdinaryArrivalsAsync(cancellationToken).ConfigureAwait(false);
                }
                SetProcessingStatus("Idle", "当前没有待处理的新入库视频。");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                SetFailure("自动处理异常，未完成项目已保留：" + ex.Message);
                _logger.ErrorException("Automatic worker failed.", ex);
                // Avoid a fault/restart spin; unfinished durable work is retried by the successor.
                try { await Task.Delay(5000, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }

        private bool RestoreBlockedMode()
        {
            if (_bridge == null) return false;
            SetProcessingStatus("Restoring", "正在恢复神医全阻止模式。");
            if (!_bridge.TrySetBlocked(out var detail)) { SetFailure("恢复全阻止失败，将在后续周期或下次启动重试：" + detail); return false; }
            _ordinaryMode.Write(false);
            Plugin.Instance.Configuration.RecoveryNeeded = false;
            Plugin.Instance.SaveConfiguration();
            _logger.Info("CatchAllBlock restored. {0}", detail);
            return true;
        }

        private sealed class DeferredProcessingException : Exception { }
        private sealed class UnavailableItemException : Exception
        { internal UnavailableItemException(string message) : base(message) { } }
        private sealed class DiscardedItemException : Exception { }

        private async Task WaitForActiveCycleDrainAsync(CancellationToken cancellationToken)
        {
            var requiredIdle = TimeSpan.FromSeconds(3);
            var idleSinceUtc = DateTime.MinValue;
            var lastWaitLogUtc = DateTime.MinValue;

            while (!cancellationToken.IsCancellationRequested)
            {
                int activeRefreshes;
                lock (_providerActivityLock)
                {
                    activeRefreshes = _activeProviderRefreshes;
                }

                if (!Plugin.Instance.Configuration.Enabled || HasRunningStrmTasks()) return;
                var hasPendingItems = HasReadyPendingItems();
                var scanRunning = _libraryManager.IsScanRunning;
                if (hasPendingItems && !scanRunning && activeRefreshes == 0)
                {
                    return;
                }

                var now = DateTime.UtcNow;
                if (!hasPendingItems && !scanRunning && activeRefreshes == 0)
                {
                    if (idleSinceUtc == DateTime.MinValue)
                    {
                        idleSinceUtc = now;
                    }

                    if (now - idleSinceUtc >= requiredIdle)
                    {
                        return;
                    }
                }
                else
                {
                    idleSinceUtc = DateTime.MinValue;
                    if (lastWaitLogUtc == DateTime.MinValue || now - lastWaitLogUtc >= TimeSpan.FromSeconds(30))
                    {
                        _logger.Info(
                            "Keeping CatchAllAllow active: PendingItems={0}, ScanRunning={1}, ActiveProviderRefreshes={2}.",
                            _pendingItems.Count,
                            scanRunning,
                            activeRefreshes);
                        lastWaitLogUtc = now;
                    }
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task WaitForProviderIdleAsync(CancellationToken cancellationToken)
        {
            var requiredIdle = TimeSpan.FromSeconds(3);
            var idleSinceUtc = DateTime.MinValue;
            var lastWaitLogUtc = DateTime.MinValue;

            while (!cancellationToken.IsCancellationRequested)
            {
                if (!Plugin.Instance.Configuration.Enabled) return;
                int activeRefreshes;
                DateTime lastActivityUtc;
                lock (_providerActivityLock)
                {
                    activeRefreshes = _activeProviderRefreshes;
                    lastActivityUtc = _lastProviderActivityUtc;
                }

                var now = DateTime.UtcNow;
                if (activeRefreshes == 0 && !HasRunningStrmTasks() && !IsNativeCatchupBusy())
                {
                    if (idleSinceUtc == DateTime.MinValue) idleSinceUtc = now;
                    else if (lastActivityUtc > idleSinceUtc) idleSinceUtc = lastActivityUtc;

                    if (now - idleSinceUtc >= requiredIdle)
                    {
                        _logger.Info(
                            "ProviderManager has been idle for {0:F0}s; preparing ordinary refresh or mode recovery.",
                            requiredIdle.TotalSeconds);
                        return;
                    }
                }
                else
                {
                    idleSinceUtc = DateTime.MinValue;
                    if (lastWaitLogUtc == DateTime.MinValue || now - lastWaitLogUtc >= TimeSpan.FromSeconds(30))
                    {
                        SetProcessingStatus("Waiting", "等待元数据刷新或神医任务空闲。");
                        _logger.Info(
                            "Waiting for {0} active ProviderManager refresh operation(s) before enabling CatchAllAllow.",
                            activeRefreshes);
                        lastWaitLogUtc = now;
                    }
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            }
        }

        private bool HasRunningStrmTasks()
        {
            try { return StrmTaskCoordinator.GetRunningNames(_taskManager).Length > 0; }
            catch (Exception ex)
            {
                if (DateTime.UtcNow - _lastTaskReadWarningUtc >= TimeSpan.FromSeconds(30))
                {
                    _lastTaskReadWarningUtc = DateTime.UtcNow;
                    _logger.Warn("Unable to read scheduled tasks; media processing will wait: {0}", ex.Message);
                }
                return true;
            }
        }

        private async Task WaitForStrmIdleAsync(CancellationToken cancellationToken)
        {
            var lastLog = DateTime.MinValue;
            while (HasRunningStrmTasks())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (DateTime.UtcNow - lastLog >= TimeSpan.FromSeconds(30))
                {
                    SetProcessingStatus("WaitingStrm", "等待神医计划任务结束后再切换模式。");
                    _logger.Info("Waiting for StrmAssistant scheduled tasks before changing exclusive mode.");
                    lastLog = DateTime.UtcNow;
                }
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
        }

        private bool HasActiveProviderRefreshes()
        {
            lock (_providerActivityLock)
            {
                return _activeProviderRefreshes > 0;
            }
        }

        private async Task WaitForQuietPeriodAsync(PluginConfiguration configuration, CancellationToken cancellationToken)
        {
            var debounce = TimeSpan.FromSeconds(Clamp(configuration.DebounceSeconds, 5, 600));
            var idle = TimeSpan.FromSeconds(Clamp(configuration.ScanIdleSeconds, 5, 600));
            var maximumWait = TimeSpan.FromSeconds(Math.Max(120, debounce.TotalSeconds + idle.TotalSeconds));

            while (!cancellationToken.IsCancellationRequested)
            {
                if (!Plugin.Instance.Configuration.Enabled) return;
                var now = DateTime.UtcNow;
                var oldestReady = _pendingItems.Snapshot().Where(i => i.NotBeforeUtc <= now)
                    .Select(i => i.NotBeforeUtc).DefaultIfEmpty(now).Min();
                var age = now - oldestReady;
                if (!_libraryManager.IsScanRunning && age >= maximumWait) return;
                var debounceRemaining = debounce - (DateTime.UtcNow - _lastQueuedUtc);
                SetProcessingStatus("WaitingScan", _libraryManager.IsScanRunning ? "等待 Emby 媒体库扫描结束，扫描进行中暂不切换放行。" :
                    "等待入库稳定：合并窗口剩余 " + Math.Max(0, (int)Math.Ceiling(debounceRemaining.TotalSeconds)) +
                    " 秒，扫描稳定窗口 " + (int)idle.TotalSeconds + " 秒；持续入库时，已有项目最多再等 " +
                    Math.Max(0, (int)Math.Ceiling((maximumWait - age).TotalSeconds)) + " 秒后尝试处理。");
                if (debounceRemaining > TimeSpan.Zero)
                {
                    await Task.Delay(Min(debounceRemaining, TimeSpan.FromSeconds(5)), cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                if (_libraryManager.IsScanRunning)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // Poll while waiting so disabling does not leave this sleep blocking the queue.
                var stableSince = DateTime.UtcNow;
                while (DateTime.UtcNow - stableSince < idle && Plugin.Instance.Configuration.Enabled && !_libraryManager.IsScanRunning)
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                if (!Plugin.Instance.Configuration.Enabled) return;
                if (!_libraryManager.IsScanRunning && (DateTime.UtcNow - _lastQueuedUtc >= debounce ||
                    DateTime.UtcNow - oldestReady >= maximumWait))
                {
                    return;
                }
            }
        }

        private async Task WaitForReadyItemAsync(CancellationToken cancellationToken)
        {
            var lastWaitLogUtc = DateTime.MinValue;
            while (!cancellationToken.IsCancellationRequested && !_pendingItems.IsEmpty)
            {
                if (!Plugin.Instance.Configuration.Enabled) return;
                if (HasReadyPendingItems())
                {
                    return;
                }

                var now = DateTime.UtcNow;
                var nextRetryUtc = _pendingItems.Snapshot()
                    .Select(entry => entry.NotBeforeUtc)
                    .DefaultIfEmpty(now)
                    .Min();
                if (lastWaitLogUtc == DateTime.MinValue || now - lastWaitLogUtc >= TimeSpan.FromSeconds(30))
                {
                    SetProcessingStatus("WaitingRetry", "等待下次重试，还剩约 " +
                        Math.Max(0, (int)Math.Ceiling((nextRetryUtc - now).TotalSeconds)) +
                        " 秒；具体缺失项和重试时间见各媒体库，期间保持全阻止。");
                    _logger.Info(
                        "Delayed cover retry is waiting in CatchAllBlock mode; next attempt in {0:F0}s.",
                        Math.Max(0, (nextRetryUtc - now).TotalSeconds));
                    lastWaitLogUtc = now;
                }

                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
        }

        private bool HasReadyPendingItems() => _pendingItems.HasReady;

        private bool IsNativeCatchupBusy()
        {
            var state = _bridge?.ReadNativeCatchup();
            if (state?.Supported == true) return state.Busy || state.QueuedIds.Length > 0;
            return _pendingItems != null && _pendingItems.AllRecords().Any(i =>
                (i.NativeSubmittedUtc.HasValue || i.NativeSubmissionAttempted) && !i.NativeAttemptFinished);
        }

        private List<PendingMediaItem> TakeBatch(int maximum)
        {
            var result = new List<PendingMediaItem>();
            if (!Plugin.Instance.Configuration.Enabled) return result;
            var leased = _pendingItems.Take(maximum);
            var handedOff = false;
            try
            {
                foreach (var queued in leased)
                {
                    // Task-time arrivals are handled by native extraction under CatchAllBlock,
                    // never by the ordinary global allow/refresh cycle.
                    if (queued.ArrivedDuringNativeTask) continue;
                    QueueDisposition disposition;
                    try
                    {
                        var item = _libraryManager.GetItemById(queued.ItemId);
                        disposition = GetQueueDisposition(item, Plugin.Instance.Configuration);
                        if (disposition == QueueDisposition.Ready && HasRequiredArrivalData(item))
                        {
                            _pendingItems.Complete(queued);
                            _logger.Info("Queued selected arrival already completed by native processing; no allow switch needed: Id={0}", queued.ItemId);
                            continue;
                        }
                    }
                    catch (Exception ex)
                    {
                        DeferUnavailableItem(queued, "暂时无法查询视频或媒体库归属：" + ex.Message);
                        continue;
                    }
                    if (disposition == QueueDisposition.Deferred)
                        DeferUnavailableItem(queued, "视频或媒体库归属暂未可读，保留队列稍后复查。");
                    else if (disposition == QueueDisposition.Discard)
                    {
                        _pendingItems.Complete(queued);
                        _logger.Info("Queued item has confirmed incompatible type or an explicitly unselected library: {0}", queued.ItemId);
                    }
                    else result.Add(queued);
                }
                handedOff = true;
                return result;
            }
            finally
            {
                // A lookup failure must never strand an entire leased batch. Only entries
                // successfully returned to the worker remain leased after this method exits.
                _pendingItems.Release(handedOff ? leased.Except(result) : leased);
            }
        }

        private void DeferUnavailableItem(PendingMediaItem queued, string reason)
        {
            _pendingItems.Defer(queued, DateTime.UtcNow.AddSeconds(30), reason);
            SetProcessingStatus("WaitingLibrary", reason);
            _logger.Warn("Preserving queued item for another library lookup in 30s (not a refresh failure): Id={0}, Name={1}. {2}",
                queued.ItemId, queued.Name, reason);
        }

        private bool HasRequiredArrivalData(BaseItem item)
        {
            if (!(item is Video)) return false;
            var stream = _mediaSources?.GetMediaStreams(item.InternalId)?.FirstOrDefault(s => s.Type == MediaStreamType.Video);
            return stream != null && !string.IsNullOrWhiteSpace(stream.Codec) && stream.Width.GetValueOrDefault() > 0 &&
                stream.Height.GetValueOrDefault() > 0 && (!Plugin.Instance.Configuration.RefreshImages ||
                item.GetImageInfo(ImageType.Primary, 0) != null);
        }

        private void UpdateArrivalDetails(PendingMediaItem queued, BaseItem item)
        {
            if (queued == null) return;
            string libraryId = null, libraryName = null;
            bool? image = null, media = null;
            try
            {
                var folder = item == null ? null : _libraryManager.GetCollectionFolders(item)?.FirstOrDefault();
                libraryId = folder?.InternalId.ToString(); libraryName = folder?.Name;
                if (item is Video) image = item.GetImageInfo(ImageType.Primary, 0) == null;
                if (item is Video && _mediaSources != null)
                {
                    var stream = _mediaSources.GetMediaStreams(item.InternalId)?.FirstOrDefault(s => s.Type == MediaStreamType.Video);
                    media = stream == null || string.IsNullOrWhiteSpace(stream.Codec) || stream.Width.GetValueOrDefault() <= 0 || stream.Height.GetValueOrDefault() <= 0;
                }
            }
            catch (Exception ex) { _logger.Warn("Pending arrival details not yet readable for {0}: {1}", queued.ItemId, ex.Message); }
            _pendingItems.UpdateDetails(queued, libraryId, libraryName, image, media);
        }

        private void ReconcileCatchupArrivals()
        {
            if (!Plugin.Instance.Configuration.Enabled) return;
            var native = _bridge?.ReadNativeCatchup();
            if (native?.Supported == true && native.WorkerRunning && !native.Busy && native.QueuedIds.Length == 0)
            { if (_nativeQuietSinceUtc == DateTime.MinValue) _nativeQuietSinceUtc = DateTime.UtcNow; }
            else _nativeQuietSinceUtc = DateTime.MinValue;
            foreach (var queued in _pendingItems.Snapshot().Where(i => i.NotBeforeUtc <= DateTime.UtcNow))
            {
                try
                {
                    var item = ReadQueuedItem(queued.ItemId, out var disposition);
                    if (disposition != QueueDisposition.Ready) continue;
                    UpdateArrivalDetails(queued, item);
                    if (HasRequiredArrivalData(item)) { _pendingItems.Complete(queued); continue; }
                    if (queued.DelayedRetryNumber > 0)
                    { _pendingItems.StopRetry(queued, "已有一次处理或投递失败记录，不再自动重复；请处理原因后手动重试。"); continue; }
                    if (queued.NativeAttemptFinished)
                    { _pendingItems.NativeFinished(queued); continue; }
                    if (queued.NativeSubmissionAttempted && !queued.NativeSubmittedUtc.HasValue)
                    {
                        if (native?.Supported == true && native.QueuedIds.Contains(queued.ItemId))
                            _pendingItems.NativeSubmitted(queued, _catchupSession);
                        else _pendingItems.StopRetry(queued, "已尝试投递神医追更一次，但回执未完成；转入失败，不自动重复投递。");
                        continue;
                    }
                    if (native?.Supported == true && queued.NativeSubmittedUtc.HasValue)
                    {
                        if (!native.WorkerRunning && !native.Busy && native.QueuedIds.Length == 0)
                        { _pendingItems.StopRetry(queued, "神医追更已提交一次，但处理线程已停止或重启后队列已丢失；记录转为失败，不自动重复投递。"); continue; }
                        if (native.Busy || native.QueuedIds.Contains(queued.ItemId) || DateTime.UtcNow - queued.NativeSubmittedUtc.Value < TimeSpan.FromSeconds(30) ||
                            _nativeQuietSinceUtc == DateTime.MinValue || DateTime.UtcNow - _nativeQuietSinceUtc < TimeSpan.FromSeconds(3))
                        { _pendingItems.Defer(queued, DateTime.UtcNow.AddSeconds(5), "已主动提交神医追更，正在核对原生队列和实际提取结果。"); continue; }
                        _pendingItems.NativeFinished(queued); continue;
                    }
                    if (NeedsSelectedImageRefresh(queued, item)) continue;
                    if (IsInTargetLibrary(item, Plugin.Instance.Configuration) && queued.ImageRefreshAttempted &&
                        Plugin.Instance.Configuration.RefreshImages && queued.MissingPrimaryImage == true)
                    { _pendingItems.StopRetry(queued, "图片已尝试刷新一次仍缺失，不再重复放行；处理原因后可手动重试。"); continue; }
                    if (_ordinaryMode.Pending || Plugin.Instance.Configuration.RecoveryNeeded ||
                        _ordinaryAllowPolicy.HasValue || HasPendingSelectedArrivals())
                    { _pendingItems.Defer(queued, DateTime.UtcNow.AddSeconds(5), "等待勾选媒体库处理完并恢复独占阻止，再清空神医范围并提交追更。"); continue; }
                    if (native?.Supported != true) throw new InvalidOperationException(native?.Error ?? "无法读取神医原生追更接口。");
                    if (_restartCommitted || _nativeScope.Pending || HasRunningStrmTasks() || _libraryManager.IsScanRunning || HasActiveProviderRefreshes() || native.Busy)
                    { _pendingItems.Defer(queued, DateTime.UtcNow.AddSeconds(5), "等待现有任务结束后，主动投递神医追更。"); continue; }
                    if (!_modeGate.Wait(0)) continue;
                    try
                    {
                        if (!Plugin.Instance.Configuration.Enabled || _restartCommitted ||
                            _ordinaryMode.Pending || Plugin.Instance.Configuration.RecoveryNeeded ||
                            _ordinaryAllowPolicy.HasValue || _nativeScope.Pending || HasPendingSelectedArrivals() ||
                            NeedsSelectedImageRefresh(queued, item)) continue;
                        if (!_pendingItems.TryRecover()) throw new InvalidOperationException(_pendingItems.LastError);
                        if (!_bridge.TrySetBlocked(out var detail)) throw new InvalidOperationException(detail);
                        _bridge.EnsureCatchupLibraryScope();
                        _pendingItems.RecordNativeAttempt(queued);
                        var added = _bridge.NativeCatchup.Submit(item);
                        _nativeQuietSinceUtc = DateTime.MinValue;
                        _pendingItems.NativeSubmitted(queued, _catchupSession);
                        _logger.Info("Native catchup {0}: Id={1}, Library={2}", added ? "enqueued" : "already queued", queued.ItemId, queued.LibraryName);
                    }
                    finally { _modeGate.Release(); }
                }
                catch (Exception ex)
                {
                    var reason = "媒体库“" + (queued.LibraryName ?? "待确认") + "”视频“" + queued.Name + "”未能运行神医追更：" + ex.GetBaseException().Message;
                    SetFailure(reason);
                    _pendingItems.StopRetry(queued, reason);
                }
            }
        }

        private bool HasPendingSelectedArrivals()
        {
            foreach (var queued in _pendingItems.Snapshot())
            {
                try
                {
                    var item = ReadQueuedItem(queued.ItemId, out var disposition);
                    if (disposition == QueueDisposition.Deferred) return true; // unknown owner: do not cross phases
                    if (disposition == QueueDisposition.Ready && NeedsSelectedImageRefresh(queued, item)) return true;
                }
                catch { return true; }
            }
            return false;
        }

        private bool NeedsSelectedImageRefresh(PendingMediaItem queued, BaseItem item)
            => !queued.ImageRefreshAttempted && !queued.NativeSubmittedUtc.HasValue &&
                Plugin.Instance.Configuration.RefreshImages && item is Video &&
                item.GetImageInfo(ImageType.Primary, 0) == null &&
                IsInTargetLibrary(item, Plugin.Instance.Configuration);

        private async Task ProcessOrdinaryArrivalsAsync(CancellationToken token)
        {
            ReconcileCatchupArrivals();
            await _modeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!Plugin.Instance.Configuration.Enabled || _nativeScope.Pending ||
                    HasRunningStrmTasks() || _libraryManager.IsScanRunning || HasActiveProviderRefreshes() || IsNativeCatchupBusy()) return;
                var batch = new List<PendingMediaItem>();
                foreach (var queued in _pendingItems.Snapshot().Where(i => i.NotBeforeUtc <= DateTime.UtcNow)
                    .Take(Clamp(Plugin.Instance.Configuration.MaxBatchSize, 1, 5000)))
                {
                    token.ThrowIfCancellationRequested();
                    var item = ReadQueuedItem(queued.ItemId, out var disposition);
                    UpdateArrivalDetails(queued, item);
                    if (disposition != QueueDisposition.Ready)
                    { DeferUnavailableItem(queued, "视频或媒体库归属暂未就绪，记录已保留。"); continue; }
                    if (HasRequiredArrivalData(item)) { _pendingItems.Complete(queued); continue; }
                    // Current selection is the only authority to allow. Legacy fallback
                    // receipts, native completion and manual retries never grant permission.
                    if (!NeedsSelectedImageRefresh(queued, item)) continue;
                    batch.Add(queued);
                }
                if (batch.Count == 0 || !Plugin.Instance.Configuration.Enabled || HasRunningStrmTasks()) return;
                _ordinaryAllowPolicy = true;
                {
                    // Durable before changing the global switch; never touches God LibraryScope.
                    _ordinaryMode.Write(true);
                    Plugin.Instance.Configuration.RecoveryNeeded = true;
                    Plugin.Instance.SaveConfiguration();
                    if (!Plugin.Instance.Configuration.Enabled || HasRunningStrmTasks() || IsNativeCatchupBusy() ||
                        batch.Any(q => !IsInTargetLibrary(_libraryManager.GetItemById(q.ItemId), Plugin.Instance.Configuration))) return;
                    if (!_bridge.TrySetAllowed(out var detail))
                    {
                        foreach (var queued in batch) _pendingItems.StopRetry(queued, "图片阶段临时放行失败，不再自动重复：" + detail);
                        throw new InvalidOperationException("临时放行失败：" + detail);
                    }
                }
                foreach (var queued in batch)
                {
                    token.ThrowIfCancellationRequested();
                    if (!Plugin.Instance.Configuration.Enabled || HasRunningStrmTasks() || _libraryManager.IsScanRunning) break;
                    SetProcessingStatus("Refreshing", "勾选媒体库临时放行，刷新元数据和图片以截图作为封面；不主动探测媒体信息，媒体信息稍后统一走神医追更。", queued);
                    try
                    {
                        await RefreshItemAsync(queued, Plugin.Instance.Configuration, token).ConfigureAwait(false);
                        var item = _libraryManager.GetItemById(queued.ItemId);
                        UpdateArrivalDetails(queued, item);
                        if (HasRequiredArrivalData(item)) _pendingItems.Complete(queued);
                        else if (queued.MissingPrimaryImage == false)
                            _pendingItems.Defer(queued, DateTime.UtcNow, "图片已刷新；等待恢复阻止并清空神医范围后，追更提取媒体信息。");
                        else _pendingItems.StopRetry(queued, "图片只尝试一次仍缺失；记录转为失败，不再重复放行。");
                    }
                    catch (DeferredProcessingException) { break; }
                    catch (UnavailableItemException ex) { DeferUnavailableItem(queued, ex.Message); }
                    catch (DiscardedItemException) { _pendingItems.Complete(queued); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        SetFailure("视频“" + queued.Name + "”图片刷新失败，记录已保留：" + ex.GetBaseException().Message);
                        _pendingItems.StopRetry(queued, "图片刷新失败：" + ex.GetBaseException().Message);
                    }
                }
            }
            finally
            {
                try
                {
                    if (_ordinaryMode.Pending)
                    {
                        if (!token.IsCancellationRequested)
                        {
                            await WaitForStrmIdleAsync(token).ConfigureAwait(false);
                            await WaitForProviderIdleAsync(token).ConfigureAwait(false);
                            RestoreBlockedMode();
                        }
                        else if (!HasRunningStrmTasks()) RestoreBlockedMode();
                    }
                }
                finally
                {
                    _ordinaryAllowPolicy = null;
                    lock (_statusGate) { _currentItemId = null; _currentItemName = null; }
                    _modeGate.Release();
                }
            }
        }

        private void ScheduleDelayedRetry(PendingMediaItem queuedItem)
        {
            _pendingItems.StopRetry(queuedItem, "视频已尝试一次，不再自动重复；请处理原因后手动重试。");
        }

        private async Task<bool> RefreshItemAsync(
            PendingMediaItem queuedItem,
            PluginConfiguration configuration,
            CancellationToken cancellationToken)
        {
            if (!Plugin.Instance.Configuration.Enabled) throw new DeferredProcessingException();
            var item = ReadQueuedItem(queuedItem.ItemId, out var disposition);
            if (disposition == QueueDisposition.Deferred)
                throw new UnavailableItemException("刷新前视频或媒体库归属暂未可读，保留队列。");
            if (disposition == QueueDisposition.Discard) throw new DiscardedItemException();
            await RequestRefreshAndWaitAsync(item, configuration, cancellationToken).ConfigureAwait(false);
            var refreshed = _libraryManager.GetItemById(item.InternalId);
            UpdateArrivalDetails(queuedItem, refreshed);
            var image = refreshed?.GetImageInfo(ImageType.Primary, 0) != null;
            _logger.Info("Ordinary refresh completed and awaited: Id={0}, PrimaryImage={1}, RequiredData={2}",
                item.InternalId, image, HasRequiredArrivalData(refreshed));
            return image;
        }

        private static string DescribeRemainingArrivalData(PendingMediaItem item)
        {
            var missing = new List<string>();
            if (item.MissingPrimaryImage == true) missing.Add("封面");
            if (item.MissingMediaInfo == true) missing.Add("有效视频流信息（编码、宽高）");
            return "已临时放行刷新图片，完成后仍缺：" +
                (missing.Count == 0 ? "数据待确认" : string.Join("、", missing)) +
                "；记录保留，请检查视频访问、探测或截图失败原因后手动重试。";
        }

        private async Task RequestRefreshAndWaitAsync(
            BaseItem item,
            PluginConfiguration configuration,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Plugin.Instance.Configuration.Enabled || HasRunningStrmTasks()) throw new DeferredProcessingException();
            ReadQueuedItem(item.InternalId, out var disposition);
            if (disposition == QueueDisposition.Deferred)
                throw new UnavailableItemException("请求前视频或媒体库归属暂未可读，保留队列。");
            if (disposition == QueueDisposition.Discard) throw new DiscardedItemException();
            // Recheck at the last possible moment: deselecting a library while a
            // batch runs must prevent its remaining queued videos from refreshing.
            if (_ordinaryAllowPolicy != true || !IsInTargetLibrary(item, Plugin.Instance.Configuration))
                throw new DeferredProcessingException();
            configuration = Plugin.Instance.Configuration;
            if (!configuration.RefreshImages || item.GetImageInfo(ImageType.Primary, 0) != null ||
                _pendingItems.Find(item.InternalId)?.ImageRefreshAttempted == true) throw new DeferredProcessingException();
            var options = new MetadataRefreshOptions(_fileSystem)
            {
                EnableRemoteContentProbe = false,
                MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                ImageRefreshMode = configuration.RefreshImages ? MetadataRefreshMode.FullRefresh : MetadataRefreshMode.ValidationOnly,
                ReplaceAllMetadata = false,
                ReplaceAllImages = false,
                EnableThumbnailImageExtraction = false,
                EnableSubtitleDownloading = false,
                ForceSave = true,
                IsAutomated = false
            };
            if (!Plugin.Instance.Configuration.Enabled || HasRunningStrmTasks()) throw new DeferredProcessingException();
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                deadline.CancelAfter(TimeSpan.FromMinutes(20));
                _logger.Info("Refreshing queued metadata and images for cover (remote media probe disabled): Id={0}, Allow={1}, Images={2}",
                    item.InternalId, _ordinaryAllowPolicy, configuration.RefreshImages);
                if (!IsInTargetLibrary(item, Plugin.Instance.Configuration)) throw new DeferredProcessingException();
                var queued = _pendingItems.Find(item.InternalId);
                if (queued == null) throw new DiscardedItemException();
                _pendingItems.RecordAttempt(queued, true);
                if (!_pendingItems.TryRecover()) throw new InvalidOperationException(_pendingItems.LastError);
                // Await the actual provider task. Never restore block while a timed-out task still runs.
                try { await _providerManager.RefreshFullItem(item, options, deadline.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
                { throw new TimeoutException("图片刷新超过 20 分钟，已请求取消并等待刷新退出，记录保留。"); }
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        private static int Clamp(int value, int minimum, int maximum)
        {
            return Math.Max(minimum, Math.Min(maximum, value));
        }

        private static TimeSpan Min(TimeSpan left, TimeSpan right)
        {
            return left <= right ? left : right;
        }

        private void SetProcessingStatus(string state, string message, PendingMediaItem item = null)
        {
            lock (_statusGate) { _processingState = state; _processingMessage = message; _currentItemId = item?.ItemId; _currentItemName = item?.Name; _currentRetry = item?.DelayedRetryNumber ?? 0; }
        }

        private void SetFailure(string message) { lock (_statusGate) _lastFailure = message; }

        private RuntimeLibraryScope ReadScheduledTaskScope(IScheduledTaskWorker worker)
        {
            if (worker?.ScheduledTask?.GetType().FullName != "StrmAssistant.ScheduledTask.ExtractMediaInfoTask")
                return new RuntimeLibraryScope { Description = "此任务未通过 Emby 接口提供媒体库范围。" };
            var raw = _bridge.ReadLibraryScope();
            var folders = _libraryManager.GetVirtualFolders()?.ToArray()
                ?? throw new InvalidOperationException("媒体库列表尚未就绪。");
            if (string.IsNullOrWhiteSpace(raw))
                return new RuntimeLibraryScope { Names = folders.Select(f => f.Name ?? f.ItemId ?? f.Id).Distinct().ToArray(),
                    Description = "神医配置范围为全部媒体库，具体筛选仍由神医任务决定。" };
            var ids = raw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(i => i.Trim()).Distinct().ToArray();
            var names = new List<string>(); var unresolved = new List<string>();
            foreach (var id in ids)
            {
                var matches = folders.Where(f => f.ItemId == id || f.Id == id).ToArray();
                if (matches.Length == 0) unresolved.Add(id);
                else names.AddRange(matches.Select(f => f.Name ?? id));
            }
            return new RuntimeLibraryScope { Names = names.Distinct().ToArray(), Description = unresolved.Count > 0
                ? "还有无法识别的范围标识：" + string.Join("、", unresolved) + "；不能据此认定为全部媒体库。"
                : "神医媒体信息任务的媒体库范围；多库范围不代表此刻正在处理的具体媒体库。" };
        }

        private RestartReadiness ReadRestartReadiness(bool ownsLocks)
        {
            try
            {
                var update = Plugin.Instance.Updater.GetStatus();
                var runtime = _runtimeTasks.Read();
                var active = runtime.Tasks.Select(t => t.Name).ToList();
                if (!_applicationHost.IsStartupComplete || _applicationHost.IsShuttingDown)
                    return new RestartReadiness { Reason = "Emby 正在启动或关闭。" };
                if (!runtime.StatusKnown || !update.TaskStatusKnown || !string.IsNullOrEmpty(_pendingItems.LastError))
                    return new RestartReadiness { Reason = string.Join("；", runtime.Errors) + _pendingItems.LastError };
                if (_libraryManager.IsScanRunning) active.Add("媒体库扫描");
                if (HasActiveProviderRefreshes()) active.Add("图片或元数据刷新");
                if (HealthCheck.IsRunning) active.Add("媒体缺失检查");
                if (PosterRepair.IsRunning) active.Add("异常海报修复");
                if (IsNativeCatchupBusy()) active.Add("神医原生媒体信息追更队列或提取正在运行");
                var health = HealthCheck.GetStatus();
                if (health.AutoRecheckPending > 0) active.Add("神医任务后的缺失复查等待 " + health.AutoRecheckPending + " 个媒体库");
                if (_nativeScope.Pending || _ordinaryMode.Pending || Plugin.Instance.Configuration.RecoveryNeeded)
                    active.Add("独占模式或神医媒体库范围恢复");
                if (!ownsLocks && _modeGate.CurrentCount == 0) active.Add("新入库处理或范围恢复");
                if (!ownsLocks && Plugin.Instance.Updater.IsBusy) active.Add("插件更新检查或安装");
                return new RestartReadiness { Known = true, UpdatePending = update.RestartRequired,
                    Version = update.InstalledVersion, CanRestart = _applicationHost.CanSelfRestart,
                    Reason = string.Join("、", active.Distinct()) };
            }
            catch (Exception ex) { return new RestartReadiness { Reason = ex.GetBaseException().Message }; }
        }

        private IDisposable TryReserveRestart()
        {
            var update = Plugin.Instance.Updater.TryReserveRestart();
            if (update == null) return null;
            if (!_modeGate.Wait(0)) { update.Dispose(); return null; }
            _restartCommitted = true;
            return new RestartLease(() => {
                _restartCommitted = false; _modeGate.Release(); update.Dispose();
                if (!_disposed && !_pendingItems.IsEmpty) EnsureWorkerRunning();
            });
        }

        internal void EnsureNotRestarting()
        { if (_restartCommitted) throw new InvalidOperationException("Emby 重启请求已提交，请等待服务恢复后再启动任务。"); }

        private RuntimeTaskStatus ReadRuntimeStatus()
        {
            var result = _runtimeTasks.Read();
            var errors = result.Errors.ToList();
            try
            {
                var active = GetActiveTaskNames().ToList();
                if (Plugin.Instance?.Updater?.IsBusy == true) active.Add("插件更新检查或安装");
                if (HealthCheck.IsRunning)
                {
                    var health = HealthCheck.GetStatus();
                    active.Add("缺失检查：" + (health.CurrentLibraryName ?? "媒体库待确认") + "，" + health.ScannedFiles + "/" + health.TotalFiles + " 项");
                }
                lock (_statusGate) if (_currentItemId.HasValue)
                    active.Add("当前图片刷新视频：" + (_currentItemName ?? _currentItemId.ToString()) +
                        "；所属媒体库：" + (_pendingItems.Find(_currentItemId.Value)?.LibraryName ?? "暂未确认"));
                result.Activities = active.Distinct().ToArray();
                result.RefreshPolicy = _ordinaryAllowPolicy.HasValue
                    ? (_ordinaryAllowPolicy.Value ? "临时放行 · 刷新元数据/封面（媒体信息走神医追更）" : "保持阻止 · 神医追更")
                    : _ordinaryMode.Pending ? "等待恢复独占阻止" : "未执行新入库模式切换";
                if (!_applicationHost.IsStartupComplete) errors.Add("Emby 正在启动，任务状态可能尚未完整。");
            }
            catch (Exception ex) { errors.Add("后台活动状态读取失败：" + ex.GetBaseException().Message); }
            result.Errors = errors.ToArray(); result.StatusKnown = errors.Count == 0;
            return result;
        }

        internal ProcessingStatus RetryStoppedLibrary(string libraryId)
        {
            if (_restartCommitted) throw new InvalidOperationException("Emby 即将重启，请稍后手动重试。");
            if (!Plugin.Instance.Configuration.Enabled) throw new InvalidOperationException("请先启用插件处理，再手动重试。");
            _pendingItems.RetryStopped(libraryId);
            EnsureWorkerRunning();
            return GetProcessingStatus();
        }

        internal ProcessingStatus GetProcessingStatus()
        {
            var items = _pendingItems.AllRecords();
            var runtime = ReadRuntimeStatus();
            var autoRestart = AutomaticRestart.GetStatus();
            string[] names;
            try { names = StrmTaskCoordinator.GetRunningNames(_taskManager); }
            catch { names = new[] { "暂时无法读取计划任务状态" }; }
            lock (_statusGate) return new ProcessingStatus
            {
                Enabled = Plugin.Instance.Configuration.Enabled, State = _processingState, Runtime = runtime,
                AutoRestart = autoRestart,
                Message = !string.IsNullOrEmpty(_pendingItems.LastError) ? _pendingItems.LastError :
                    !Plugin.Instance.Configuration.Enabled ? "自动处理已关闭，未完成项目保留。" :
                    items.Length > 0 && items.All(i => i.AutoRetryStopped) ? "自动处理已结束，未补齐项目已停止自动重试；处理原因后可按媒体库手动重试。" : _processingMessage,
                PendingCount = items.Count(i => !i.AutoRetryStopped), StoppedCount = items.Count(i => i.AutoRetryStopped),
                DelayedCount = items.Count(i => !i.AutoRetryStopped && i.NotBeforeUtc > DateTime.UtcNow),
                DeferredCount = items.Count(i => !i.AutoRetryStopped && i.NotBeforeUtc <= DateTime.UtcNow && !string.IsNullOrEmpty(i.DeferredReason)),
                DeferredMessage = items.FirstOrDefault(i => !i.AutoRetryStopped && !string.IsNullOrEmpty(i.DeferredReason))?.DeferredReason,
                RestoredCount = _restoredItems, CurrentItemId = _currentItemId, CurrentItemName = _currentItemName,
                RetryNumber = _currentRetry, LastFailure = _lastFailure, QueueError = _pendingItems.LastError,
                RecoveryNotice = _pendingItems.RecoveryNotice, RunningStrmTasks = names,
                RecoveryNeeded = _ordinaryMode.Pending || Plugin.Instance.Configuration.RecoveryNeeded,
                Failures = items.Where(i => i.AutoRetryStopped).OrderBy(i => i.LibraryName).ThenBy(i => i.Name)
                    .Take(500).Select(i => new FailedMediaStatus { ItemId = i.ItemId, LibraryId = i.LibraryId,
                        LibraryName = i.LibraryName, Name = i.Name, Reason = i.DeferredReason }).ToArray(),
                Libraries = items.GroupBy(i => i.LibraryId ?? "").Select(group => new PendingLibraryStatus
                {
                    LibraryId = group.Key, LibraryName = group.First().LibraryName ?? "媒体库待确认",
                    PendingCount = group.Count(i => !i.AutoRetryStopped), StoppedCount = group.Count(i => i.AutoRetryStopped),
                    MissingPrimaryImage = group.Count(i => i.MissingPrimaryImage == true),
                    MissingMediaInfo = group.Count(i => i.MissingMediaInfo == true),
                    UnverifiedCount = group.Count(i => i.MissingPrimaryImage == null || i.MissingMediaInfo == null),
                    TaskTimeCount = group.Count(i => i.ArrivedDuringNativeTask),
                    ReadyCount = group.Count(i => !i.AutoRetryStopped && i.NotBeforeUtc <= DateTime.UtcNow),
                    RetryCount = group.Count(i => !i.AutoRetryStopped && i.NotBeforeUtc > DateTime.UtcNow),
                    NextRetryUtc = group.Where(i => !i.AutoRetryStopped && i.NotBeforeUtc > DateTime.UtcNow).Select(i => (DateTime?)i.NotBeforeUtc).Min(),
                    LastAttemptUtc = group.Max(i => i.LastAttemptUtc),
                    LastAttemptAllowed = group.OrderByDescending(i => i.LastAttemptUtc).First().LastAttemptAllowed,
                    CatchupWaitUntilUtc = group.Where(i => i.CatchupWaitUntilUtc > DateTime.UtcNow).Select(i => i.CatchupWaitUntilUtc).Min(),
                    NativeSubmittedCount = group.Count(i => i.NativeSubmittedUtc.HasValue && !i.NativeAttemptFinished),
                    NativeSubmittedUtc = group.Max(i => i.NativeSubmittedUtc),
                    WaitingReason = group.All(i => i.AutoRetryStopped) ? group.First().DeferredReason :
                        !Plugin.Instance.Configuration.Enabled ? "处理已暂停，队列保留" :
                        !string.IsNullOrEmpty(group.Key) && !MatchesLibrarySelection(Plugin.Instance.Configuration,
                            new[] { group.Key }, new[] { group.First().LibraryName }) ?
                                (group.Any(i => i.NativeSubmittedUtc.HasValue && !i.NativeAttemptFinished) ? "未勾选：已主动提交神医原生追更；" :
                                group.Any(i => i.NativeAttemptFinished) ? "未勾选：追更后仍缺失，保持阻止，不放行；" : "未勾选：保持阻止，准备主动运行神医追更；") +
                                (group.FirstOrDefault(i => !string.IsNullOrEmpty(i.DeferredReason))?.DeferredReason ?? "等待阻止模式下的神医追更") :
                        names.Length > 0 ? "等待神医任务结束" : _nativeScope.Pending ? "等待恢复神医原范围" :
                        group.FirstOrDefault(i => !string.IsNullOrEmpty(i.DeferredReason))?.DeferredReason ?? "等待处理或核对结果"
                }).OrderByDescending(l => l.PendingCount).ThenBy(l => l.LibraryName).ToArray()
            };
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            AutomaticRestart.Dispose();
            _runtimeTasks.Dispose();
            if (ReferenceEquals(Current, this))
            {
                Current = null;
            }

            _libraryManager.ItemAdded -= OnItemAdded;
            _libraryManager.ItemRemoved -= OnItemRemoved;
            _providerManager.RefreshStarted -= OnAnyRefreshStarted;
            _providerManager.RefreshCompleted -= OnAnyRefreshCompleted;
            Completion?.Dispose();
            _automaticHealth.Dispose();
            _cancellation.Cancel();
            HealthCheck.Dispose();
            PosterRepair.Dispose();

            if (_modeGate.Wait(0))
            {
                try { if (_bridge != null && !HasRunningStrmTasks()) RestoreBlockedMode(); }
                catch (Exception ex) { _logger.ErrorException("Failed to restore CatchAllBlock during shutdown.", ex); }
                finally { _modeGate.Release(); }
            }
            _ = Task.WhenAll(_startupTask, _workerTask ?? Task.CompletedTask).ContinueWith(t =>
            {
                if (t.IsFaulted) _logger.ErrorException("Shutdown worker ended with an error.", t.Exception.GetBaseException());
                _cancellation.Dispose();
            }, TaskScheduler.Default);
        }
    }
}
