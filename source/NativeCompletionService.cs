using System;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace EmbyAutoAllow
{
    public sealed class NativeCompletionStatus
    {
        public string State { get; set; }
        public string Message { get; set; }
        public string Notice { get; set; }
        public bool Running { get; set; }
        public double? Progress { get; set; }
        public string[] LibraryIds { get; set; } = Array.Empty<string>();
        public string[] LibraryNames { get; set; } = Array.Empty<string>();
        public string[] RunningTasks { get; set; } = Array.Empty<string>();
    }

    [Route("/EmbyAutoAllow/Completion/Status", "GET")]
    public sealed class GetNativeCompletionStatus : IReturn<NativeCompletionStatus> { }

    [Route("/EmbyAutoAllow/Completion/Start", "POST")]
    public sealed class StartNativeCompletion : IReturn<NativeCompletionStatus>
    {
        // Retained for compatibility with an older page; the server no longer changes Pro's scope.
        public string LibraryIds { get; set; }
        // Reject obsolete clients instead of accidentally starting a different task.
        public string TaskKind { get; set; }
    }

    [Authenticated(Roles = "Admin")]
    public sealed class NativeCompletionService : IService
    {
        public object Get(GetNativeCompletionStatus request) => Manager.GetStatus();
        public object Post(StartNativeCompletion request)
        {
            if (!string.IsNullOrWhiteSpace(request.TaskKind) && !string.Equals(request.TaskKind.Trim(), "media", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("元数据和演员补齐已移除，仅支持封面和媒体信息。请刷新插件页面。");
            var manager = Manager;
            try { return manager.Start(null); }
            catch (InvalidOperationException ex) { return manager.RejectStart(ex.GetBaseException().Message); }
        }
        private static NativeCompletionManager Manager => EntryPoint.Current?.Completion ??
            throw new InvalidOperationException("神医任务联动尚未完成启动。");
    }
}
