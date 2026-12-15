using System;
using System.Collections.Generic;
using Damn.Audio;

namespace Damn.Policy
{
    /// <summary>What you decided for a device becoming the default without you asking.</summary>
    public enum DevicePolicy
    {
        Ask = 0,
        Allow = 1,
        Deny = 2,
    }

    public enum DefaultAction
    {
        /// <summary>Nothing changed from DAMN's point of view (including DAMN's own switch-back).</summary>
        None,
        AcceptedUser,
        AcceptedPaused,
        /// <summary>You said this device may become the default.</summary>
        AcceptedAllowed,
        /// <summary>Your preferred device isn't there (unplugged/disabled), so Windows had to pick something.</summary>
        AcceptedPreferredMissing,
        /// <summary>First default ever seen for this flow/role.</summary>
        Initialized,
        /// <summary>Switch back; you already said "never" for this device.</summary>
        Revert,
        /// <summary>Switch back and ask what to do with this device in future.</summary>
        RevertAndAsk,
        /// <summary>Too many switch-backs in a short time: stop fighting and tell the user.</summary>
        StandDown,
        /// <summary>Already gave up earlier: only log.</summary>
        LoggedStoodDown,
    }

    public struct DefaultDecision
    {
        public DefaultAction Action;
        public string PreferredId;
    }

    /// <summary>Keeps track of your preferred default devices and decides what to do when Windows switches them.</summary>
    public sealed class DefaultGuard
    {
        private readonly Dictionary<(EDataFlow, ERole), string> _preferred = new Dictionary<(EDataFlow, ERole), string>();
        private readonly HashSet<(EDataFlow, ERole)> _stoodDown = new HashSet<(EDataFlow, ERole)>();
        private readonly FightDetector _fights;

        public DefaultGuard(FightDetector fights)
        {
            _fights = fights;
        }

        public string GetPreferred(EDataFlow flow, ERole role) => _preferred.TryGetValue((flow, role), out var id) ? id : null;

        public void SetPreferred(EDataFlow flow, ERole role, string deviceId)
        {
            _preferred[(flow, role)] = deviceId;
            _stoodDown.Remove((flow, role));
            _fights.Reset(Key(flow, role));
        }

        public bool IsStoodDown(EDataFlow flow, ERole role) => _stoodDown.Contains((flow, role));

        public void Rearm(EDataFlow flow, ERole role)
        {
            _stoodDown.Remove((flow, role));
            _fights.Reset(Key(flow, role));
        }

        public DefaultDecision OnDefaultChanged(
            EDataFlow flow, ERole role, string newId,
            bool byUser, bool paused,
            Func<string, bool> isActive, Func<string, DevicePolicy> policyOf,
            DateTime now)
        {
            var preferred = GetPreferred(flow, role);
            DefaultDecision Result(DefaultAction a) => new DefaultDecision { Action = a, PreferredId = GetPreferred(flow, role) };

            if (newId == null) return Result(DefaultAction.None); // no device left at all
            if (newId == preferred) return Result(DefaultAction.None);

            if (preferred == null)
            {
                SetPreferred(flow, role, newId);
                return Result(DefaultAction.Initialized);
            }
            if (byUser)
            {
                SetPreferred(flow, role, newId);
                return Result(DefaultAction.AcceptedUser);
            }
            if (paused)
            {
                SetPreferred(flow, role, newId);
                return Result(DefaultAction.AcceptedPaused);
            }

            var policy = policyOf(newId);
            if (policy == DevicePolicy.Allow)
            {
                SetPreferred(flow, role, newId);
                return Result(DefaultAction.AcceptedAllowed);
            }
            if (!isActive(preferred)) return Result(DefaultAction.AcceptedPreferredMissing);
            if (_stoodDown.Contains((flow, role))) return Result(DefaultAction.LoggedStoodDown);

            if (_fights.RecordRevert(Key(flow, role), now))
            {
                _stoodDown.Add((flow, role));
                return Result(DefaultAction.StandDown);
            }
            return Result(policy == DevicePolicy.Deny ? DefaultAction.Revert : DefaultAction.RevertAndAsk);
        }

        /// <summary>Roles for which <paramref name="deviceId"/> is preferred but not currently the default.</summary>
        public List<ERole> RolesToRestore(EDataFlow flow, string deviceId, Func<ERole, string> currentDefault)
        {
            var roles = new List<ERole>();
            foreach (var role in CoreAudio.AllRoles)
            {
                if (GetPreferred(flow, role) == deviceId && !_stoodDown.Contains((flow, role)) && currentDefault(role) != deviceId)
                    roles.Add(role);
            }
            return roles;
        }

        private static string Key(EDataFlow flow, ERole role) => $"default:{flow}:{role}";
    }
}
