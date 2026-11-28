using System;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace EmbyAutoAllow
{
    [Route("/EmbyAutoAllow/PosterRepair/Status", "GET")]
    public sealed class PosterRepairStatusRequest : IReturn<PosterRepairReport>
    { public int StartIndex { get; set; } public int Limit { get; set; } = 100; }
    [Route("/EmbyAutoAllow/PosterRepair/Scan", "POST")]
    public sealed class PosterRepairScan : IReturn<PosterRepairReport> { }
    [Route("/EmbyAutoAllow/PosterRepair/Execute", "POST")]
    public sealed class PosterRepairExecute : IReturn<PosterRepairReport>
    { public string ScanId { get; set; } public long[] ItemIds { get; set; } public long[] ConfirmScreenshotIds { get; set; } }
    [Route("/EmbyAutoAllow/PosterRepair/Cancel", "POST")]
    public sealed class PosterRepairCancel : IReturn<PosterRepairReport> { }
    [Authenticated(Roles = "Admin")]
    public sealed class PosterRepairService : IService
    {
        private static PosterRepairManager Manager => EntryPoint.Current?.PosterRepair ?? throw new InvalidOperationException("插件尚未启动。");
        public object Get(PosterRepairStatusRequest r) => Manager.Status(r.StartIndex, r.Limit);
        public object Post(PosterRepairScan r) { EntryPoint.Current.EnsureNotRestarting(); return Manager.Scan(); }
        public object Post(PosterRepairExecute r) { EntryPoint.Current.EnsureNotRestarting(); return Manager.Execute(r.ScanId, r.ItemIds, r.ConfirmScreenshotIds); }
        public object Post(PosterRepairCancel r) => Manager.Cancel();
    }
}
