using System;
using System.Collections.Generic;

namespace Damn.Policy
{
    /// <summary>
    /// Counts reverts per setting. When something keeps pushing back (e.g. an app's automatic gain control),
    /// DAMN stops fighting instead of producing an endless volume tug-of-war.
    /// </summary>
    public sealed class FightDetector
    {
        private readonly int _threshold;
        private readonly TimeSpan _window;
        private readonly Dictionary<string, Queue<DateTime>> _reverts = new Dictionary<string, Queue<DateTime>>();

        public FightDetector(int threshold = 5, TimeSpan? window = null)
        {
            _threshold = threshold;
            _window = window ?? TimeSpan.FromSeconds(10);
        }

        public int Threshold => _threshold;
        public TimeSpan Window => _window;

        /// <summary>Records one revert. Returns true if this revert hit the threshold (time to give up).</summary>
        public bool RecordRevert(string key, DateTime now)
        {
            if (!_reverts.TryGetValue(key, out var queue))
                _reverts[key] = queue = new Queue<DateTime>();

            queue.Enqueue(now);
            while (queue.Count > 0 && now - queue.Peek() > _window) queue.Dequeue();
            return queue.Count >= _threshold;
        }

        public void Reset(string key) => _reverts.Remove(key);
    }
}
