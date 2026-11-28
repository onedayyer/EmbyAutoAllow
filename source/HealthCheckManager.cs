using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;

namespace EmbyAutoAllow
{
    internal sealed class HealthCheckManager : IDisposable
    {
        internal const int PageSize = 500;
        private readonly ILibraryManager _libraryManager;
        private readonly IMediaSourceManager _mediaSourceManager;
        private readonly IJsonSerializer _serializer;
        private readonly ILogger _logger;
        private readonly string _statePath, _legacyPath, _dataPath;
        private readonly object _gate = new object();
        private readonly object _reportReadGate = new object();
        private readonly CancellationTokenSource _shutdown = new CancellationTokenSource();
        private CancellationTokenSource _scanCancellation;
        private Task _scanTask;
        private HealthCheckState _state;
        private bool _disposed;
        private bool _retiredReport;
        private string _autoState = "Idle", _autoMessage;
        private int _autoPending;
        private bool _userCancelled;

        internal HealthCheckManager(ILibraryManager libraryManager, IMediaSourceManager mediaSourceManager,
            IApplicationPaths paths, IJsonSerializer serializer, ILogger logger)
        {
            _libraryManager = libraryManager; _mediaSourceManager = mediaSourceManager;
            _serializer = serializer; _logger = logger;
            _legacyPath = Path.Combine(paths.PluginConfigurationsPath, "EmbyAutoAllow-health-check.json");
            _statePath = Path.Combine(paths.PluginConfigurationsPath, "EmbyAutoAllow-health-check-v2.json");
            _dataPath = Path.Combine(paths.PluginConfigurationsPath, "EmbyAutoAllow-health-data");
            Directory.CreateDirectory(_dataPath);
            _state = LoadState();
            if (_retiredReport) SaveStateLocked();
            if (_state.Status == "Running")
            {
                _state.Status = "Interrupted";
                _state.Message = "上次扫描被中断，可从已保存批次继续。";
                SaveStateLocked();
            }
            else if (!File.Exists(_statePath) && File.Exists(_legacyPath)) SaveStateLocked();
            CleanupUnreferencedFiles();
        }

        internal bool IsRunning { get { lock (_gate) return _scanTask != null && !_scanTask.IsCompleted; } }
        internal HealthCheckStatus GetStatus()
        {
            lock (_gate) return new HealthCheckStatus
            {
                AutomaticRecheck = _state.AutomaticRecheck,
                AutoRecheckState = _autoState, AutoRecheckMessage = _autoMessage, AutoRecheckPending = _autoPending,
                Status = _state.Status, TargetLibraryId = _state.TargetLibraryId, ScanId = _state.ScanId,
                StartedUtc = _state.StartedUtc, UpdatedUtc = _state.UpdatedUtc, CompletedUtc = _state.CompletedUtc,
                CurrentLibraryId = _state.CurrentLibraryId, CurrentLibraryName = _state.CurrentLibraryName,
                CurrentLibraryScanned = _state.CurrentLibraryScanned, CurrentLibraryTotal = _state.CurrentLibraryTotal,
                ScannedFiles = _state.ScannedFiles, TotalFiles = _state.TotalFiles, ProgressPercent = _state.ProgressPercent,
                Message = _state.Message, IssueCount = _state.Libraries.Sum(IssueCount),
                Libraries = _state.Libraries.Select(l => CloneSummary(l, false)).ToList()
            };
        }

