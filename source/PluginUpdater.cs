using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;

namespace EmbyAutoAllow
{
    public sealed class UpdateManifest
    {
        public string Version { get; set; }
        public string Tag { get; set; }
        public string Sha256 { get; set; }
        public string Notes { get; set; }
    }

    public sealed class UpdateStatus
    {
        public bool Success { get; set; } = true;
        public string Message { get; set; }
        public string CurrentVersion { get; set; }
        public string LatestVersion { get; set; }
        public string InstalledVersion { get; set; }
        public bool UpdateAvailable { get; set; }
        public bool RestartRequired { get; set; }
        public bool TaskStatusKnown { get; set; }
        public AutoRestartStatus AutoRestart { get; set; }
        public string[] RunningTasks { get; set; } = Array.Empty<string>();
        public string Notes { get; set; }
        public string RepositoryUrl { get; set; }
        public string LastCheckedUtc { get; set; }
    }

    internal sealed class PluginUpdater
    {
        internal const string Repository = "https://github.com/onedayyer/EmbyAutoAllow";
        internal const string ManifestUrl = Repository + "/releases/latest/download/update.json";
        private const int MaxDllBytes = 10 * 1024 * 1024;
        private static readonly HttpClient Client = CreateClient();
        private readonly HttpClient _client;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private readonly IJsonSerializer _serializer;
        private readonly ILogger _logger;
        private readonly string _pluginPath;
        private readonly Version _currentVersion;
        private readonly ITaskManager _taskManager;
        private UpdateManifest _latest;
        private string _lastChecked;
        private string _message = "尚未检查更新。";

        internal PluginUpdater(IApplicationPaths paths, IJsonSerializer serializer, ILogger logger, HttpClient client = null, ITaskManager taskManager = null)
        {
            _serializer = serializer;
            _logger = logger;
            _client = client ?? Client;
            _pluginPath = Path.Combine(paths.PluginsPath, "EmbyAutoAllow.dll");
            _currentVersion = typeof(Plugin).Assembly.GetName().Version;
            _taskManager = taskManager;
        }

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("EmbyAutoAllow-Updater/1.0");
            return client;
        }

        internal bool IsBusy => _gate.CurrentCount == 0;
        internal IDisposable TryReserveRestart()
        {
            if (!_gate.Wait(0)) return null;
            return new RestartLease(() => _gate.Release());
        }

        internal UpdateStatus GetStatus()
        {
            var installed = _currentVersion;
            if (File.Exists(_pluginPath))
            {
                installed = AssemblyName.GetAssemblyName(_pluginPath).Version;
            }

            var latest = _latest;
            var restart = installed != _currentVersion;
            var taskStatusKnown = TryGetRunningTasks(out var runningTasks);
            return new UpdateStatus
            {
                Message = restart ? GetRestartMessage(installed.ToString(), taskStatusKnown, runningTasks) : _message,
                CurrentVersion = _currentVersion.ToString(),
                InstalledVersion = installed.ToString(),
                LatestVersion = latest?.Version,
                UpdateAvailable = latest != null && Version.Parse(latest.Version) > installed,
                RestartRequired = restart,
                TaskStatusKnown = taskStatusKnown,
                AutoRestart = EntryPoint.Current?.AutomaticRestart?.GetStatus(),
                RunningTasks = runningTasks,
                Notes = latest?.Notes,
                RepositoryUrl = Repository,
                LastCheckedUtc = _lastChecked
            };
        }

        private bool TryGetRunningTasks(out string[] names)
        {
            try
            {
                if (_taskManager == null) throw new InvalidOperationException("计划任务管理器尚未就绪。");
                names = (_taskManager.ScheduledTasks ?? throw new InvalidOperationException("计划任务列表尚未就绪。"))
                    .Where(t => t.State == TaskState.Running || t.State == TaskState.Cancelling)
                    .Select(t => string.IsNullOrWhiteSpace(t.Name) ? "未命名计划任务" : t.Name)
                    .Concat(EntryPoint.Current?.GetActiveTaskNames() ?? Array.Empty<string>())
                    .Concat(_gate.CurrentCount == 0 ? new[] { "插件更新检查或安装" } : Array.Empty<string>())
                    .Distinct().ToArray();
                return true;
            }
            catch (Exception ex)
            {
                _logger.Warn("Could not read running tasks for restart: {0}", ex.Message);
                names = Array.Empty<string>();
                return false;
            }
        }

        private static string GetRestartMessage(string installed, bool known, string[] names)
        {
            return "已安装版本 " + installed + "。" + (!known
                ? "暂时无法读取任务状态，请确认任务结束后重启 Emby 生效。"
                : names.Length > 0
                    ? "目前有正在运行的任务：" + string.Join("、", names) + "，请等任务结束后重启 Emby 生效。"
                    : "目前没有正在运行的任务，可以重启 Emby 生效。");
        }

