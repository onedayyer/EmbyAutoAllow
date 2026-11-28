using System;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace EmbyAutoAllow
{
    [Route("/EmbyAutoAllow/Health/Status", "GET")]
    public sealed class GetHealthCheckStatus : IReturn<HealthCheckStatus> { }

    [Route("/EmbyAutoAllow/Health/Start", "POST")]
    public sealed class StartHealthCheck : IReturn<HealthCheckStatus>
    {
        public bool Resume { get; set; }
        public string LibraryId { get; set; }
    }

    [Route("/EmbyAutoAllow/Health/Cancel", "POST")]
    public sealed class CancelHealthCheck : IReturn<HealthCheckStatus> { }

    [Route("/EmbyAutoAllow/Health/Issues", "GET")]
    public sealed class GetHealthIssues : IReturn<HealthIssuePage>
    {
        public string LibraryId { get; set; }
        public string Filter { get; set; }
        public int StartIndex { get; set; }
        public int Limit { get; set; }
    }

    [Authenticated(Roles = "Admin")]
    public sealed class HealthCheckService : IService
    {
        public object Get(GetHealthCheckStatus request)
        {
            return Manager.GetStatus();
        }

        public object Get(GetHealthIssues request)
        {
            return Manager.GetIssues(request.LibraryId, request.Filter, request.StartIndex, request.Limit);
        }

        public object Post(StartHealthCheck request)
        {
            EntryPoint.Current?.EnsureNotRestarting();
            return Manager.StartBackground(request.Resume, request.LibraryId);
        }

        public object Post(CancelHealthCheck request)
        {
            return Manager.Cancel();
        }

        private static HealthCheckManager Manager => EntryPoint.Current?.HealthCheck ??
            throw new InvalidOperationException("媒体健康检查尚未完成启动。");
    }
}
