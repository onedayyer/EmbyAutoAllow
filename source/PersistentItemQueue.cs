using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;

namespace EmbyAutoAllow
{
    public sealed class PendingMediaItem
    {
        public long ItemId { get; set; }
        public string Name { get; set; }
        public string Token { get; set; }
        public int DelayedRetryNumber { get; set; }
        public DateTime NotBeforeUtc { get; set; }
        public string DeferredReason { get; set; }
        public bool ArrivedDuringNativeTask { get; set; }
        public string LibraryId { get; set; }
        public string LibraryName { get; set; }
        public bool? MissingPrimaryImage { get; set; }
        public bool? MissingMediaInfo { get; set; }
        public bool RequiresAllowFallback { get; set; }
        public DateTime? LastAttemptUtc { get; set; }
        public bool? LastAttemptAllowed { get; set; }
        public DateTime? CatchupWaitUntilUtc { get; set; }
        public DateTime? NativeSubmittedUtc { get; set; }
        public string NativeSession { get; set; }
        public bool NativeAttemptFinished { get; set; }
        public bool AutoRetryStopped { get; set; }
        public bool ImageRefreshAttempted { get; set; }
        public bool NativeSubmissionAttempted { get; set; }
    }

    public sealed class QueueJournalRecord
    {
        public string Action { get; set; }
        public long ItemId { get; set; }
        public PendingMediaItem Item { get; set; }
    }

    // The journal includes leased work until completion. A crash therefore replays unfinished
    // requests at least once; Emby's refresh API cannot provide exactly-once delivery.
    internal sealed class PersistentItemQueue
    {
        private readonly object _gate = new object();
        private readonly Dictionary<long, PendingMediaItem> _items = new Dictionary<long, PendingMediaItem>();
        private readonly HashSet<long> _leased = new HashSet<long>();
        private readonly string _path;
        private readonly IJsonSerializer _json;
        private readonly ILogger _logger;
        private int _records;
        private bool _dirty, _loadFailed;
        internal string LastError { get; private set; }
        internal string RecoveryNotice { get; private set; }

