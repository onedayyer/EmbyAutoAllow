using System;
using System.Collections;
using MediaBrowser.Controller.Entities;

namespace EmbyAutoAllow
{
    // Reads Emby's saved identity only. Never refreshes providers or opens a media file.
    internal static class HealthMediaIdentity
    {
        private static object Read(object item, string name)
        {
            try { return item?.GetType().GetProperty(name)?.GetValue(item); }
            catch { return null; } // One unavailable parent must not hide the saved episode number/title.
        }
        private static string Text(object item, string name) => Read(item, name) as string;
        private static int? Number(object item, string name) => Read(item, name) is int value ? value : (int?)null;
        private static string Tmdb(object item)
        {
            var ids = Read(item, "ProviderIds") as IEnumerable;
            if (ids == null) return null;
            foreach (var entry in ids)
                if (string.Equals(Text(entry, "Key"), "Tmdb", StringComparison.OrdinalIgnoreCase))
                    return Text(entry, "Value");
            return null;
        }

        internal static void Fill(HealthIssueItem issue, BaseItem item)
        {
            if (item == null) return;
            issue.Name = item.Name;
            issue.ItemType = item.GetType().Name;
            if (issue.ItemType == "Episode")
            {
                var series = Read(item, "Series");
                issue.SeriesName = Text(series, "Name") ?? Text(item, "SeriesName");
                // An episode's TMDB id is not the series id; never substitute it.
                issue.TmdbId = Tmdb(series);
                issue.SeasonNumber = Number(item, "ParentIndexNumber");
                issue.EpisodeNumber = Number(item, "IndexNumber");
                issue.EpisodeEndNumber = Number(item, "IndexNumberEnd");
            }
            else
            {
                issue.SeriesName = null;
                issue.TmdbId = Tmdb(item);
                issue.SeasonNumber = issue.EpisodeNumber = issue.EpisodeEndNumber = null;
            }
        }
    }
}
