using System;
using System.IO;
using System.Text;
using MediaBrowser.Model.Serialization;

namespace EmbyAutoAllow
{
    public sealed class NativeScopeRecord
    {
        public int SchemaVersion { get; set; } = 1;
        public bool Pending { get; set; }
        public bool ApplyVerified { get; set; }
        public bool RestoreBlockedMode { get; set; }
        public string OriginalScope { get; set; }
        public string TemporaryScope { get; set; }
    }

    // Commit the recovery record before changing Pro's live settings.
    internal sealed class NativeScopeJournal
    {
        private readonly string _path;
        private readonly IJsonSerializer _json;
        internal NativeScopeRecord Record { get; private set; } = new NativeScopeRecord();
        internal string LoadError { get; private set; }
        internal bool Pending => LoadError != null || Record.Pending;

        internal NativeScopeJournal(string directory = null, IJsonSerializer json = null)
        {
            if (directory == null) return; // In-memory fixture only; production always supplies a directory.
            _path = Path.Combine(directory, "EmbyAutoAllow-native-scope.json"); _json = json;
            try
            {
                if (!File.Exists(_path)) return;
                Record = _json.DeserializeFromFile<NativeScopeRecord>(_path);
                if (Record == null || Record.SchemaVersion != 1 || Record.Pending &&
                    (Record.OriginalScope == null || string.IsNullOrWhiteSpace(Record.TemporaryScope)))
                    throw new InvalidDataException("神医媒体库范围恢复记录无效。");
            }
            catch (Exception ex) { LoadError = ex.Message; }
        }

        internal void Begin(string original, string temporary)
        {
            if (Pending) throw new InvalidOperationException("上次神医媒体库范围尚未恢复，请稍后重试。");
            Write(new NativeScopeRecord { Pending = true, OriginalScope = original, TemporaryScope = temporary });
        }
        internal void Complete() => Write(new NativeScopeRecord());
        internal void MarkApplied() => Write(new NativeScopeRecord { Pending = true, ApplyVerified = true,
            OriginalScope = Record.OriginalScope, TemporaryScope = Record.TemporaryScope,
            RestoreBlockedMode = Record.RestoreBlockedMode });
        internal void RequireBlockedRestore() => Write(new NativeScopeRecord { Pending = true, ApplyVerified = Record.ApplyVerified,
            OriginalScope = Record.OriginalScope, TemporaryScope = Record.TemporaryScope, RestoreBlockedMode = true });
        private void Write(NativeScopeRecord next)
        {
            if (LoadError != null) throw new InvalidOperationException(LoadError);
            if (_path != null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path));
                var temp = _path + ".tmp";
                var bytes = Encoding.UTF8.GetBytes(_json.SerializeToString(next));
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
                if (File.Exists(_path)) File.Replace(temp, _path, null); else File.Move(temp, _path);
            }
            Record = next;
        }
    }
}
