using System;
using Damn.Audio;
using Damn.Policy;
using Xunit;

namespace Damn.Tests
{
    public class VolumeGuardTests
    {
        private const string Mic = "mic-1";
        private static readonly DateTime T0 = new DateTime(2026, 12, 15, 12, 0, 0);
        private static VolumeState V(int percent, bool muted = false) => new VolumeState(percent / 100f, muted);

        private static VolumeGuard Guard(out FightDetector fights)
        {
            fights = new FightDetector(5, TimeSpan.FromSeconds(10));
            var g = new VolumeGuard(fights);
            g.SetPin(Mic, V(80));
            return g;
        }

        [Fact]
        public void Change_by_unknown_process_on_locked_device_is_reverted_to_pinned_value()
        {
            var g = Guard(out _);
            var d = g.OnChange(Mic, V(34), ownChange: false, byUser: false, locked: true, paused: false, now: T0);

            Assert.Equal(VolumeAction.Revert, d.Action);
            Assert.True(d.Pinned.SameAs(V(80)));
            Assert.True(d.Previous.SameAs(V(80)));
        }

        [Fact]
        public void Mute_toggle_is_also_reverted()
        {
            var g = Guard(out _);
            var d = g.OnChange(Mic, V(80, muted: true), false, false, true, false, T0);
            Assert.Equal(VolumeAction.Revert, d.Action);
            Assert.False(d.Pinned.Muted);
        }

        [Fact]
        public void Own_change_is_ignored()
        {
            var g = Guard(out _);
            var d = g.OnChange(Mic, V(80), ownChange: true, byUser: false, locked: true, paused: false, now: T0);
            Assert.Equal(VolumeAction.None, d.Action);
        }

        [Fact]
        public void Tiny_float_noise_is_not_a_change()
        {
            var g = Guard(out _);
            var d = g.OnChange(Mic, new VolumeState(0.8012f, false), false, false, true, false, T0);
            Assert.Equal(VolumeAction.None, d.Action);
        }

        [Fact]
        public void User_change_is_accepted_and_becomes_the_new_pin()
        {
            var g = Guard(out _);
            var d = g.OnChange(Mic, V(60), false, byUser: true, locked: true, paused: false, now: T0);
            Assert.Equal(VolumeAction.AcceptedUser, d.Action);

            g.TryGetPin(Mic, out var pin);
            Assert.True(pin.SameAs(V(60)));

            // A later foreign change now reverts to 60, not 80.
            var next = g.OnChange(Mic, V(20), false, false, true, false, T0.AddSeconds(1));
            Assert.Equal(VolumeAction.Revert, next.Action);
            Assert.True(next.Pinned.SameAs(V(60)));
        }

        [Fact]
        public void Paused_change_is_accepted_and_pinned()
        {
            var g = Guard(out _);
            var d = g.OnChange(Mic, V(50), false, false, locked: true, paused: true, now: T0);
            Assert.Equal(VolumeAction.AcceptedPaused, d.Action);
            g.TryGetPin(Mic, out var pin);
            Assert.True(pin.SameAs(V(50)));
        }

        [Fact]
        public void Unlocked_device_only_logs_and_tracks_previous_value()
        {
            var g = Guard(out _);
            var first = g.OnChange(Mic, V(50), false, false, locked: false, paused: false, now: T0);
            Assert.Equal(VolumeAction.LoggedUnlocked, first.Action);
            Assert.True(first.Previous.SameAs(V(80)));

            var second = g.OnChange(Mic, V(40), false, false, locked: false, paused: false, now: T0);
            Assert.True(second.Previous.SameAs(V(50)));
        }

        [Fact]
        public void Fifth_revert_within_ten_seconds_stands_down()
        {
            var g = Guard(out _);
            for (int i = 0; i < 4; i++)
            {
                var d = g.OnChange(Mic, V(30), false, false, true, false, T0.AddSeconds(i));
                Assert.Equal(VolumeAction.Revert, d.Action);
                g.OnChange(Mic, V(80), ownChange: true, byUser: false, locked: true, paused: false, now: T0.AddSeconds(i)); // our revert echo
            }

            var fifth = g.OnChange(Mic, V(30), false, false, true, false, T0.AddSeconds(4));
            Assert.Equal(VolumeAction.StandDown, fifth.Action);
            Assert.True(g.IsStoodDown(Mic));

            var after = g.OnChange(Mic, V(25), false, false, true, false, T0.AddSeconds(5));
            Assert.Equal(VolumeAction.LoggedStoodDown, after.Action);
        }

        [Fact]
        public void Reverts_spread_over_time_do_not_stand_down()
        {
            var g = Guard(out _);
            for (int i = 0; i < 20; i++)
            {
                var d = g.OnChange(Mic, V(30), false, false, true, false, T0.AddSeconds(i * 3));
                Assert.Equal(VolumeAction.Revert, d.Action);
                g.OnChange(Mic, V(80), true, false, true, false, T0.AddSeconds(i * 3));
            }
        }

        [Fact]
        public void Rearm_resumes_protection_and_returns_the_pinned_value()
        {
            var g = Guard(out _);
            for (int i = 0; i < 5; i++) g.OnChange(Mic, V(30 + i), false, false, true, false, T0);
            Assert.True(g.IsStoodDown(Mic));

            var restore = g.Rearm(Mic);
            Assert.True(restore.HasValue && restore.Value.SameAs(V(80)));
            Assert.False(g.IsStoodDown(Mic));

            var d = g.OnChange(Mic, V(10), false, false, true, false, T0.AddSeconds(1));
            Assert.Equal(VolumeAction.Revert, d.Action);
        }

        [Fact]
        public void User_change_while_stood_down_rearms()
        {
            var g = Guard(out _);
            for (int i = 0; i < 5; i++) g.OnChange(Mic, V(30 + i), false, false, true, false, T0);
            Assert.True(g.IsStoodDown(Mic));

            g.OnChange(Mic, V(70), false, byUser: true, locked: true, paused: false, now: T0);
            Assert.False(g.IsStoodDown(Mic));
        }

        [Fact]
        public void Unknown_device_gets_pinned_on_first_sight()
        {
            var g = new VolumeGuard(new FightDetector());
            var d = g.OnChange("new", V(42), false, false, true, false, T0);
            Assert.Equal(VolumeAction.None, d.Action);
            Assert.True(g.TryGetPin("new", out var pin) && pin.SameAs(V(42)));
        }
    }
}
