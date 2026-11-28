using MediaBrowser.Model.Plugins;

namespace EmbyAutoAllow
{
    public class PluginConfiguration : BasePluginConfiguration
    {
        public bool Enabled { get; set; } = true;

        public bool AutoCheckUpdates { get; set; } = false;
        public bool AutoRestartAfterUpdate { get; set; } = false;

        public bool ShowInAdvancedMenu { get; set; } = true;

        public string TargetLibraryNames { get; set; } = string.Empty;

        public string TargetLibraryIds { get; set; } = string.Empty;

        public string EmbyApiKey { get; set; } = string.Empty;
        public string PosterRepairLibraryIds { get; set; } = string.Empty;

        public int DebounceSeconds { get; set; } = 30;

        public int ScanIdleSeconds { get; set; } = 15;
        public int CatchupWaitMinutes { get; set; } = 10;

        public int MaxBatchSize { get; set; } = 500;

        public bool RefreshImages { get; set; } = true;

        public bool ReplaceExistingImages { get; set; } = false;

        public bool RecoveryNeeded { get; set; } = false;
    }
}
