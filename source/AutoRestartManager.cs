using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;

namespace EmbyAutoAllow
{
    public sealed class AutoRestartStatus
    {
        public bool Enabled { get; set; }
        public bool Pending { get; set; }
        public string State { get; set; }
        public string Message { get; set; }
        public string TargetVersion { get; set; }
        public DateTime? RestartAtUtc { get; set; }
    }
    public sealed class AutoRestartRecord
    {
        public int SchemaVersion { get; set; } = 1;
        public bool Pending { get; set; }
        public bool Dispatched { get; set; }
        public string TargetVersion { get; set; }
        public string Message { get; set; }
    }
    internal sealed class RestartReadiness
    {
        internal bool Known, UpdatePending, CanRestart;
        internal string Version, Reason;
    }
    internal sealed class RestartLease : IDisposable
    {
        private Action _release;
        internal RestartLease(Action release) { _release = release; }
        public void Dispose() { Interlocked.Exchange(ref _release, null)?.Invoke(); }
    }
    internal sealed class AutoRestartManager : IDisposable
    {
        private readonly object _sync = new object();
        private readonly string _path;
        private readonly IJsonSerializer _json;
        private readonly ILogger _logger;
        private readonly Func<bool> _enabled;
        private readonly Func<bool, RestartReadiness> _probe;
        private readonly Func<IDisposable> _reserve;
        private readonly Action _restart;
        private readonly Func<DateTime> _clock;
        private readonly TimeSpan _quiet;
        private readonly CancellationTokenSource _shutdown = new CancellationTokenSource();
        private AutoRestartRecord _record = new AutoRestartRecord();
        private DateTime? _restartAt;
        private DateTime? _dispatchedAt;
        private string _state = "Idle", _message = "开启后，安装更新成功才安排空闲自动重启。", _loadError;
        private Task _worker;
        private IDisposable _dispatchLease;
        private bool _disposed;

