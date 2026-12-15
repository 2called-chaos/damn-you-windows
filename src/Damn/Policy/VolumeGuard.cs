using System;
using System.Collections.Generic;
using Damn.Audio;

namespace Damn.Policy
{
    public enum VolumeAction
    {
        /// <summary>Nothing to do: our own change, or no real difference.</summary>
        None,
        /// <summary>You changed it (e.g. via the Sound panel). New value is pinned.</summary>
        AcceptedUser,
        /// <summary>Protection is paused. New value is pinned.</summary>
        AcceptedPaused,
        /// <summary>Device is not locked. Change is only logged.</summary>
        LoggedUnlocked,
        /// <summary>DAMN gave up on this setting earlier. Change is only logged.</summary>
        LoggedStoodDown,
        /// <summary>Put the pinned value back.</summary>
        Revert,
        /// <summary>Too many reverts in a short time: stop fighting and tell the user.</summary>
        StandDown,
    }

    public struct VolumeDecision
    {
        public VolumeAction Action;
        public VolumeState Previous; // last value seen before this change
        public VolumeState Pinned;   // value DAMN wants (restore target)
    }

    /// <summary>Per-device "lock" state machine for volume level and mute.</summary>
    public sealed class VolumeGuard
    {
        private sealed class Pin
        {
            public VolumeState Pinned;
            public VolumeState LastSeen;
            public bool StoodDown;
        }

        private readonly Dictionary<string, Pin> _pins = new Dictionary<string, Pin>();
        private readonly FightDetector _fights;

        public VolumeGuard(FightDetector fights)
        {
            _fights = fights;
        }

        /// <summary>Pins a value (at startup, device arrival, or when you set it explicitly). Also re-arms the setting.</summary>
        public void SetPin(string deviceId, VolumeState state)
        {
            _pins[deviceId] = new Pin { Pinned = state, LastSeen = state };
            _fights.Reset(deviceId);
        }

        public void Remove(string deviceId)
        {
            _pins.Remove(deviceId);
            _fights.Reset(deviceId);
        }

        public bool TryGetPin(string deviceId, out VolumeState pinned)
        {
            if (_pins.TryGetValue(deviceId, out var pin))
            {
                pinned = pin.Pinned;
                return true;
            }
            pinned = default;
            return false;
        }

        public bool IsStoodDown(string deviceId) => _pins.TryGetValue(deviceId, out var pin) && pin.StoodDown;

        /// <summary>Stop standing down: DAMN protects the setting again. Returns the value to restore.</summary>
        public VolumeState? Rearm(string deviceId)
        {
            if (!_pins.TryGetValue(deviceId, out var pin)) return null;
            pin.StoodDown = false;
            _fights.Reset(deviceId);
            return pin.Pinned;
        }

        public VolumeDecision OnChange(string deviceId, VolumeState newState, bool ownChange, bool byUser, bool locked, bool paused, DateTime now)
        {
            if (!_pins.TryGetValue(deviceId, out var pin))
            {
                SetPin(deviceId, newState);
                return new VolumeDecision { Action = VolumeAction.None, Previous = newState, Pinned = newState };
            }

            var previous = pin.LastSeen;
            pin.LastSeen = newState;

            if (ownChange || newState.SameAs(previous) && newState.SameAs(pin.Pinned))
                return new VolumeDecision { Action = VolumeAction.None, Previous = previous, Pinned = pin.Pinned };

            VolumeAction action;
            if (byUser || paused || !locked)
            {
                pin.Pinned = newState;
                pin.StoodDown = false;
                _fights.Reset(deviceId);
                action = byUser ? VolumeAction.AcceptedUser : paused ? VolumeAction.AcceptedPaused : VolumeAction.LoggedUnlocked;
            }
            else if (newState.SameAs(pin.Pinned))
            {
                // Something else put it back to the pinned value. Fine by us.
                action = VolumeAction.None;
            }
            else if (pin.StoodDown)
            {
                action = VolumeAction.LoggedStoodDown;
            }
            else if (_fights.RecordRevert(deviceId, now))
            {
                pin.StoodDown = true;
                action = VolumeAction.StandDown;
            }
            else
            {
                action = VolumeAction.Revert;
            }

            return new VolumeDecision { Action = action, Previous = previous, Pinned = pin.Pinned };
        }
    }
}
