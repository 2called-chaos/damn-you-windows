using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Threading;
using Damn.Policy;

namespace Damn.Infra
{
    /// <summary>
    /// Remembers recently started processes so a short-lived helper (a script, a scheduled task, a vendor tool)
    /// that changes a setting and exits still shows up as a suspect.
    /// Elevated: uses the WMI process start trace, which catches even very short-lived processes.
    /// Not elevated: polls the process list once a second.
    /// </summary>
    public sealed class ProcessTracker : IDisposable
    {
        private static readonly TimeSpan Keep = TimeSpan.FromMinutes(2);

        private readonly object _lock = new object();
        private readonly List<RecentStart> _starts = new List<RecentStart>();
        private readonly HashSet<int> _known = new HashSet<int>();
        private ManagementEventWatcher _watcher;
        private Timer _timer;

        public string Mode { get; private set; }

        public void Start()
        {
            if (Foreground.IsElevated() && TryStartTrace()) return;
            StartPolling();
        }

        public List<RecentStart> Snapshot()
        {
            lock (_lock) return _starts.ToList();
        }

        private bool TryStartTrace()
        {
            try
            {
                _watcher = new ManagementEventWatcher(new WqlEventQuery("SELECT ProcessID, ParentProcessID, ProcessName FROM Win32_ProcessStartTrace"));
                _watcher.EventArrived += (s, e) =>
                {
                    try
                    {
                        var ev = e.NewEvent;
                        Add(new RecentStart
                        {
                            ProcessId = Convert.ToInt32(ev["ProcessID"]),
                            ParentProcessId = Convert.ToInt32(ev["ParentProcessID"]),
                            Name = Convert.ToString(ev["ProcessName"]),
                            StartedAt = DateTime.Now,
                        });
                    }
                    catch
                    {
                    }
                };
                _watcher.Start();
                Mode = "WMI process start trace (catches short-lived processes)";
                return true;
            }
            catch
            {
                _watcher?.Dispose();
                _watcher = null;
                return false;
            }
        }

        private void StartPolling()
        {
            foreach (var p in Process.GetProcesses())
            {
                _known.Add(p.Id);
                p.Dispose();
            }
            _timer = new Timer(_ => Poll(), null, 1000, 1000);
            Mode = "polling every second (run DAMN as admin to also catch very short-lived processes)";
        }

        private void Poll()
        {
            try
            {
                var now = DateTime.Now;
                var seen = new HashSet<int>();
                foreach (var p in Process.GetProcesses())
                {
                    seen.Add(p.Id);
                    if (!_known.Contains(p.Id))
                    {
                        _known.Add(p.Id);
                        Add(new RecentStart { ProcessId = p.Id, Name = p.ProcessName, StartedAt = now });
                    }
                    p.Dispose();
                }
                _known.IntersectWith(seen);
            }
            catch
            {
            }
        }

        private void Add(RecentStart start)
        {
            lock (_lock)
            {
                _starts.Add(start);
                var cutoff = DateTime.Now - Keep;
                _starts.RemoveAll(s => s.StartedAt < cutoff);
            }
        }

        public void Dispose()
        {
            _timer?.Dispose();
            try { _watcher?.Stop(); } catch { }
            _watcher?.Dispose();
        }
    }
}