        internal PersistentItemQueue(string directory, IJsonSerializer json, ILogger logger)
        {
            _path = Path.Combine(directory, "EmbyAutoAllow-pending.jsonl"); _json = json; _logger = logger;
            try
            {
                Directory.CreateDirectory(directory);
                if (!File.Exists(_path)) return;
                using (var reader = new StreamReader(_path, Encoding.UTF8))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        try
                        {
                            var record = _json.DeserializeFromString<QueueJournalRecord>(line);
                            if (record == null || record.ItemId <= 0 ||
                                (record.Action != "remove" && (record.Action != "put" || record.Item == null ||
                                record.Item.ItemId != record.ItemId || string.IsNullOrEmpty(record.Item.Token))))
                                throw new InvalidDataException("队列记录无效。");
                            if (record.Action == "remove") _items.Remove(record.ItemId);
                            else _items[record.ItemId] = record.Item;
                            _records++;
                        }
                        catch when (reader.EndOfStream)
                        {
                            File.Copy(_path, _path + ".damaged", true);
                            _dirty = true;
                            RecoveryNotice = "上次退出留下不完整的队列末尾记录，已保留原文件并恢复完整记录。";
                        }
                    }
                }
                // Older releases repeatedly retried a completed allow fallback with no new data.
                foreach (var item in _items.Values.Where(i => !i.AutoRetryStopped && i.LastAttemptAllowed == true &&
                    (i.DeferredReason ?? "").StartsWith("已临时放行并请求远程探测", StringComparison.Ordinal)))
                { item.AutoRetryStopped = true; item.DeferredReason = "已停止自动重试：" + item.DeferredReason.Replace("记录保留，15 分钟后重试。", "记录保留，请处理原因后手动重试。"); }
                // Old fallback permissions are not authority. Preserve every record,
                // but route it through today's library selection after recovery.
                foreach (var item in _items.Values.Where(i => i.RequiresAllowFallback))
                {
                    item.RequiresAllowFallback = false;
                    if (!item.AutoRetryStopped)
                    {
                        item.NotBeforeUtc = DateTime.UtcNow;
                        item.DeferredReason = "旧放行兜底已取消，按当前勾选处理；未勾选媒体库保持独占阻止。";
                    }
                }
                foreach (var item in _items.Values.Where(i => !i.NativeSubmittedUtc.HasValue && i.CatchupWaitUntilUtc.HasValue))
                { item.CatchupWaitUntilUtc = null; item.NotBeforeUtc = DateTime.UtcNow; }
                foreach (var item in _items.Values.Where(i => i.LastAttemptAllowed == true))
                    item.ImageRefreshAttempted = true;
                foreach (var item in _items.Values.Where(i => i.NativeSubmittedUtc.HasValue))
                    item.NativeSubmissionAttempted = true;
                foreach (var item in _items.Values.Where(i => !i.AutoRetryStopped && i.DelayedRetryNumber > 0))
                { item.AutoRetryStopped = true; item.DeferredReason = "已停止自动重试：旧队列已尝试失败，转为失败记录，不再重复处理。" + item.DeferredReason; }
                // Also normalize a complete last record that had no trailing newline.
                _dirty = true;
                TryRecover();
            }
            catch (Exception ex) { _loadFailed = true; Fail(ex); }
        }

        internal int Count { get { lock (_gate) return _items.Values.Count(i => !i.AutoRetryStopped); } }
        internal bool IsEmpty => Count == 0;
        internal PendingMediaItem[] Snapshot() { lock (_gate) return _items.Values.Where(i => !i.AutoRetryStopped).ToArray(); }
        internal PendingMediaItem[] AllRecords() { lock (_gate) return _items.Values.ToArray(); }
        internal PendingMediaItem Find(long itemId)
        { lock (_gate) return _items.TryGetValue(itemId, out var item) ? item : null; }

        internal void UpdateDetails(PendingMediaItem item, string libraryId, string libraryName, bool? image, bool? media)
        {
            lock (_gate)
            {
                if (!_items.TryGetValue(item.ItemId, out var current) || current.Token != item.Token) return;
                current.LibraryId = libraryId ?? current.LibraryId;
                current.LibraryName = libraryName ?? current.LibraryName;
                current.MissingPrimaryImage = image; current.MissingMediaInfo = media;
                Persist(new QueueJournalRecord { Action = "put", ItemId = item.ItemId, Item = current });
            }
        }
        internal void RecordAttempt(PendingMediaItem item, bool allowed)
        {
            lock (_gate)
            {
                if (!_items.TryGetValue(item.ItemId, out var current) || current.Token != item.Token) return;
                current.LastAttemptUtc = DateTime.UtcNow;
                current.LastAttemptAllowed = allowed;
                if (allowed) current.ImageRefreshAttempted = true;
                Persist(new QueueJournalRecord { Action = "put", ItemId = item.ItemId, Item = current });
            }
        }
        internal bool HasReady { get { lock (_gate) return _items.Values.Any(i => !i.AutoRetryStopped && !_leased.Contains(i.ItemId) && i.NotBeforeUtc <= DateTime.UtcNow); } }

        internal void StopRetry(PendingMediaItem item, string reason)
            => Reschedule(item, item.NotBeforeUtc, false, "已停止自动重试：" + reason, stop: true);

        internal void RetryNativeFailure(PendingMediaItem item, string reason)
            => StopRetry(item, reason);

        internal void RetryStopped(string libraryId)
        {
            lock (_gate)
            {
                if (string.IsNullOrWhiteSpace(libraryId)) throw new InvalidOperationException("请选择要重试的媒体库。");
                if (!TryRecover()) throw new InvalidOperationException(LastError);
                foreach (var item in _items.Values.Where(i => i.AutoRetryStopped && i.LibraryId == libraryId).ToArray())
                {
                    var retry = new PendingMediaItem { ItemId = item.ItemId, Name = item.Name,
                        Token = Guid.NewGuid().ToString("N"), NotBeforeUtc = DateTime.UtcNow,
                        LibraryId = item.LibraryId, LibraryName = item.LibraryName,
                        MissingPrimaryImage = item.MissingPrimaryImage, MissingMediaInfo = item.MissingMediaInfo,
                        ArrivedDuringNativeTask = item.ArrivedDuringNativeTask, DeferredReason = "已手动重新排队。" };
                    _items[item.ItemId] = retry;
                    Persist(new QueueJournalRecord { Action = "put", ItemId = item.ItemId, Item = retry });
                }
                if (!TryRecover()) throw new InvalidOperationException(LastError);
            }
        }

        internal bool Add(long id, string name)
            => AddCore(id, name, false);

        internal bool AddDuringNativeTask(long id, string name)
            => AddCore(id, name, true);

        private bool AddCore(long id, string name, bool duringNativeTask)
        {
            lock (_gate)
            {
                if (id <= 0 || _items.ContainsKey(id)) return false;
                var item = new PendingMediaItem { ItemId = id, Name = name, Token = Guid.NewGuid().ToString("N"),
                    NotBeforeUtc = DateTime.UtcNow, ArrivedDuringNativeTask = duringNativeTask };
                _items[id] = item; Persist(new QueueJournalRecord { Action = "put", ItemId = id, Item = item });
                return true;
            }
        }

        internal List<PendingMediaItem> Take(int maximum)
        {
            lock (_gate)
            {
                if (!TryRecover()) return new List<PendingMediaItem>();
                var result = _items.Values.Where(i => !i.AutoRetryStopped && !_leased.Contains(i.ItemId) && i.NotBeforeUtc <= DateTime.UtcNow)
                    .OrderBy(i => i.NotBeforeUtc).ThenBy(i => i.ItemId).Take(maximum).ToList();
                foreach (var item in result) _leased.Add(item.ItemId);
                return result;
            }
        }

        internal void Complete(PendingMediaItem item)
        {
            lock (_gate)
            {
                if (!_items.TryGetValue(item.ItemId, out var current) || current.Token != item.Token) return;
                _items.Remove(item.ItemId); _leased.Remove(item.ItemId);
                Persist(new QueueJournalRecord { Action = "remove", ItemId = item.ItemId });
            }
        }

        internal void Release(IEnumerable<PendingMediaItem> items)
        { lock (_gate) foreach (var item in items) _leased.Remove(item.ItemId); }

        internal void Retry(PendingMediaItem item, DateTime notBefore)
        { Reschedule(item, notBefore, true, null); }

        internal void Defer(PendingMediaItem item, DateTime notBefore, string reason)
        { Reschedule(item, notBefore, false, reason); }

        internal void WaitForCatchup(PendingMediaItem item, DateTime until)
        {
            lock (_gate)
            {
                if (!_items.TryGetValue(item.ItemId, out var current) || current.Token != item.Token) return;
                current.CatchupWaitUntilUtc = until;
                Reschedule(current, until < DateTime.UtcNow.AddSeconds(30) ? until : DateTime.UtcNow.AddSeconds(30),
                    false, "保持独占阻止，等待主动提交神医追更并核对结果；不会临时放行兜底。");
            }
        }

        internal void NativeSubmitted(PendingMediaItem item, string session)
        {
            lock (_gate)
            {
                if (!_items.TryGetValue(item.ItemId, out var current) || current.Token != item.Token) return;
                current.NativeSession = session; current.NativeSubmittedUtc = DateTime.UtcNow;
                current.NativeSubmissionAttempted = true;
                current.NativeAttemptFinished = false; current.CatchupWaitUntilUtc = null;
                current.LastAttemptUtc = DateTime.UtcNow; current.LastAttemptAllowed = false;
                Reschedule(current, DateTime.UtcNow.AddSeconds(30), false, "已确认独占阻止、神医媒体库全部未勾选，主动提交原生追更；等待实际提取结果。");
            }
        }

        internal void RecordNativeAttempt(PendingMediaItem item)
        {
            lock (_gate)
            {
                if (!_items.TryGetValue(item.ItemId, out var current) || current.Token != item.Token)
                    throw new InvalidOperationException("追更队列记录已改变，未重复投递。");
                if (current.NativeSubmissionAttempted) throw new InvalidOperationException("已尝试投递一次，不自动重复。");
                current.NativeSubmissionAttempted = true;
                current.LastAttemptUtc = DateTime.UtcNow; current.LastAttemptAllowed = false;
                Persist(new QueueJournalRecord { Action = "put", ItemId = current.ItemId, Item = current });
                if (!TryRecover()) throw new InvalidOperationException(LastError);
            }
        }

        internal void NativeFinished(PendingMediaItem item)
        {
            lock (_gate)
            {
                if (!_items.TryGetValue(item.ItemId, out var current) || current.Token != item.Token) return;
                current.NativeAttemptFinished = true;
                var missing = new List<string>();
                if (current.MissingPrimaryImage == true) missing.Add("封面");
                if (current.MissingMediaInfo == true) missing.Add("有效视频流信息（编码、宽高）");
                StopRetry(current, "神医追更处理后仍缺：" +
                    (missing.Count == 0 ? "数据待确认" : string.Join("、", missing)) +
                    "；保持独占阻止，不执行放行兜底。记录保留，处理原因后可手动重试。");
            }
        }

        private void Reschedule(PendingMediaItem item, DateTime notBefore, bool failedAttempt, string reason, bool stop = false)
        {
            lock (_gate)
            {
                if (!_items.TryGetValue(item.ItemId, out var current) || current.Token != item.Token) return;
                var retry = new PendingMediaItem { ItemId = item.ItemId, Name = item.Name, Token = Guid.NewGuid().ToString("N"),
                    DelayedRetryNumber = item.DelayedRetryNumber + (failedAttempt ? 1 : 0), NotBeforeUtc = notBefore,
                    DeferredReason = reason, ArrivedDuringNativeTask = item.ArrivedDuringNativeTask,
                    RequiresAllowFallback = false,
                    LastAttemptUtc = item.LastAttemptUtc, LastAttemptAllowed = item.LastAttemptAllowed,
                    CatchupWaitUntilUtc = item.CatchupWaitUntilUtc,
                    NativeSubmittedUtc = item.NativeSubmittedUtc, NativeSession = item.NativeSession,
                    NativeAttemptFinished = item.NativeAttemptFinished, AutoRetryStopped = item.AutoRetryStopped || stop,
                    ImageRefreshAttempted = item.ImageRefreshAttempted,
                    NativeSubmissionAttempted = item.NativeSubmissionAttempted,
                    LibraryId = item.LibraryId, LibraryName = item.LibraryName,
                    MissingPrimaryImage = item.MissingPrimaryImage, MissingMediaInfo = item.MissingMediaInfo };
                _items[item.ItemId] = retry; _leased.Remove(item.ItemId);
                Persist(new QueueJournalRecord { Action = "put", ItemId = retry.ItemId, Item = retry });
            }
        }

        internal bool TryRecover()
        {
            lock (_gate)
            {
                if (_loadFailed) return false;
                if (!_dirty) return true;
                try { Rewrite(); LastError = null; _dirty = false; return true; }
                catch (Exception ex) { Fail(ex); return false; }
            }
        }

        private void Persist(QueueJournalRecord record)
        {
            if (_loadFailed) return;
            try
            {
                if (_dirty) { TryRecover(); return; }
                var bytes = Encoding.UTF8.GetBytes(_json.SerializeToString(record) + "\n");
                using (var file = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read))
                { file.Write(bytes, 0, bytes.Length); file.Flush(true); }
                _records++;
                // Amortized compaction, including during a large wave of arrivals.
                if (_records >= Math.Max(512, _items.Count * 3)) Rewrite();
            }
            catch (Exception ex) { _dirty = true; Fail(ex); }
        }

        private void Rewrite()
        {
            var temp = _path + ".tmp";
            try
            {
                using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    foreach (var item in _items.Values)
                    {
                        var bytes = Encoding.UTF8.GetBytes(_json.SerializeToString(new QueueJournalRecord { Action = "put", ItemId = item.ItemId, Item = item }) + "\n");
                        file.Write(bytes, 0, bytes.Length);
                    }
                    file.Flush(true);
                }
                if (File.Exists(_path)) File.Replace(temp, _path, _path + ".bak", true); else File.Move(temp, _path);
                _records = _items.Count;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        private void Fail(Exception ex)
        { LastError = "新入库队列保存或读取失败，已暂停自动处理：" + ex.Message; _logger.ErrorException(LastError, ex); }
    }
}
