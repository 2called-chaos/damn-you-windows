using System;
using System.Collections.Generic;
using Damn.Audio;
using Damn.Policy;
using Xunit;

namespace Damn.Tests
{
    public class DefaultGuardTests
    {
        private static readonly DateTime T0 = new DateTime(2026, 12, 15, 12, 0, 0);
        private const string Speakers = "speakers";
        private const string Headset = "headset";
        private const string Monitor = "hdmi-monitor";

        private readonly HashSet<string> _active = new HashSet<string> { Speakers, Headset, Monitor };
        private readonly Dictionary<string, DevicePolicy> _policies = new Dictionary<string, DevicePolicy>();

        private DefaultGuard Guard()
        {
            var g = new DefaultGuard(new FightDetector(5, TimeSpan.FromSeconds(10)));
            foreach (var role in CoreAudio.AllRoles) g.SetPreferred(EDataFlow.Render, role, Speakers);
            return g;
        }

        private DefaultDecision Change(DefaultGuard g, string newId, bool byUser = false, bool paused = false, ERole role = ERole.Console, DateTime? now = null)
            => g.OnDefaultChanged(EDataFlow.Render, role, newId, byUser, paused,
                id => _active.Contains(id),
                id => _policies.TryGetValue(id, out var p) ? p : DevicePolicy.Ask,
                now ?? T0);

        [Fact]
        public void Unknown_device_taking_over_is_reverted_and_asked_about()
        {
            var d = Change(Guard(), Monitor);
            Assert.Equal(DefaultAction.RevertAndAsk, d.Action);
            Assert.Equal(Speakers, d.PreferredId);
        }

        [Fact]
        public void Denied_device_is_reverted_without_asking()
        {
            _policies[Monitor] = DevicePolicy.Deny;
            Assert.Equal(DefaultAction.Revert, Change(Guard(), Monitor).Action);
        }

        [Fact]
        public void Allowed_device_is_accepted_and_becomes_preferred()
        {
            _policies[Headset] = DevicePolicy.Allow;
            var g = Guard();
            var d = Change(g, Headset);
            Assert.Equal(DefaultAction.AcceptedAllowed, d.Action);
            Assert.Equal(Headset, g.GetPreferred(EDataFlow.Render, ERole.Console));
            // other roles untouched until Windows reports them
            Assert.Equal(Speakers, g.GetPreferred(EDataFlow.Render, ERole.Communications));
        }

        [Fact]
        public void User_switch_is_accepted_and_becomes_preferred()
        {
            var g = Guard();
            Assert.Equal(DefaultAction.AcceptedUser, Change(g, Headset, byUser: true).Action);
            Assert.Equal(Headset, g.GetPreferred(EDataFlow.Render, ERole.Console));
        }

        [Fact]
        public void Paused_switch_is_accepted()
        {
            var g = Guard();
            Assert.Equal(DefaultAction.AcceptedPaused, Change(g, Headset, paused: true).Action);
            Assert.Equal(Headset, g.GetPreferred(EDataFlow.Render, ERole.Console));
        }

        [Fact]
        public void Echo_of_our_own_switch_back_is_ignored()
        {
            Assert.Equal(DefaultAction.None, Change(Guard(), Speakers).Action);
        }

        [Fact]
        public void When_preferred_device_is_unplugged_the_replacement_is_accepted_but_preference_kept()
        {
            _active.Remove(Speakers);
            var g = Guard();
            Assert.Equal(DefaultAction.AcceptedPreferredMissing, Change(g, Headset).Action);
            Assert.Equal(Speakers, g.GetPreferred(EDataFlow.Render, ERole.Console));
        }

        [Fact]
        public void Preferred_device_returning_is_restored_for_roles_where_it_is_not_default()
        {
            var g = Guard();
            var current = new Dictionary<ERole, string>
            {
                [ERole.Console] = Headset,
                [ERole.Multimedia] = Headset,
                [ERole.Communications] = Speakers,
            };
            var roles = g.RolesToRestore(EDataFlow.Render, Speakers, r => current[r]);
            Assert.Equal(new[] { ERole.Console, ERole.Multimedia }, roles);
        }

        [Fact]
        public void First_default_ever_seen_initializes_preference()
        {
            var g = new DefaultGuard(new FightDetector());
            var d = g.OnDefaultChanged(EDataFlow.Capture, ERole.Console, Headset, false, false, _ => true, _ => DevicePolicy.Ask, T0);
            Assert.Equal(DefaultAction.Initialized, d.Action);
            Assert.Equal(Headset, g.GetPreferred(EDataFlow.Capture, ERole.Console));
        }

        [Fact]
        public void Repeated_switching_stands_down_and_rearm_restores_protection()
        {
            var g = Guard();
            for (int i = 0; i < 4; i++)
                Assert.Equal(DefaultAction.RevertAndAsk, Change(g, Monitor, now: T0.AddSeconds(i)).Action);
            Assert.Equal(DefaultAction.StandDown, Change(g, Monitor, now: T0.AddSeconds(4)).Action);
            Assert.True(g.IsStoodDown(EDataFlow.Render, ERole.Console));
            Assert.Equal(DefaultAction.LoggedStoodDown, Change(g, Monitor, now: T0.AddSeconds(5)).Action);

            // Other roles are tracked separately.
            Assert.Equal(DefaultAction.RevertAndAsk, Change(g, Monitor, role: ERole.Communications, now: T0.AddSeconds(5)).Action);

            g.Rearm(EDataFlow.Render, ERole.Console);
            Assert.Equal(DefaultAction.RevertAndAsk, Change(g, Monitor, now: T0.AddSeconds(6)).Action);
        }

        [Fact]
        public void No_device_left_is_ignored()
        {
            Assert.Equal(DefaultAction.None, Change(Guard(), null).Action);
        }
    }
}
