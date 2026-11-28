using System;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace EmbyAutoAllow
{
    public sealed class FailedMediaStatus
    {
        public long ItemId { get; set; }
        public string LibraryId { get; set; }
        public string LibraryName { get; set; }
        public string Name { get; set; }
        public string Reason { get; set; }
    }
    public sealed class PendingLibraryStatus
    {
        public string LibraryId { get; set; }
        public string LibraryName { get; set; }
        public int PendingCount { get; set; }
        public int StoppedCount { get; set; }
        public int MissingPrimaryImage { get; set; }
        public int MissingMediaInfo { get; set; }
        public int UnverifiedCount { get; set; }
        public int TaskTimeCount { get; set; }
        public string WaitingReason { get; set; }
        public int ReadyCount { get; set; }
        public int RetryCount { get; set; }
        public DateTime? NextRetryUtc { get; set; }
        public DateTime? LastAttemptUtc { get; set; }
        public bool? LastAttemptAllowed { get; set; }
        public DateTime? CatchupWaitUntilUtc { get; set; }
        public int NativeSubmittedCount { get; set; }
        public DateTime? NativeSubmittedUtc { get; set; }
    }

    public sealed class ProcessingStatus
    {
        public bool Enabled { get; set; }
        public string State { get; set; }
        public string Message { get; set; }
        public int PendingCount { get; set; }
        public int StoppedCount { get; set; }
        public int DelayedCount { get; set; }
        public int DeferredCount { get; set; }
        public string DeferredMessage { get; set; }
        public int RestoredCount { get; set; }
        public long? CurrentItemId { get; set; }
        public string CurrentItemName { get; set; }
        public int RetryNumber { get; set; }
        public string LastFailure { get; set; }
        public string QueueError { get; set; }
        public string RecoveryNotice { get; set; }
        public string[] RunningStrmTasks { get; set; }
        public bool RecoveryNeeded { get; set; }
        public RuntimeTaskStatus Runtime { get; set; }
        public AutoRestartStatus AutoRestart { get; set; }
        public PendingLibraryStatus[] Libraries { get; set; } = Array.Empty<PendingLibraryStatus>();
        public FailedMediaStatus[] Failures { get; set; } = Array.Empty<FailedMediaStatus>();
    }

    [Route("/EmbyAutoAllow/Processing/Status", "GET")]
    public sealed class GetProcessingStatus : IReturn<ProcessingStatus> { }

    [Route("/EmbyAutoAllow/Processing/Retry", "POST")]
    public sealed class RetryStoppedProcessing : IReturn<ProcessingStatus>
    { public string LibraryId { get; set; } }

    [Authenticated(Roles = "Admin")]
    public sealed class ProcessingService : IService
    {
        public object Get(GetProcessingStatus request) => EntryPoint.Current?.GetProcessingStatus() ??
            throw new InvalidOperationException("新入库处理尚未完成启动。");
        public object Post(RetryStoppedProcessing request) => EntryPoint.Current?.RetryStoppedLibrary(request.LibraryId) ??
            throw new InvalidOperationException("新入库处理尚未完成启动。");
    }
}
