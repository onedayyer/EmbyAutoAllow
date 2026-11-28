using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace EmbyAutoAllow
{
    [Route("/EmbyAutoAllow/Update/Status", "GET")]
    public sealed class GetUpdateStatus : IReturn<UpdateStatus> { }

    [Route("/EmbyAutoAllow/Update/Check", "POST")]
    public sealed class CheckPluginUpdate : IReturn<UpdateStatus> { }

    [Route("/EmbyAutoAllow/Update/Install", "POST")]
    public sealed class InstallPluginUpdate : IReturn<UpdateStatus>
    {
        public string ExpectedVersion { get; set; }
    }

    [Route("/EmbyAutoAllow/Update/AutoRestart", "POST")]
    public sealed class SetAutoRestart : IReturn<UpdateStatus> { public bool Enabled { get; set; } }

    [Route("/EmbyAutoAllow/Update/CancelAutoRestart", "POST")]
    public sealed class CancelAutoRestart : IReturn<UpdateStatus> { }

    [Authenticated(Roles = "Admin")]
    public sealed class UpdateService : IService
    {
        public object Post(SetAutoRestart request)
        {
            try
            {
                var entry = EntryPoint.Current ?? throw new InvalidOperationException("插件仍在启动，请稍后再设置自动重启。");
                entry.EnsureNotRestarting();
                var config = Plugin.Instance.Configuration; var previous = config.AutoRestartAfterUpdate;
                config.AutoRestartAfterUpdate = request.Enabled;
                try { Plugin.Instance.SaveConfiguration(); }
                catch { config.AutoRestartAfterUpdate = previous; throw; }
                if (!request.Enabled) entry.AutomaticRestart.Cancel();
                else
                {
                    var status = Plugin.Instance.Updater.GetStatus();
                    if (status.RestartRequired) entry.AutomaticRestart.Arm(status.InstalledVersion);
                    else entry.AutomaticRestart.EnableForFuture();
                }
                return Plugin.Instance.Updater.GetStatus();
            }
            catch (Exception ex) { return Failure(ex); }
        }

        public object Post(CancelAutoRestart request)
        {
            try
            {
                (EntryPoint.Current ?? throw new InvalidOperationException("插件尚未启动。")).AutomaticRestart.Cancel();
                return Plugin.Instance.Updater.GetStatus();
            }
            catch (Exception ex) { return Failure(ex); }
        }

        public object Get(GetUpdateStatus request)
        {
            try { return Plugin.Instance.Updater.GetStatus(); }
            catch (Exception ex) { return Failure(ex); }
        }

        public async Task<object> Post(CheckPluginUpdate request)
        {
            try { return await Plugin.Instance.Updater.CheckAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { return Failure(ex); }
        }

        public async Task<object> Post(InstallPluginUpdate request)
        {
            try { return await Plugin.Instance.Updater.InstallAsync(request.ExpectedVersion, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { return Failure(ex); }
        }

        private static UpdateStatus Failure(Exception ex)
        {
            return new UpdateStatus
            {
                Success = false,
                Message = "更新操作失败：" + ex.Message,
                RepositoryUrl = PluginUpdater.Repository
            };
        }
    }
}
