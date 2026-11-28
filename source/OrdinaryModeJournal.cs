using System;
using System.IO;
using System.Text;
using MediaBrowser.Model.Serialization;

namespace EmbyAutoAllow
{
    public sealed class OrdinaryModeRecord
    {
        public int SchemaVersion { get; set; } = 1;
        public bool Pending { get; set; }
    }

    // Independent of dashboard configuration saves and of manual God task scope recovery.
    internal sealed class OrdinaryModeJournal
    {
        private readonly string _path;
        private readonly IJsonSerializer _json;
        internal bool Pending { get; private set; }
        internal OrdinaryModeJournal(string directory, IJsonSerializer json)
        {
            _path = Path.Combine(directory, "EmbyAutoAllow-ordinary-mode.json"); _json = json;
            if (!File.Exists(_path)) return;
            try
            {
                var record = json.DeserializeFromFile<OrdinaryModeRecord>(_path);
                Pending = record == null || record.SchemaVersion != 1 || record.Pending;
            }
            catch { Pending = true; } // Conservative recovery: block before doing any new work.
        }
        internal void Write(bool pending)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path));
            var temp = _path + ".tmp";
            var bytes = Encoding.UTF8.GetBytes(_json.SerializeToString(new OrdinaryModeRecord { Pending = pending }));
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
            if (File.Exists(_path)) File.Replace(temp, _path, null); else File.Move(temp, _path);
            Pending = pending;
        }
    }
}