        internal HealthIssuePage GetIssues(string libraryId, string filter, int startIndex, int limit)
        {
            lock (_reportReadGate)
            {
            HealthLibrarySummary[] libraries;
            lock (_gate) libraries = _state.Libraries.Where(l => string.IsNullOrEmpty(libraryId) || l.LibraryId == libraryId)
                .OrderBy(l => l.LibraryName).ThenBy(l => l.LibraryId).Select(l => CloneSummary(l)).ToArray();
            var kind = (filter ?? "").Trim().ToLowerInvariant();
            if (kind != "" && kind != "all" && kind != "image" && kind != "media" && kind != "both")
                throw new InvalidOperationException("仅支持封面和媒体信息检查，请更新插件页面。");
            var start = Math.Max(0, startIndex); var take = Math.Max(1, Math.Min(500, limit <= 0 ? 100 : limit));
            var total = libraries.Sum(l => kind == "image" ? l.MissingPrimaryImage : kind == "media" ? l.MissingVideoMediaInfo :
                kind == "both" ? l.MissingBoth : IssueCount(l));
            var result = new HealthIssuePage { TotalRecordCount = total, StartIndex = start, Limit = take, Items = new List<HealthIssueItem>() };
            var seen = 0;
            foreach (var library in libraries)
            for (var index = 0; index < library.ChunkCount; index++)
            {
                if (library.Chunks != null && index < library.Chunks.Count)
                {
                    var counts = library.Chunks[index];
                    var count = kind == "image" ? counts.Image : kind == "media" ? counts.Media : kind == "both" ? counts.Both : counts.All;
                    if (seen + count <= start) { seen += count; continue; }
                }
                foreach (var item in ReadChunk(library, index).Items)
                {
                    if (kind == "image" && !item.MissingPrimaryImage || kind == "media" && !item.MissingVideoMediaInfo ||
                        kind == "both" && !(item.MissingPrimaryImage && item.MissingVideoMediaInfo)) continue;
                    if (seen++ < start) continue;
                    // Enrich only the requested page, including reports created by older versions.
                    // Saved missing-state counts remain the snapshot from the last health scan.
                    try { HealthMediaIdentity.Fill(item, _libraryManager.GetItemById(item.ItemId)); }
                    catch (Exception ex) { _logger.Warn("Cannot read media identity for {0}: {1}", item.ItemId, ex.Message); }
                    result.Items.Add(item);
                    if (result.Items.Count == take) return result;
                }
            }
            return result;
            }
        }

        internal Task RunScheduledAsync(CancellationToken token, IProgress<double> progress) => BeginScan(false, null, token, progress);
        internal HealthCheckStatus StartBackground(bool resume, string libraryId = null)
        {
            var task = BeginScan(resume, libraryId, CancellationToken.None, null);
            _ = task.ContinueWith(t => _logger.ErrorException("Background health scan failed.", t.Exception.GetBaseException()),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return GetStatus();
        }
        internal HealthCheckStatus Cancel() { lock (_gate) { _userCancelled = true; _scanCancellation?.Cancel(); } return GetStatus(); }

        internal void SetAutoRecheckStatus(string state, string message, int pending)
        { lock (_gate) { _autoState = state; _autoMessage = message; _autoPending = pending; } }

        internal Task TryStartAutomaticRecheck(string libraryId, CancellationToken token)
        {
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(HealthCheckManager));
                if (IsRunning) return null;
                // Never replace a user's interrupted scan/checkpoint. Resume our own interrupted recheck only.
                var unfinished = new[] { "Interrupted", "Cancelled", "Failed" }.Contains(_state.Status);
                var resume = _state.AutomaticRecheck && _state.TargetLibraryId == libraryId && _state.Status == "Interrupted";
                if (unfinished && !resume) return null;
                return BeginScanCore(resume, libraryId, token, null, true);
            }
        }

        private Task BeginScan(bool resume, string libraryId, CancellationToken token, IProgress<double> progress)
            => BeginScanCore(resume, libraryId, token, progress, false);

