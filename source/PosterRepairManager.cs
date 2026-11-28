using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Providers;
using MediaBrowser.Model.Serialization;

namespace EmbyAutoAllow
{
    public sealed class PosterRepairRow
    {
        public long ItemId { get; set; }
        public string LibraryId { get; set; }
        public string LibraryName { get; set; }
        public string Name { get; set; }
        public string TmdbId { get; set; }
        public string Fingerprint { get; set; }
        public string Evidence { get; set; }
        public bool Confirmed { get; set; }
        public string Status { get; set; } = "Review";
        public string Reason { get; set; }
        public string PosterUrl { get; set; }
        public string PosterLanguage { get; set; }
        public string BackupPath { get; set; }
        internal PosterRepairRow Copy() => (PosterRepairRow)MemberwiseClone();
    }
    public sealed class PosterRepairReport
    {
        public string ScanId { get; set; }
        public string State { get; set; } = "Idle";
        public string Message { get; set; }
        public int Scanned { get; set; }
        public int Skipped { get; set; }
        public int NoTmdb { get; set; }
        public int Repaired { get; set; }
        public int Failed { get; set; }
        public int TotalRows { get; set; }
        public List<PosterRepairRow> Rows { get; set; } = new List<PosterRepairRow>();
    }
    internal sealed class PosterRepairManager : IDisposable
    {
        private readonly ILibraryManager _library;
        private readonly IServerApplicationHost _host;
        private readonly IJsonSerializer _json;
        private readonly ILogger _log;
        private readonly string _journal, _root, _cache;
        private readonly SemaphoreSlim _modeGate;
        private readonly Func<bool> _busy;
        private readonly object _sync = new object();
        private readonly HttpClient _http;
        private readonly Func<PluginConfiguration> _config;
        private PosterRepairReport _report = new PosterRepairReport();
        private Task _work = Task.CompletedTask;
        private CancellationTokenSource _cancel;
        private bool _disposed;
        internal bool IsRunning { get { lock (_sync) return !_work.IsCompleted; } }
        internal PosterRepairManager(ILibraryManager library, IServerApplicationHost host, IApplicationPaths paths,
            IJsonSerializer json, ILogger log, SemaphoreSlim modeGate, Func<bool> busy, Func<PluginConfiguration> config = null, HttpClient client = null)
        {
            _config = config ?? (() => Plugin.Instance.Configuration);
            _library = library; _host = host; _json = json; _log = log; _modeGate = modeGate; _busy = busy;
            _root = paths.ProgramDataPath; _cache = paths.CachePath;
            _journal = Path.Combine(paths.PluginConfigurationsPath, "EmbyAutoAllow-poster-repair.json");
            _http = client ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };
            if (File.Exists(_journal))
            {
                try {
                    _report = json.DeserializeFromFile<PosterRepairReport>(_journal) ?? new PosterRepairReport();
                    foreach (var row in _report.Rows.Where(r => r.Status == "Applying")) { row.Status = "Interrupted"; row.Reason = "上次替换结果未知，请重新扫描核实；不会自动重发。"; }
                    if (_report.State == "Scanning" || _report.State == "Executing") _report.State = "Interrupted";
                } catch (Exception ex) { _report.State = "Failed"; _report.Message = "上次海报报告无法读取，请重新扫描。"; _log.ErrorException("Poster repair journal unreadable.", ex); }
            }
        }
        internal PosterRepairReport Status(int start = 0, int limit = 100)
        {
            lock (_sync) return new PosterRepairReport { ScanId = _report.ScanId, State = _report.State,
                Message = _report.Message, Scanned = _report.Scanned, Skipped = _report.Skipped, NoTmdb = _report.NoTmdb,
                Repaired = _report.Repaired, Failed = _report.Failed, TotalRows = _report.Rows.Count,
                Rows = _report.Rows.Skip(Math.Max(0, start)).Take(Math.Max(1, Math.Min(100, limit))).Select(r => r.Copy()).ToList() };
        }
        private void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_journal));
            var temp = _journal + ".tmp"; File.WriteAllText(temp, _json.SerializeToString(_report));
            if (File.Exists(_journal)) File.Replace(temp, _journal, null); else File.Move(temp, _journal);
        }
        private void Start(Func<CancellationToken, Task> action)
        {
            if (_disposed || !_work.IsCompleted) throw new InvalidOperationException("海报任务正在运行或插件已关闭。");
            _cancel?.Dispose(); _cancel = new CancellationTokenSource(); var token = _cancel.Token;
            _work = Task.Run(async () => {
                try { await action(token).ConfigureAwait(false); lock (_sync) { _report.State = "Completed"; if (!(_report.Message ?? "").StartsWith("已达到")) _report.Message = "任务完成。待确认条目必须逐项确认截图后才可执行。"; Save(); } }
                catch (Exception ex) { lock (_sync) { _report.State = ex is OperationCanceledException ? "Cancelled" : "Failed"; _report.Message = ex is OperationCanceledException ? "已停止；不会自动重发替换请求。" : "海报任务失败，请查看日志；现有报告保留。"; Save(); } _log.ErrorException("Poster repair task stopped.", ex); }
            });
        }
        private HashSet<string> Selection() => new HashSet<string>((_config().PosterRepairLibraryIds ?? "").Split(',').Select(s => s.Trim()).Where(s => s.Length > 0));
        private bool InScope(BaseItem item) => _library.GetCollectionFolders(item)?.Any(f => Selection().Contains(f.InternalId.ToString())) == true;
        internal static string Tmdb(BaseItem item) => item?.ProviderIds?.FirstOrDefault(p => string.Equals(p.Key, "Tmdb", StringComparison.OrdinalIgnoreCase)).Value;
        private bool SafeLocal(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var full = Path.GetFullPath(path);
            return new[] { _root, _cache }.Where(p => !string.IsNullOrEmpty(p)).Any(p => full.StartsWith(Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) &&
                File.Exists(full) && new FileInfo(full).Length <= 20 * 1024 * 1024;
        }
        private string Hash(string path)
        { if (!SafeLocal(path)) return null; using (var sha = SHA256.Create()) using (var f = File.OpenRead(path)) return BitConverter.ToString(sha.ComputeHash(f)).Replace("-", ""); }
        private string Fingerprint(ItemImageInfo image) => image == null ? null : image.Path + "|" + image.DateModified.UtcTicks + "|" + Hash(image.Path);
        internal static bool IsTmdbUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https" && u.Host == "image.tmdb.org" && u.AbsolutePath.StartsWith("/t/p/", StringComparison.Ordinal);
        internal static RemoteImageInfo Choose(IEnumerable<RemoteImageInfo> images, string originalLanguage)
            => images.Where(i => i.Type == ImageType.Primary && IsTmdbUrl(i.Url) &&
                (string.IsNullOrEmpty(i.Language) || i.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ||
                    !string.IsNullOrEmpty(originalLanguage) && string.Equals(i.Language, originalLanguage, StringComparison.OrdinalIgnoreCase)) &&
                new[] { "TheMovieDb", "MovieDb", "TMDB", "The Movie Database" }.Contains(i.ProviderName, StringComparer.OrdinalIgnoreCase))
                .OrderBy(i => (i.Language ?? "").StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? 0 :
                    !string.IsNullOrEmpty(originalLanguage) && string.Equals(i.Language, originalLanguage, StringComparison.OrdinalIgnoreCase) ? 1 : string.IsNullOrEmpty(i.Language) ? 2 : 3)
                .ThenByDescending(i => i.Width ?? 0).FirstOrDefault();
        private async Task<string> Api(string path, bool post, CancellationToken token)
        {
            var key = _config().EmbyApiKey;
            if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("请在插件设置填写 Emby API Key。");
            var root = new Uri(_host.GetLocalApiUrl(IPAddress.Loopback).TrimEnd('/') + "/");
            if (!IPAddress.TryParse(root.Host, out var ip) || !IPAddress.IsLoopback(ip)) throw new InvalidOperationException("Emby 本机接口未返回回环地址。");
            using (var request = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get, new Uri(root, path)))
            {
                request.Headers.TryAddWithoutValidation("X-Emby-Token", key);
                if (post) request.Content = new StringContent("{\"ImageIndex\":0}", System.Text.Encoding.UTF8, "application/json");
                using (var response = await _http.SendAsync(request, token).ConfigureAwait(false)) {
                    if (!response.IsSuccessStatusCode) throw new HttpRequestException("Emby 图像接口 HTTP " + (int)response.StatusCode);
                    return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
            }
        }
        private async Task<RemoteImageInfo> Search(Movie item, CancellationToken token)
        {
            var body = await Api("Items/" + item.InternalId + "/RemoteImages?Type=Primary&IncludeAllLanguages=true&Limit=100", false, token).ConfigureAwait(false);
            var result = _json.DeserializeFromString<RemoteImageResult>(body);
            return Choose(result.Images ?? Array.Empty<RemoteImageInfo>(), item.GetType().GetProperty("OriginalLanguage")?.GetValue(item) as string);
        }
        internal PosterRepairReport Scan()
        {
            lock (_sync) {
                if (Selection().Count == 0) throw new InvalidOperationException("请先保存异常海报修复媒体库选择。");
                if (!_work.IsCompleted) throw new InvalidOperationException("海报任务正在运行。");
                _report = new PosterRepairReport { ScanId = Guid.NewGuid().ToString("N"), State = "Scanning", Message = "只读扫描选中库的电影；最多保留1000项预览。" }; Save();
                Start(ScanCore); return Status();
            }
        }
        private async Task ScanCore(CancellationToken token)
        {
            var seen = new HashSet<long>();
            foreach (var vf in _library.GetVirtualFolders()) {
                if (!long.TryParse(vf.ItemId ?? vf.Id, out var id) || !Selection().Contains(id.ToString())) continue;
                var ids = _library.GetInternalItemIds(new InternalItemsQuery { ParentIds = new[] { id }, Recursive = true, IncludeItemTypes = new[] { "Movie" } }) ?? Array.Empty<long>();
                for (var offset = 0; offset < ids.Length; offset += 100) {
                    token.ThrowIfCancellationRequested();
                    if (!Selection().Contains(id.ToString())) break;
                    lock (_sync) _report.Message = "正在检查媒体库“" + vf.Name + "”：" + offset + "/" + ids.Length + "。只读预览，尚未替换。";
                    var movies = _library.GetItemList(new InternalItemsQuery { ItemIds = ids.Skip(offset).Take(100).ToArray(), Limit = 100 }).OfType<Movie>();
                    foreach (var movie in movies) {
                        token.ThrowIfCancellationRequested(); if (!seen.Add(movie.InternalId) || !InScope(movie)) continue;
                        var tmdb = Tmdb(movie); var image = movie.GetImageInfo(ImageType.Primary, 0);
                        lock (_sync) { _report.Scanned++; if (!long.TryParse(tmdb, out var tmdbNumber) || tmdbNumber <= 0) { _report.NoTmdb++; continue; } if (image == null || IsTmdbUrl(image.Path) || !SafeLocal(image.Path)) { _report.Skipped++; continue; } }
                        var hash = Hash(image.Path);
                        var duplicate = movie.ImageInfos.Any(i => i.Type == ImageType.Screenshot && SafeLocal(i.Path) && Hash(i.Path) == hash);
                        var row = new PosterRepairRow { ItemId = movie.InternalId, LibraryId = id.ToString(), LibraryName = vf.Name, Name = movie.Name, TmdbId = tmdb,
                            Fingerprint = Fingerprint(image), Confirmed = duplicate, Status = duplicate ? "Ready" : "Review",
                            Evidence = duplicate ? "Primary 与 Emby Screenshot 图像内容 SHA256 完全一致。" : "本地 Primary 未保存来源，无法确认是否截图；缓存路径和尺寸均不作为自动替换依据。" };
                        if (duplicate) {
                            try { var poster = await Search(movie, token).ConfigureAwait(false); row.PosterUrl = poster?.Url; row.PosterLanguage = poster?.Language; if (poster == null) { row.Status = "NoPoster"; row.Reason = "TMDB 未返回可用正式海报，保留旧图。"; } }
                            catch (OperationCanceledException) { throw; }
                            catch { row.Status = "Failed"; row.Reason = "远程海报搜索失败；未改动图片。"; lock (_sync) _report.Failed++; }
                            await Task.Delay(1000, token).ConfigureAwait(false);
                        }
                        lock (_sync) { _report.Rows.Add(row); if (_report.Rows.Count % 25 == 0) Save(); if (_report.Rows.Count >= 1000) { _report.Message = "已达到1000项预览上限，请缩小媒体库范围后分批处理。"; Save(); return; } }
                    }
                    await Task.Delay(100, token).ConfigureAwait(false);
                }
            }
        }
        internal PosterRepairReport Execute(string scanId, long[] ids, long[] confirmed)
        {
            lock (_sync) {
                if (scanId != _report.ScanId || ids == null || ids.Length == 0 || ids.Length > 100) throw new InvalidOperationException("预览已过期或未选择条目（每批最多100项）。");
                if (!_work.IsCompleted) throw new InvalidOperationException("海报任务正在运行。");
                var requested = new HashSet<long>(ids); var approved = new HashSet<long>(confirmed ?? Array.Empty<long>());
                var rows = _report.Rows.Where(r => requested.Contains(r.ItemId)).ToArray();
                if (rows.Length != requested.Count || rows.Any(r => r.Status != "Ready" && r.Status != "Review")) throw new InvalidOperationException("请选择预览中可执行的条目；失败或中断条目需重新扫描。");
                if (rows.Any(r => !r.Confirmed && !approved.Contains(r.ItemId))) throw new InvalidOperationException("来源不明的 Primary 必须逐项确认是视频截图。");
                _report.State = "Executing"; Save(); Start(t => ExecuteCore(rows, approved, t)); return Status();
            }
        }
        private async Task ExecuteCore(PosterRepairRow[] rows, HashSet<long> approved, CancellationToken token)
        {
            foreach (var row in rows) {
                token.ThrowIfCancellationRequested();
                lock (_sync) _report.Message = "正在处理“" + row.LibraryName + " / " + row.Name + "”。等待现有任务空闲后，仅替换 Primary。";
                while (_busy()) await Task.Delay(2000, token).ConfigureAwait(false);
                await _modeGate.WaitAsync(token).ConfigureAwait(false);
                try {
                    if (_busy()) { row.Reason = "现有任务刚开始，请重新执行。"; continue; }
                    var movie = _library.GetItemById(row.ItemId) as Movie; var primary = movie?.GetImageInfo(ImageType.Primary, 0);
                    if (movie == null || !InScope(movie) || Tmdb(movie) != row.TmdbId || Fingerprint(primary) != row.Fingerprint) { row.Status = "Skipped"; row.Reason = "媒体库、TMDB或主图已变化，请重新扫描。"; continue; }
                    var poster = await Search(movie, token).ConfigureAwait(false);
                    if (poster == null) { row.Status = "NoPoster"; row.Reason = "没有正式海报，保留旧图。"; continue; }
                    var backup = Path.Combine(Path.GetDirectoryName(_journal), "poster-repair-backups", _report.ScanId, row.ItemId + Path.GetExtension(primary.Path));
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)); File.Copy(primary.Path, backup, false);
                    movie = _library.GetItemById(row.ItemId) as Movie;
                    if (movie == null || !InScope(movie) || Tmdb(movie) != row.TmdbId || Fingerprint(movie.GetImageInfo(ImageType.Primary, 0)) != row.Fingerprint || _busy())
                    { row.Status = "Skipped"; row.Reason = "提交前状态已变化，未替换。"; continue; }
                    lock (_sync) { row.BackupPath = backup; row.PosterUrl = poster.Url; row.PosterLanguage = poster.Language; row.Status = "Applying"; row.Reason = approved.Contains(row.ItemId) ? "用户逐项确认截图。" : row.Evidence; Save(); }
                    await Api("Items/" + movie.InternalId + "/RemoteImages/Download?Type=Primary&ProviderName=" + Uri.EscapeDataString(poster.ProviderName) + "&ImageUrl=" + Uri.EscapeDataString(poster.Url), true, token).ConfigureAwait(false);
                    var saved = _library.GetItemById(row.ItemId)?.GetImageInfo(ImageType.Primary, 0);
                    if (saved == null || Fingerprint(saved) == row.Fingerprint) {
                        lock (_sync) { row.Status = "Uncertain"; row.Reason = "接口返回成功，但未观察到 Primary 变化；原图已备份，需重新扫描核实。"; _report.Failed++; Save(); }
                        continue;
                    }
                    lock (_sync) { row.Status = "Repaired"; _report.Repaired++; Save(); }
                    _log.Info("Poster repair Primary replaced: Item={0}, Library={1}, TMDB={2}, ConfirmedByUser={3}", row.ItemId, row.LibraryName, row.TmdbId, approved.Contains(row.ItemId));
                } catch (OperationCanceledException) { lock (_sync) { if (row.Status == "Applying") { row.Status = "Uncertain"; row.Reason = "替换请求期间停止，结果待核实；保留原图备份，不自动重发。"; _report.Failed++; Save(); } } throw; }
                catch (Exception ex) { lock (_sync) { row.Status = row.Status == "Applying" ? "Uncertain" : "Failed"; row.Reason = row.Status == "Uncertain" ? "远程替换回执失败，结果待核实；原图已备份，不自动重发。" : "搜索或备份失败，未提交替换。"; _report.Failed++; Save(); } _log.Warn("Poster repair failed: Item={0}, ErrorType={1}", row.ItemId, ex.GetType().Name); }
                finally { lock (_sync) Save(); _modeGate.Release(); }
                await Task.Delay(1500, token).ConfigureAwait(false);
            }
        }
        internal PosterRepairReport Cancel() { lock (_sync) { _cancel?.Cancel(); return Status(); } }
        internal async Task RunScheduledPreview(CancellationToken token, IProgress<double> progress)
        {
            Task work;
            lock (_sync) { token.ThrowIfCancellationRequested(); Scan(); work = _work; }
            using (token.Register(() => Cancel())) await work.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var result = Status();
            if (result.State == "Failed") throw new InvalidOperationException(result.Message);
            progress?.Report(100);
        }
        public void Dispose() { lock (_sync) { _disposed = true; _cancel?.Cancel(); } }
    }
}