        internal async Task<UpdateStatus> CheckAsync(CancellationToken cancellationToken)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                await _gate.WaitAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    await CheckCoreAsync(timeout.Token).ConfigureAwait(false);
                    return GetStatus();
                }
                finally
                {
                    _gate.Release();
                }
            }
        }

        private async Task CheckCoreAsync(CancellationToken cancellationToken)
        {
            using (var response = await _client.GetAsync(ManifestUrl,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    _latest = null;
                    _lastChecked = DateTime.UtcNow.ToString("o");
                    _message = "更新源尚未发布正式版本，或 Release 未附加 update.json。";
                    _logger.Info(_message);
                    return;
                }

                response.EnsureSuccessStatusCode();
                var bytes = await ReadLimitedAsync(response, 64 * 1024, cancellationToken)
                    .ConfigureAwait(false);
                var manifest = _serializer.DeserializeFromString<UpdateManifest>(Encoding.UTF8.GetString(bytes));
                ValidateManifest(manifest);
                _latest = manifest;
                _lastChecked = DateTime.UtcNow.ToString("o");
                _message = Version.Parse(manifest.Version) > _currentVersion
                    ? "发现新版，点击下载安装后需重启 Emby。"
                    : "当前已是最新版本。";
                _logger.Info("Online update check: Current={0}, Latest={1}", _currentVersion, manifest.Version);
            }
        }

        internal async Task<UpdateStatus> InstallAsync(string expectedVersion, CancellationToken cancellationToken)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                return await InstallCoreAsync(expectedVersion, timeout.Token).ConfigureAwait(false);
            }
        }

        private async Task<UpdateStatus> InstallCoreAsync(string expectedVersion, CancellationToken cancellationToken)
        {
            if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("另一个更新操作正在进行，请稍后重试。");
            }

            string temporaryPath = null;
            try
            {
                var status = GetStatus();
                await CheckCoreAsync(cancellationToken).ConfigureAwait(false);
                var manifest = _latest;
                if (manifest == null)
                {
                    throw new InvalidOperationException("更新源还没有可安装的正式版本。");
                }

                if (!string.Equals(expectedVersion, manifest.Version, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("更新源版本已变化，请重新检查更新并确认安装。");
                }

                status = GetStatus();
                if (!status.UpdateAvailable)
                {
                    return status;
                }

                if (!File.Exists(_pluginPath))
                {
                    throw new InvalidOperationException("标准插件目录中未找到 EmbyAutoAllow.dll，请手动安装。");
                }

                var url = Repository + "/releases/download/" + manifest.Tag + "/EmbyAutoAllow.dll";
                byte[] dll;
                using (var response = await _client.GetAsync(url,
                    HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    dll = await ReadLimitedAsync(response, MaxDllBytes, cancellationToken).ConfigureAwait(false);
                }

                ValidateHash(dll, manifest.Sha256);
                temporaryPath = _pluginPath + ".download-" + Guid.NewGuid().ToString("N");
                File.WriteAllBytes(temporaryPath, dll);
                ValidateAssembly(temporaryPath, manifest.Version);
                cancellationToken.ThrowIfCancellationRequested();
                // The running assembly stays loaded until restart. Preserve its original backup
                // when replacing another staged version; rotate staged files separately.
                var backupPath = _pluginPath + (status.RestartRequired ? ".pending.bak" : ".bak");
                File.Replace(temporaryPath, _pluginPath, backupPath);
                temporaryPath = null;
                _message = "已安装当前运行版本，无需重启。";
                _logger.Info("Online version installed: Version={0}, Backup={1}. Running tasks continue with loaded assembly.", manifest.Version, backupPath);
                try { EntryPoint.Current?.AutomaticRestart?.Arm(manifest.Version); }
                catch (Exception ex) { EntryPoint.Current?.AutomaticRestart?.ReportFailure(ex); _logger.Warn("Update installed but automatic restart could not be scheduled: {0}", ex.Message); }
                return GetStatus();
            }
            finally
            {
                if (temporaryPath != null && File.Exists(temporaryPath))
                {
                    try { File.Delete(temporaryPath); }
                    catch (IOException ex) { _logger.Warn("Could not remove update temporary file: {0}", ex.Message); }
                    catch (UnauthorizedAccessException ex) { _logger.Warn("Could not remove update temporary file: {0}", ex.Message); }
                }
                _gate.Release();
            }
        }

        internal static void ValidateManifest(UpdateManifest manifest)
        {
            if (manifest == null || !Version.TryParse(manifest.Version, out var version) ||
                version.Build < 0 || version.Revision < 0)
            {
                throw new InvalidDataException("更新说明必须包含四段版本号，例如 1.6.4.0。");
            }
            if (manifest.Tag != "v" + version &&
                !(version.Revision == 0 && manifest.Tag == "v" + version.ToString(3)))
            {
                throw new InvalidDataException("发布标签与 DLL 版本号不一致。");
            }
            if (string.IsNullOrEmpty(manifest.Sha256) || manifest.Sha256.Length != 64)
            {
                throw new InvalidDataException("更新源没有有效的 SHA-256 校验值，拒绝安装。");
            }
            foreach (var ch in manifest.Sha256)
            {
                if (!Uri.IsHexDigit(ch)) throw new InvalidDataException("SHA-256 格式错误。");
            }
        }

        internal static void ValidateHash(byte[] dll, string expectedHash)
        {
            using (var sha = SHA256.Create())
            {
                var actual = BitConverter.ToString(sha.ComputeHash(dll)).Replace("-", "");
                if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("DLL 的 SHA-256 校验失败，原插件未修改。");
                }
            }
        }

        internal static void ValidateAssembly(string path, string expectedVersion)
        {
            var assembly = AssemblyName.GetAssemblyName(path);
            if (assembly.Name != "EmbyAutoAllow" || assembly.Version != Version.Parse(expectedVersion))
            {
                throw new InvalidDataException("下载的 DLL 名称或版本不匹配，拒绝安装。");
            }
        }

        private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response,
            int limit, CancellationToken cancellationToken)
        {
            if (response.Content.Headers.ContentLength > limit)
                throw new InvalidDataException("更新文件过大，拒绝下载。");
            using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var buffer = new MemoryStream())
            {
                var chunk = new byte[8192];
                int count;
                while ((count = await stream.ReadAsync(chunk, 0, chunk.Length, cancellationToken)
                    .ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + count > limit)
                        throw new InvalidDataException("更新文件超过大小限制。");
                    buffer.Write(chunk, 0, count);
                }
                return buffer.ToArray();
            }
        }
    }
}
