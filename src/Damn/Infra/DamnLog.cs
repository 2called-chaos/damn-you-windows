using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Damn.Infra
{
    /// <summary>Plain-text log: one readable line per event, appended to damn.log and kept in memory for the log window.</summary>
    public sealed class DamnLog
    {
        private const long MaxBytes = 5 * 1024 * 1024;
        private const int MemoryLines = 2000;

        private readonly object _lock = new object();
        private readonly string _path;
        private readonly LinkedList<string> _recent = new LinkedList<string>();

        public event Action<string> LineAdded;

        public DamnLog(string path)
        {
            _path = path;
        }

        public string FilePath => _path;

        public void Write(string message)
        {
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}";
            lock (_lock)
            {
                _recent.AddLast(line);
                while (_recent.Count > MemoryLines) _recent.RemoveFirst();
                try
                {
                    RotateIfNeeded();
                    using (var fs = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                    using (var w = new StreamWriter(fs, new UTF8Encoding(false)))
                        w.WriteLine(line);
                }
                catch
                {
                    // Logging must never take the app down. The in-memory copy still shows it.
                }
            }
            LineAdded?.Invoke(line);
        }

        public string[] Recent()
        {
            lock (_lock)
            {
                var arr = new string[_recent.Count];
                _recent.CopyTo(arr, 0);
                return arr;
            }
        }

        private void RotateIfNeeded()
        {
            var info = new FileInfo(_path);
            if (!info.Exists || info.Length < MaxBytes) return;
            var old = _path + ".1";
            if (File.Exists(old)) File.Delete(old);
            File.Move(_path, old);
        }
    }
}