        internal AutoRestartManager(string directory, IJsonSerializer json, ILogger logger, Func<bool> enabled,
            Func<bool, RestartReadiness> probe, Func<IDisposable> reserve, Action restart,
            Func<DateTime> clock = null, TimeSpan? quiet = null)
        {
            _path = Path.Combine(directory, "EmbyAutoAllow-auto-restart.json"); _json = json; _logger = logger;
            _enabled = enabled; _probe = probe; _reserve = reserve; _restart = restart;
            _clock = clock ?? (() => DateTime.UtcNow); _quiet = quiet ?? TimeSpan.FromSeconds(30);
            try
            {
                if (File.Exists(_path))
                {
                    _record = json.DeserializeFromFile<AutoRestartRecord>(_path);
                    if (_record == null || _record.SchemaVersion != 1 || (_record.Pending || _record.Dispatched) &&
                        !Version.TryParse(_record.TargetVersion, out _)) throw new InvalidDataException("自动重启记录无效。");
                    _state = _record.Dispatched ? "Requested" : _record.Pending ? "Waiting" : "Idle";
                    _message = _record.Message ?? _message;
                }
            }
            catch (Exception ex) { _record = new AutoRestartRecord(); _loadError = ex.Message; _state = "Failed"; _message = "自动重启记录读取失败，未安排重启：" + ex.Message; }
        }
        internal void Start()
        {
            lock (_sync) if (_worker == null && !_disposed) _worker = Task.Run(async () => {
                while (!_shutdown.IsCancellationRequested)
                {
                    try { Tick(); }
                    catch (Exception ex) { lock (_sync) { _restartAt = null; _state = "Failed"; _message = "自动重启暂缓：" + ex.GetBaseException().Message; } }
                    try { await Task.Delay(2000, _shutdown.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            });
        }
        internal AutoRestartStatus GetStatus()
        {
            lock (_sync) return new AutoRestartStatus { Enabled = _enabled(), Pending = _record.Pending,
                State = _state, Message = _message, TargetVersion = _record.TargetVersion, RestartAtUtc = _restartAt };
        }
        internal void Arm(string version)
        {
            lock (_sync)
            {
                if (_disposed || !_enabled()) return;
                if (!Version.TryParse(version, out _)) throw new InvalidDataException("待重启版本无效。");
                if (_record.Dispatched && _record.TargetVersion == version) return; // Never repeat an uncertain request for the same version.
                Write(new AutoRestartRecord { Pending = true, TargetVersion = version, Message = "更新已安装，正在等待任务结束并确认空闲。" });
                _state = "Waiting"; _message = _record.Message; _restartAt = null;
            }
        }
        internal void Cancel()
        {
            lock (_sync)
            {
                if (_record.Dispatched) { _message = "重启请求已经提交，无法撤回；不会重复发送。"; return; }
                Write(new AutoRestartRecord { Message = "已取消本次自动重启；已安装更新保留，可稍后手动重启。" });
                _restartAt = null; _state = "Cancelled"; _message = _record.Message;
            }
        }
        internal void ReportFailure(Exception error)
        { lock (_sync) { _restartAt = null; _state = "Failed"; _message = "更新已安装，但自动重启未能安排：" + error.GetBaseException().Message; } }
        internal void EnableForFuture()
        {
            lock (_sync) if (!_record.Pending && !_record.Dispatched && _loadError == null)
            { _state = "Idle"; _message = "已开启，后续更新安装成功后将等待任务结束并自动重启。"; }
        }
        private bool Ready(RestartReadiness snapshot)
        {
            if (!snapshot.Known) { Wait("任务或版本状态未知，继续等待。" + snapshot.Reason); return false; }
            if (!snapshot.UpdatePending)
            {
                Write(new AutoRestartRecord { Message = "已安装版本已经加载，无需再次重启。" });
                _restartAt = null; _state = "Idle"; _message = _record.Message; return false;
            }
            if (!Version.TryParse(snapshot.Version, out _)) { Wait("待生效版本尚未确认，继续等待。"); return false; }
            if (snapshot.Version != _record.TargetVersion)
            {
                Write(new AutoRestartRecord { Pending = true, TargetVersion = snapshot.Version, Message = "待生效版本已变化，重新等待空闲。" });
                Wait(_record.Message); return false;
            }
            if (!snapshot.CanRestart) { Wait("当前部署不支持自行重启，请从容器或宿主机手动重启。"); return false; }
            if (!string.IsNullOrEmpty(snapshot.Reason)) { Wait("等待以下任务或操作结束：" + snapshot.Reason); return false; }
            return true;
        }
        private void Wait(string message) { _restartAt = null; _state = "Waiting"; _message = message; }
        internal void Tick()
        {
            lock (_sync)
            {
                if (_disposed || _loadError != null) return;
                if (_record.Dispatched)
                {
                    var loaded = _probe(false);
                    if (loaded.Known && !loaded.UpdatePending)
                    {
                        Write(new AutoRestartRecord { Message = "更新版本已经加载，自动重启完成。" });
                        _state = "Idle"; _message = _record.Message;
                    }
                    else if (loaded.Known && _dispatchLease != null && _dispatchedAt.HasValue &&
                        _clock() - _dispatchedAt.Value > TimeSpan.FromMinutes(2))
                    {
                        _dispatchLease.Dispose(); _dispatchLease = null;
                        _state = "Uncertain"; _message = "重启请求提交后服务仍在运行，结果未确认；已解除操作锁，不会自动重复重启。请检查后手动处理。";
                    }
                    return;
                }
                if (!_record.Pending) return;
                if (!_enabled()) { Cancel(); return; }
                if (!Ready(_probe(false))) return;
                if (!_restartAt.HasValue) _restartAt = _clock() + _quiet;
                _state = "Countdown"; _message = "任务已空闲；连续空闲 30 秒后自动重启，新任务出现会重新等待。";
                if (_clock() < _restartAt.Value) return;
                using (var reservation = new ReservationHolder(_reserve()))
                {
                    if (reservation.Value == null) { Wait("更新或媒体处理刚开始，继续等待空闲。"); return; }
                    if (!_enabled() || _disposed || !Ready(_probe(true))) return;
                    Write(new AutoRestartRecord { Dispatched = true, TargetVersion = _record.TargetVersion,
                        Message = "重启请求已提交；恢复后请刷新页面确认版本，不会自动重复请求。" });
                    _restartAt = null; _state = "Requested"; _message = _record.Message;
                    _dispatchLease = reservation.Take();
                    _dispatchedAt = _clock();
                    try { _logger.Info("Automatically restarting Emby to activate installed version {0} after idle verification.", _record.TargetVersion); _restart(); }
                    catch (Exception ex)
                    {
                        _state = "Uncertain"; _message = "自动重启请求失败或结果未确认，不再自动重试：" + ex.GetBaseException().Message;
                        _dispatchLease.Dispose(); _dispatchLease = null;
                    }
                }
            }
        }
        private sealed class ReservationHolder : IDisposable
        {
            internal IDisposable Value;
            internal ReservationHolder(IDisposable value) { Value = value; }
            internal IDisposable Take() { var value = Value; Value = null; return value; }
            public void Dispose() { Value?.Dispose(); }
        }
        private void Write(AutoRestartRecord next)
        {
            if (_loadError != null) throw new InvalidOperationException(_loadError);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)); var temp = _path + ".tmp";
            var bytes = Encoding.UTF8.GetBytes(_json.SerializeToString(next));
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
            if (File.Exists(_path)) File.Replace(temp, _path, null); else File.Move(temp, _path);
            _record = next;
        }
        public void Dispose()
        {
            lock (_sync) { _disposed = true; _shutdown.Cancel(); _dispatchLease?.Dispose(); _dispatchLease = null; }
        }
    }
}
