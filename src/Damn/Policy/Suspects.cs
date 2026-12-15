using System;
using System.Collections.Generic;
using System.Linq;
using Damn.Audio;

namespace Damn.Policy
{
    /// <summary>A process that might have made a change, with the reasons we suspect it.</summary>
    public sealed class Suspect
    {
        public string Name;
        public int ProcessId;
        public readonly List<string> Reasons = new List<string>();
        public int Score;
    }

    public sealed class RecentStart
    {
        public string Name;
        public int ProcessId;
        public int ParentProcessId; // 0 = unknown
        public DateTime StartedAt;
    }

    public sealed class StreamHolder
    {
        public string Name;
        public int ProcessId;
        public bool Active;
    }

    /// <summary>Builds and formats the suspect list for a log line. Pure logic, no Windows calls.</summary>
    public static class SuspectList
    {
        public static readonly TimeSpan RecentStartWindow = TimeSpan.FromSeconds(60);
        public const int MaxRecentStarts = 3;

        public static List<Suspect> Build(
            EDataFlow flow,
            IEnumerable<StreamHolder> streams,
            string foregroundName, int foregroundPid,
            IEnumerable<RecentStart> recentStarts,
            DateTime now,
            int ownPid)
        {
            var byPid = new Dictionary<int, Suspect>();
            Suspect Get(int pid, string name)
            {
                if (!byPid.TryGetValue(pid, out var s))
                    byPid[pid] = s = new Suspect { ProcessId = pid, Name = name };
                return s;
            }

            var streamWord = flow == EDataFlow.Capture ? "mic" : "playback";
            foreach (var st in streams ?? Enumerable.Empty<StreamHolder>())
            {
                if (st.ProcessId == ownPid || st.ProcessId == 0) continue;
                var s = Get(st.ProcessId, st.Name);
                s.Reasons.Add(st.Active ? $"{streamWord} stream active" : $"{streamWord} stream open");
                s.Score += st.Active ? 40 : 20;
            }

            if (foregroundPid > 0 && foregroundPid != ownPid && !string.IsNullOrEmpty(foregroundName))
            {
                var s = Get(foregroundPid, foregroundName);
                s.Reasons.Add("foreground");
                s.Score += 15;
            }

            // Recently started processes are weak evidence (browsers spawn helpers all the time), so they rank below
            // stream holders and the foreground app, and only the few most recent ones are listed on their own.
            var recent = (recentStarts ?? Enumerable.Empty<RecentStart>())
                .Where(rs => rs.ProcessId != ownPid && now - rs.StartedAt >= TimeSpan.Zero && now - rs.StartedAt <= RecentStartWindow)
                .OrderByDescending(rs => rs.StartedAt)
                .ToList();
            var standalone = 0;
            foreach (var rs in recent)
            {
                var alreadySuspect = byPid.ContainsKey(rs.ProcessId);
                if (!alreadySuspect && standalone >= MaxRecentStarts) continue;
                if (!alreadySuspect) standalone++;
                var age = now - rs.StartedAt;
                var s = Get(rs.ProcessId, rs.Name);
                s.Reasons.Add($"started {Math.Max(0, (int)age.TotalSeconds)}s ago");
                s.Score += age < TimeSpan.FromSeconds(10) ? 8 : 4;
            }

            return byPid.Values
                .OrderByDescending(s => s.Score)
                .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static string Format(IReadOnlyList<Suspect> suspects, int max = 6)
        {
            if (suspects == null || suspects.Count == 0) return "suspects: none found";
            var parts = suspects.Take(max).Select(s => $"{ExeName(s.Name)} (pid {s.ProcessId}, {string.Join(", ", s.Reasons)})");
            var more = suspects.Count > max ? $", +{suspects.Count - max} more" : "";
            return $"suspects: [{string.Join(", ", parts)}{more}]";
        }

        /// <summary>Short form for notifications: "Discord.exe, chrome.exe".</summary>
        public static string ShortNames(IReadOnlyList<Suspect> suspects, int max = 3)
        {
            if (suspects == null || suspects.Count == 0) return "unknown";
            return string.Join(", ", suspects.Take(max).Select(s => ExeName(s.Name)));
        }

        private static string ExeName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "?";
            return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe";
        }
    }
}
