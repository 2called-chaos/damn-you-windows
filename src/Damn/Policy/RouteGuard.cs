using System;
using System.Collections.Generic;
using System.Linq;
using Damn.Audio;

namespace Damn.Policy
{
    public enum RouteAction
    {
        None,
        /// <summary>Switch the app's saved device to default and back, so it reopens its stream on the saved one.</summary>
        Flip,
        /// <summary>After one or more flips the app now plays on its saved device.</summary>
        Fixed,
        /// <summary>Flipping didn't help; stop trying for this process.</summary>
        GiveUp,
    }

    public struct RouteDecision
    {
        public RouteAction Action;
        public int Attempt;
    }

    /// <summary>What one scan saw for one process and direction (playback or recording).</summary>
    public struct RouteObservation
    {
        public int ProcessId;
        public EDataFlow Flow;
        /// <summary>Device Windows has saved for the app; null when it follows the default.</summary>
        public string SavedId;
        /// <summary>Devices the app has an active stream on.</summary>
        public ICollection<string> ActiveOn;
        /// <summary>The current default devices for this direction (any role).</summary>
        public ICollection<string> Defaults;
    }

    /// <summary>
    /// Games often ignore the device saved for them in Windows Settings and play on the default instead,
    /// while Settings still shows the saved one. Switching the saved device away and back makes them reopen
    /// their stream on the right device. This decides when to do that.
    ///
    /// Mismatch: the app has a saved device, is actively playing on a default device, and has no active
    /// stream on its saved device. An app that plays on its saved device and also on another one (voice chat
    /// following the communications device, say) is left alone.
    /// </summary>
    public sealed class RouteGuard
    {
        public static readonly TimeSpan DefaultGrace = TimeSpan.FromSeconds(3);
        public static readonly TimeSpan DefaultRetry = TimeSpan.FromSeconds(8);
        public const int DefaultMaxAttempts = 3;

        private sealed class State
        {
            public DateTime? MismatchSince;
            public int Attempts;
            public DateTime LastFlip;
            public bool GaveUp;
        }

        private readonly TimeSpan _grace;
        private readonly TimeSpan _retry;
        private readonly int _maxAttempts;
        private readonly Dictionary<(int, EDataFlow), State> _states = new Dictionary<(int, EDataFlow), State>();

        public RouteGuard(TimeSpan? grace = null, TimeSpan? retry = null, int maxAttempts = DefaultMaxAttempts)
        {
            _grace = grace ?? DefaultGrace;
            _retry = retry ?? DefaultRetry;
            _maxAttempts = maxAttempts;
        }

        public int MaxAttempts => _maxAttempts;

        public static bool IsMismatch(RouteObservation o)
        {
            if (o.SavedId == null || o.ActiveOn == null || o.ActiveOn.Count == 0) return false;
            if (o.ActiveOn.Contains(o.SavedId)) return false;
            return o.Defaults != null && o.ActiveOn.Any(id => id != o.SavedId && o.Defaults.Contains(id));
        }

        public RouteDecision Evaluate(RouteObservation o, bool paused, DateTime now)
        {
            var key = (o.ProcessId, o.Flow);
            if (o.SavedId == null)
            {
                _states.Remove(key);
                return default;
            }

            _states.TryGetValue(key, out var s);
            if (!IsMismatch(o))
            {
                if (s == null) return default;
                s.MismatchSince = null;
                // Only call it fixed once the app is actually playing on the saved device.
                if (s.Attempts > 0 && !s.GaveUp && o.ActiveOn != null && o.ActiveOn.Contains(o.SavedId))
                {
                    var attempts = s.Attempts;
                    s.Attempts = 0;
                    return new RouteDecision { Action = RouteAction.Fixed, Attempt = attempts };
                }
                return default;
            }

            if (s == null) _states[key] = s = new State();
            if (s.GaveUp || paused) return default;
            if (s.MismatchSince == null) s.MismatchSince = now;
            if (now - s.MismatchSince.Value < _grace) return default;
            if (s.Attempts > 0 && now - s.LastFlip < _retry) return default;
            if (s.Attempts >= _maxAttempts)
            {
                s.GaveUp = true;
                return new RouteDecision { Action = RouteAction.GiveUp, Attempt = s.Attempts };
            }
            s.Attempts++;
            s.LastFlip = now;
            return new RouteDecision { Action = RouteAction.Flip, Attempt = s.Attempts };
        }

        /// <summary>Forget processes that are gone (pids get reused).</summary>
        public void Prune(ICollection<int> livePids)
        {
            foreach (var key in _states.Keys.Where(k => !livePids.Contains(k.Item1)).ToList()) _states.Remove(key);
        }

        public void Forget(int pid)
        {
            foreach (var key in _states.Keys.Where(k => k.Item1 == pid).ToList()) _states.Remove(key);
        }

        /// <summary>Processes with a mismatch or a flip in progress: keep checking them even when they stop playing on a default device.</summary>
        public List<(int Pid, EDataFlow Flow)> Tracked => _states.Keys.ToList();

        /// <summary>
        /// Compares two registry readings. Returns the exe paths (after the volume, lower case) that lost a saved
        /// route, and those that gained one. A path that only moved (lost under one volume number, gained under
        /// another) counts as gained.
        /// </summary>
        public static (HashSet<string> Removed, HashSet<string> Added) DiffRegistry(IEnumerable<SavedRoute> before, IEnumerable<SavedRoute> after)
        {
            string Key(SavedRoute r) => $"{r.NativePath}|{(int)r.Flow}|{(int)r.Role}".ToLowerInvariant();
            string Tail(SavedRoute r) => AppRouting.PathTail(r.NativePath)?.ToLowerInvariant();
            var b = before.GroupBy(Key).ToDictionary(g => g.Key, g => Tail(g.First()));
            var a = after.GroupBy(Key).ToDictionary(g => g.Key, g => Tail(g.First()));
            var added = new HashSet<string>(a.Where(x => !b.ContainsKey(x.Key) && x.Value != null).Select(x => x.Value));
            var removed = new HashSet<string>(b.Where(x => !a.ContainsKey(x.Key) && x.Value != null && !added.Contains(x.Value)).Select(x => x.Value));
            return (removed, added);
        }

        public bool HasGivenUp(int pid, EDataFlow flow) => _states.TryGetValue((pid, flow), out var s) && s.GaveUp;

        /// <summary>Picks the saved route to put back for an exe whose route Windows lost because the volume number
        /// in its path changed: same path after the volume, newest entry wins. Null if there is none.</summary>
        public static List<SavedRoute> PickLostRoutes(IEnumerable<SavedRoute> registry, string nativePath, EDataFlow flow)
        {
            var tail = AppRouting.PathTail(nativePath);
            if (tail == null) return new List<SavedRoute>();
            var candidates = registry
                .Where(r => r.Flow == flow && string.Equals(AppRouting.PathTail(r.NativePath), tail, StringComparison.OrdinalIgnoreCase))
                .ToList();
            // An entry for the exact current path means Windows has the route: nothing was lost.
            if (candidates.Any(r => string.Equals(r.NativePath, nativePath, StringComparison.OrdinalIgnoreCase)))
                return new List<SavedRoute>();
            var newest = candidates.OrderByDescending(r => r.Written).FirstOrDefault();
            if (newest == null) return new List<SavedRoute>();
            return candidates.Where(r => string.Equals(r.NativePath, newest.NativePath, StringComparison.OrdinalIgnoreCase))
                .GroupBy(r => r.Role).Select(g => g.First()).ToList();
        }
    }
}