        private Task BeginScanCore(bool resume, string libraryId, CancellationToken token, IProgress<double> progress, bool automatic)
        {
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(HealthCheckManager));
                if (_scanTask != null && !_scanTask.IsCompleted) throw new InvalidOperationException("媒体健康检查正在运行。");
                token.ThrowIfCancellationRequested();
                if (!string.IsNullOrEmpty(libraryId) && (!long.TryParse(libraryId, out var id) || id <= 0))
                    throw new InvalidOperationException("请选择有效的媒体库。");
                var canResume = resume && new[] { "Interrupted", "Cancelled", "Failed" }.Contains(_state.Status);
                if (resume && !canResume) throw new InvalidOperationException("没有可继续的扫描，请重新扫描。");
                var previous = _state;
                _state = new HealthCheckState
                {
                    ScanId = canResume ? previous.ScanId : Guid.NewGuid().ToString("N"), Status = "Running",
                    TargetLibraryId = canResume ? previous.TargetLibraryId : libraryId,
                    AutomaticRecheck = canResume ? previous.AutomaticRecheck : automatic,
                    StartedUtc = canResume ? previous.StartedUtc : DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow,
                    Libraries = canResume ? previous.Libraries.Select(l => CloneSummary(l)).ToList() :
                        string.IsNullOrEmpty(libraryId) ? new List<HealthLibrarySummary>() :
                        previous.Libraries.Where(l => l.LibraryId != libraryId).Select(l => CloneSummary(l)).ToList(),
                    Message = canResume ? "从已保存批次继续扫描。" : "正在建立扫描名单。"
                };
                try { RecomputeProgress(); SaveStateLocked(); } catch { _state = previous; throw; }
                _scanCancellation?.Dispose();
                _userCancelled = false;
                _scanCancellation = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
                var scanToken = _scanCancellation.Token;
                // Do not cancel Task.Run itself: ScanCore must persist even pre-start cancellation.
                _scanTask = Task.Run(() => ScanCore(scanToken, progress));
                return _scanTask;
            }
        }

        private void ScanCore(CancellationToken token, IProgress<double> progress)
        {
            try
            {
                var foundTarget = false;
                var scanLibraries = new List<HealthLibrarySummary>();
                foreach (var vf in _libraryManager.GetVirtualFolders())
                {
                    token.ThrowIfCancellationRequested();
                    var externalId = vf.ItemId ?? vf.Id;
                    var item = long.TryParse(externalId, out var id) ? _libraryManager.GetItemById(id) :
                        Guid.TryParse(externalId, out var guid) ? _libraryManager.GetItemById(guid) : null;
                    if (!(item is Folder folder)) continue;
                    var libraryId = folder.InternalId.ToString();
                    if (!string.IsNullOrEmpty(_state.TargetLibraryId) && _state.TargetLibraryId != libraryId) continue;
                    foundTarget = true;
                    HealthLibrarySummary summary;
                    lock (_gate) summary = _state.Libraries.FirstOrDefault(l => l.LibraryId == libraryId);
                    if (summary?.Completed == true) continue;
                    if (summary == null || !summary.HasSnapshot)
                    {
                        // Only one library's lightweight IDs; Video objects are loaded in pages.
                        var ids = _libraryManager.GetInternalItemIds(new InternalItemsQuery
                        { ParentIds = new[] { folder.InternalId }, Recursive = true, MediaTypes = new[] { "Video" } }) ?? Array.Empty<long>();
                        var next = new HealthLibrarySummary { LibraryId = libraryId, LibraryName = vf.Name ?? folder.Name,
                            RevisionId = Guid.NewGuid().ToString("N"), SnapshotCount = ids.Length, TotalFiles = ids.Length, HasSnapshot = true };
                        WriteIds(next, ids); ids = null;
                        lock (_gate)
                        {
                            _state.Libraries.RemoveAll(l => l.LibraryId == libraryId);
                            _state.Libraries.Add(next); summary = next; RecomputeProgress(); SaveStateLocked();
                        }
                    }
                    scanLibraries.Add(summary);
                }
                if (!foundTarget && !string.IsNullOrEmpty(_state.TargetLibraryId))
                    throw new InvalidOperationException("所选媒体库不存在或不可读取，请重新选择。");
                foreach (var library in scanLibraries) ScanLibrary(library, token, progress);
                lock (_gate)
                {
                    _state.Status = "Completed"; _state.CompletedUtc = DateTime.UtcNow;
                    _state.CurrentLibraryId = null; _state.CurrentLibraryName = null;
                    _state.CurrentLibraryScanned = 0; _state.CurrentLibraryTotal = 0;
                    RecomputeProgress(); _state.ProgressPercent = 100;
                    _state.Message = _state.AutomaticRecheck ? "神医任务后的自动复查完成，缺失数量和明细已更新。" :
                        "检查完成；神医 Pro 媒体信息提取任务结束后会自动复查已有报告的相关媒体库。"; SaveStateLocked();
                }
                CleanupUnreferencedFiles();
                progress?.Report(100);
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    var autoInterrupted = ex is OperationCanceledException && _state.AutomaticRecheck && !_userCancelled;
                    _state.Status = autoInterrupted ? "Interrupted" : ex is OperationCanceledException ? "Cancelled" : "Failed";
                    _state.Message = autoInterrupted ? "自动复查因服务关闭而中断，启动后从已保存批次继续。" :
                        ex is OperationCanceledException ? "扫描已停止，可从已保存批次继续。" : "扫描失败：" + ex.Message;
                    try { SaveStateLocked(); } catch (Exception saveEx) { _logger.ErrorException("Cannot persist health scan failure.", saveEx); }
                }
                if (!(ex is OperationCanceledException)) _logger.ErrorException("Media health scan failed.", ex);
                throw;
            }
        }

        private void ScanLibrary(HealthLibrarySummary library, CancellationToken token, IProgress<double> progress)
        {
            using (var file = new FileStream(IdsPath(library), FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new BinaryReader(file))
            {
                if (file.Length != (long)library.SnapshotCount * sizeof(long)) throw new InvalidDataException("扫描名单不完整，请重新扫描该媒体库。");
                file.Position = (long)library.NextIndex * sizeof(long);
                while (library.NextIndex < library.SnapshotCount)
                {
                    token.ThrowIfCancellationRequested();
                    var count = Math.Min(PageSize, library.SnapshotCount - library.NextIndex);
                    var ids = new long[count]; for (var i = 0; i < count; i++) ids[i] = reader.ReadInt64();
                    var videos = (_libraryManager.GetItemList(new InternalItemsQuery { ItemIds = ids, Limit = PageSize }) ?? Array.Empty<BaseItem>())
                        .OfType<Video>().ToDictionary(v => v.InternalId);
                    var next = CloneSummary(library); var issues = new List<HealthIssueItem>();
                    foreach (var id in ids)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!videos.TryGetValue(id, out var video) || string.IsNullOrWhiteSpace(video.Path)) { next.TotalFiles--; continue; }
                        var missingImage = video.GetImageInfo(ImageType.Primary, 0) == null;
                        var stream = _mediaSourceManager.GetMediaStreams(id)?.FirstOrDefault(s => s.Type == MediaStreamType.Video);
                        var missingMedia = stream == null || string.IsNullOrWhiteSpace(stream.Codec) ||
                            stream.Width.GetValueOrDefault() <= 0 || stream.Height.GetValueOrDefault() <= 0;
                        next.ScannedFiles++;
                        if (missingImage) next.MissingPrimaryImage++;
                        if (missingMedia) next.MissingVideoMediaInfo++;
                        if (missingImage && missingMedia) next.MissingBoth++;
                        if (missingImage || missingMedia)
                        {
                            var issue = new HealthIssueItem { ItemId = id, LibraryId = next.LibraryId,
                            LibraryName = next.LibraryName, Name = video.Name, Path = video.Path, ItemType = video.GetType().Name,
                            MissingPrimaryImage = missingImage, MissingVideoMediaInfo = missingMedia, VideoCodec = stream?.Codec,
                            Width = stream?.Width, Height = stream?.Height };
                            HealthMediaIdentity.Fill(issue, video);
                            issues.Add(issue);
                        }
                    }
                    next.NextIndex += count;
                    WriteJsonAtomic(new HealthIssueChunk { NextIndex = next.NextIndex, Items = issues }, ChunkPath(library, library.ChunkCount));
                    next.Chunks.Add(CountChunk(issues));
                    next.ChunkCount++; next.Completed = next.NextIndex == next.SnapshotCount; UpdatePercentages(next);
                    lock (_gate)
                    {
                        var index = _state.Libraries.IndexOf(library); _state.Libraries[index] = next;
                        _state.CurrentLibraryId = next.LibraryId; _state.CurrentLibraryName = next.LibraryName;
                        _state.CurrentLibraryScanned = next.NextIndex; _state.CurrentLibraryTotal = next.SnapshotCount;
                        RecomputeProgress(); _state.Message = "正在检查：" + next.LibraryName;
                        try { SaveStateLocked(); }
                        catch
                        {
                            _state.Libraries[index] = library;
                            _state.CurrentLibraryScanned = library.NextIndex;
                            _state.CurrentLibraryTotal = library.SnapshotCount;
                            RecomputeProgress(); throw;
                        }
                        library = next;
                    }
                    progress?.Report(_state.ProgressPercent);
                }
                if (!library.Completed)
                {
                    lock (_gate) { library.Completed = true; UpdatePercentages(library); RecomputeProgress(); SaveStateLocked(); }
                }
            }
        }

        private HealthCheckState LoadState()
        {
            var existed = false;
            foreach (var path in new[] { _statePath, _statePath + ".bak" })
            {
                if (!File.Exists(path)) continue;
                existed = true;
                try
                {
                    var state = _serializer.DeserializeFromFile<HealthCheckState>(path);
                    if (state?.SchemaVersion != 2 || state.Libraries == null) throw new InvalidDataException("健康报告版本无效。");
                    if (state.Libraries.Any(l => l.ReportVersion >= 3))
                    {
                        // Preserve expanded reports and their referenced shards for manual rollback.
                        File.Copy(path, _statePath + ".retired-v3-" + Guid.NewGuid().ToString("N"));
                        _retiredReport = true;
                        return new HealthCheckState { Message = "检查范围已调整为封面和媒体信息，请重新扫描；旧报告已保留。" };
                    }
                    state.Issues = new List<HealthIssueItem>(); return state;
                }
                catch (Exception ex) { _logger.ErrorException("Cannot load health scan manifest.", ex); }
            }
            if (existed) return new HealthCheckState { Status = "Failed", Message = "健康报告损坏，请重新扫描。" };
            foreach (var path in new[] { _legacyPath, _legacyPath + ".bak" })
            {
                if (!File.Exists(path)) continue;
                try
                {
                    var legacy = _serializer.DeserializeFromFile<HealthCheckState>(path);
                    if (legacy == null) continue;
                    legacy.Libraries = legacy.Libraries ?? new List<HealthLibrarySummary>();
                    legacy.Issues = legacy.Issues ?? new List<HealthIssueItem>();
                    foreach (var library in legacy.Libraries)
                    {
                        library.RevisionId = Guid.NewGuid().ToString("N"); library.ChunkCount = 0; library.HasSnapshot = false; library.Chunks = new List<HealthChunkIndex>();
                        var buffer = new List<HealthIssueItem>();
                        foreach (var issue in legacy.Issues.Where(i => i.LibraryId == library.LibraryId))
                        {
                            buffer.Add(issue);
                            if (buffer.Count == PageSize) { WriteJsonAtomic(new HealthIssueChunk { Items = buffer }, ChunkPath(library, library.ChunkCount++)); library.Chunks.Add(CountChunk(buffer)); buffer = new List<HealthIssueItem>(); }
                        }
                        if (buffer.Count > 0) { WriteJsonAtomic(new HealthIssueChunk { Items = buffer }, ChunkPath(library, library.ChunkCount++)); library.Chunks.Add(CountChunk(buffer)); }
                        library.SnapshotCount = library.Completed ? library.TotalFiles : 0;
                        library.NextIndex = library.Completed ? library.TotalFiles : 0;
                    }
                    legacy.Issues.Clear(); legacy.SchemaVersion = 2; return legacy;
                }
                catch (Exception ex) { _logger.ErrorException("Cannot import legacy health report.", ex); }
            }
            return new HealthCheckState();
        }

        private void CleanupUnreferencedFiles()
        {
            // Readers retain their snapshot for a request. Keep primary and backup manifests'
            // generations so either report can still be recovered after an interrupted write.
            lock (_reportReadGate)
            {
                var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                lock (_gate) foreach (var l in _state.Libraries) if (l.RevisionId != null) keep.Add(l.RevisionId);
                foreach (var retiredPath in Directory.EnumerateFiles(Path.GetDirectoryName(_statePath), Path.GetFileName(_statePath) + ".retired-v3-*"))
                {
                    try
                    {
                        var retired = _serializer.DeserializeFromFile<HealthCheckState>(retiredPath);
                        if (retired?.Libraries == null) return;
                        foreach (var l in retired.Libraries) if (l.RevisionId != null) keep.Add(l.RevisionId);
                    }
                    catch { return; } // Never delete shards when an archive cannot be read.
                }
                if (File.Exists(_statePath + ".bak"))
                {
                    try
                    {
                        var backup = _serializer.DeserializeFromFile<HealthCheckState>(_statePath + ".bak");
                        if (backup?.Libraries == null) return;
                        foreach (var l in backup.Libraries) if (l.RevisionId != null) keep.Add(l.RevisionId);
                    }
                    catch { return; }
                }
                foreach (var path in Directory.EnumerateFiles(_dataPath))
                {
                    var name = Path.GetFileName(path);
                    if (name.Length < 33 || !Guid.TryParseExact(name.Substring(0, 32), "N", out var id) ||
                        keep.Contains(id.ToString("N"))) continue;
                    try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        }

        private string Prefix(HealthLibrarySummary library)
        {
            if (!Guid.TryParseExact(library.RevisionId, "N", out var id)) throw new InvalidDataException("报告分片标识无效，请重新扫描。");
            return Path.Combine(_dataPath, id.ToString("N"));
        }
        private string IdsPath(HealthLibrarySummary library) => Prefix(library) + ".ids";
        private string ChunkPath(HealthLibrarySummary library, int chunk) => Prefix(library) + "-" + chunk.ToString("D8") + ".json";
        private HealthIssueChunk ReadChunk(HealthLibrarySummary library, int index)
        {
            var chunk = _serializer.DeserializeFromFile<HealthIssueChunk>(ChunkPath(library, index));
            if (chunk?.Items == null || chunk.Items.Count > PageSize) throw new InvalidDataException("健康明细分片损坏，请重新扫描该媒体库。");
            return chunk;
        }
        private void WriteIds(HealthLibrarySummary library, long[] ids)
        {
            var path = IdsPath(library); var temp = path + ".tmp";
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(file)) { foreach (var id in ids) writer.Write(id); writer.Flush(); file.Flush(true); }
            File.Move(temp, path);
        }
        private void SaveStateLocked() { _state.UpdatedUtc = DateTime.UtcNow; WriteJsonAtomic(_state, _statePath); }
        private void WriteJsonAtomic(object value, string path)
        {
            var temp = path + ".tmp";
            try
            {
                _serializer.SerializeToFile(value, temp);
                if (File.Exists(path)) File.Replace(temp, path, path + ".bak", true); else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        private void RecomputeProgress()
        {
            var included = _state.Libraries.Where(l => string.IsNullOrEmpty(_state.TargetLibraryId) || l.LibraryId == _state.TargetLibraryId).ToArray();
            _state.TotalFiles = included.Sum(l => l.SnapshotCount); _state.ScannedFiles = included.Sum(l => l.NextIndex);
            _state.ProgressPercent = Percent(_state.ScannedFiles, _state.TotalFiles);
        }
        private static HealthChunkIndex CountChunk(List<HealthIssueItem> items) => new HealthChunkIndex
        {
            All = items.Count, Image = items.Count(i => i.MissingPrimaryImage), Media = items.Count(i => i.MissingVideoMediaInfo),
            Both = items.Count(i => i.MissingPrimaryImage && i.MissingVideoMediaInfo)
        };
        private static int IssueCount(HealthLibrarySummary library) => library.MissingPrimaryImage + library.MissingVideoMediaInfo - library.MissingBoth;
        private static double Percent(int value, int total) => total <= 0 ? 0 : Math.Round(value * 100d / total, 2);
        private static void UpdatePercentages(HealthLibrarySummary l)
        { l.MissingPrimaryImagePercent = Percent(l.MissingPrimaryImage, l.TotalFiles); l.MissingVideoMediaInfoPercent = Percent(l.MissingVideoMediaInfo, l.TotalFiles); l.MissingBothPercent = Percent(l.MissingBoth, l.TotalFiles); }
        private static HealthLibrarySummary CloneSummary(HealthLibrarySummary l, bool includeIndex = true) => new HealthLibrarySummary
        {
            LibraryId = l.LibraryId, LibraryName = l.LibraryName, TotalFiles = l.TotalFiles, ScannedFiles = l.ScannedFiles,
            MissingPrimaryImage = l.MissingPrimaryImage, MissingVideoMediaInfo = l.MissingVideoMediaInfo, MissingBoth = l.MissingBoth,
            MissingPrimaryImagePercent = l.MissingPrimaryImagePercent, MissingVideoMediaInfoPercent = l.MissingVideoMediaInfoPercent,
            MissingBothPercent = l.MissingBothPercent, RevisionId = l.RevisionId, SnapshotCount = l.SnapshotCount, HasSnapshot = l.HasSnapshot,
            NextIndex = l.NextIndex, ChunkCount = l.ChunkCount, Chunks = includeIndex ? new List<HealthChunkIndex>(l.Chunks ?? new List<HealthChunkIndex>()) : new List<HealthChunkIndex>(), Completed = l.Completed
        };
        public void Dispose()
        {
            lock (_gate) { if (_disposed) return; _disposed = true; _shutdown.Cancel(); _scanCancellation?.Cancel(); }
            var task = _scanTask;
            if (task == null || task.IsCompleted) { _scanCancellation?.Dispose(); _shutdown.Dispose(); }
            else _ = task.ContinueWith(t => { _scanCancellation?.Dispose(); _shutdown.Dispose(); }, TaskScheduler.Default);
        }
    }
}
