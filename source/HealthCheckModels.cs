using System;
using System.Collections.Generic;

namespace EmbyAutoAllow
{
    public sealed class HealthCheckState
    {
        public int SchemaVersion { get; set; } = 2;
        public string Status { get; set; } = "Idle";
        public string TargetLibraryId { get; set; }
        public bool AutomaticRecheck { get; set; }
        public string ScanId { get; set; }
        public DateTime? StartedUtc { get; set; }
        public DateTime? UpdatedUtc { get; set; }
        public DateTime? CompletedUtc { get; set; }
        public string CurrentLibraryId { get; set; }
        public string CurrentLibraryName { get; set; }
        public int CurrentLibraryScanned { get; set; }
        public int CurrentLibraryTotal { get; set; }
        public int ScannedFiles { get; set; }
        public int TotalFiles { get; set; }
        public double ProgressPercent { get; set; }
        public string Message { get; set; }
        public List<HealthLibrarySummary> Libraries { get; set; } = new List<HealthLibrarySummary>();
        public List<HealthIssueItem> Issues { get; set; } = new List<HealthIssueItem>();
    }

    public sealed class HealthLibrarySummary
    {
        // Read-only compatibility marker: expanded v3 snapshots cannot be resumed as video-only scans.
        public int ReportVersion { get; set; }
        public string LibraryId { get; set; }
        public string LibraryName { get; set; }
        public int TotalFiles { get; set; }
        public int ScannedFiles { get; set; }
        public int MissingPrimaryImage { get; set; }
        public int MissingVideoMediaInfo { get; set; }
        public int MissingBoth { get; set; }
        public double MissingPrimaryImagePercent { get; set; }
        public double MissingVideoMediaInfoPercent { get; set; }
        public double MissingBothPercent { get; set; }
        public string RevisionId { get; set; }
        public bool HasSnapshot { get; set; }
        public int SnapshotCount { get; set; }
        public int NextIndex { get; set; }
        public int ChunkCount { get; set; }
        public List<HealthChunkIndex> Chunks { get; set; } = new List<HealthChunkIndex>();
        public bool Completed { get; set; }
    }

    public sealed class HealthIssueItem
    {
        public long ItemId { get; set; }
        public string LibraryId { get; set; }
        public string LibraryName { get; set; }
        public string Name { get; set; }
        public string Path { get; set; }
        public string ItemType { get; set; }
        public string SeriesName { get; set; }
        public string TmdbId { get; set; }
        public int? SeasonNumber { get; set; }
        public int? EpisodeNumber { get; set; }
        public int? EpisodeEndNumber { get; set; }
        public bool MissingPrimaryImage { get; set; }
        public bool MissingVideoMediaInfo { get; set; }
        public string VideoCodec { get; set; }
        public int? Width { get; set; }
        public int? Height { get; set; }
    }

    public sealed class HealthCheckStatus
    {
        public bool AutomaticRecheck { get; set; }
        public string AutoRecheckState { get; set; }
        public string AutoRecheckMessage { get; set; }
        public int AutoRecheckPending { get; set; }
        public string Status { get; set; }
        public string TargetLibraryId { get; set; }
        public string ScanId { get; set; }
        public DateTime? StartedUtc { get; set; }
        public DateTime? UpdatedUtc { get; set; }
        public DateTime? CompletedUtc { get; set; }
        public string CurrentLibraryId { get; set; }
        public string CurrentLibraryName { get; set; }
        public int CurrentLibraryScanned { get; set; }
        public int CurrentLibraryTotal { get; set; }
        public int ScannedFiles { get; set; }
        public int TotalFiles { get; set; }
        public double ProgressPercent { get; set; }
        public string Message { get; set; }
        public int IssueCount { get; set; }
        public List<HealthLibrarySummary> Libraries { get; set; }
    }

    public sealed class HealthChunkIndex
    {
        public int All { get; set; }
        public int Image { get; set; }
        public int Media { get; set; }
        public int Both { get; set; }
    }

    public sealed class HealthIssueChunk
    {
        public int NextIndex { get; set; }
        public List<HealthIssueItem> Items { get; set; } = new List<HealthIssueItem>();
    }

    public sealed class HealthIssuePage
    {
        public int TotalRecordCount { get; set; }
        public int StartIndex { get; set; }
        public int Limit { get; set; }
        public List<HealthIssueItem> Items { get; set; }
    }
}
