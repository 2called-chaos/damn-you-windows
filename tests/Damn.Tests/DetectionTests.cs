using System;
using System.Collections.Generic;
using Damn.Audio;
using Damn.Policy;
using Xunit;

namespace Damn.Tests
{
    public class UserChangeDetectorTests
    {
        [Theory]
        [InlineData("SndVol")]
        [InlineData("SystemSettings")]
        [InlineData("rundll32.exe")]
        public void Windows_sound_uis_count_as_user_for_the_mic(string fg)
        {
            Assert.True(UserChangeDetector.Classify(EDataFlow.Capture, ChangeKind.Volume, fg, null).ByUser);
        }

        [Theory]
        [InlineData("Discord")]
        [InlineData("chrome")]
        [InlineData("damn")]
        [InlineData(null)]
        public void Other_foreground_apps_do_not_count_as_user(string fg)
        {
            Assert.False(UserChangeDetector.Classify(EDataFlow.Capture, ChangeKind.Volume, fg, null).ByUser);
        }

        [Fact]
        public void Taskbar_flyout_counts_for_playback_but_not_for_the_mic()
        {
            Assert.True(UserChangeDetector.Classify(EDataFlow.Render, ChangeKind.Volume, "explorer", null).ByUser);
            Assert.False(UserChangeDetector.Classify(EDataFlow.Capture, ChangeKind.Volume, "explorer", null).ByUser);
        }

        [Fact]
        public void Recent_volume_key_counts_for_playback_volume_only()
        {
            var recent = TimeSpan.FromMilliseconds(300);
            Assert.True(UserChangeDetector.Classify(EDataFlow.Render, ChangeKind.Volume, "game", recent).ByUser);
            Assert.False(UserChangeDetector.Classify(EDataFlow.Capture, ChangeKind.Volume, "game", recent).ByUser);
            Assert.False(UserChangeDetector.Classify(EDataFlow.Render, ChangeKind.DefaultDevice, "game", recent).ByUser);
            Assert.False(UserChangeDetector.Classify(EDataFlow.Render, ChangeKind.Volume, "game", TimeSpan.FromSeconds(5)).ByUser);
        }
    }

    public class SuspectListTests
    {
        private static readonly DateTime Now = new DateTime(2026, 12, 15, 21, 4, 11);

        [Fact]
        public void Active_mic_stream_in_foreground_ranks_first_and_reasons_merge()
        {
            var streams = new List<StreamHolder>
            {
                new StreamHolder { Name = "chrome", ProcessId = 20, Active = false },
                new StreamHolder { Name = "Discord", ProcessId = 10, Active = true },
            };
            var list = SuspectList.Build(EDataFlow.Capture, streams, "Discord", 10, null, Now, ownPid: 99);

            Assert.Equal("Discord", list[0].Name);
            Assert.Equal(new[] { "mic stream active", "foreground" }, list[0].Reasons);
            Assert.Equal("chrome", list[1].Name);
            Assert.Equal(
                "suspects: [Discord.exe (pid 10, mic stream active, foreground), chrome.exe (pid 20, mic stream open)]",
                SuspectList.Format(list));
        }

        [Fact]
        public void Recently_started_processes_are_included_and_old_ones_ignored()
        {
            var starts = new List<RecentStart>
            {
                new RecentStart { Name = "RtkAudUService64", ProcessId = 30, StartedAt = Now.AddSeconds(-3) },
                new RecentStart { Name = "oldthing", ProcessId = 31, StartedAt = Now.AddMinutes(-5) },
            };
            var list = SuspectList.Build(EDataFlow.Capture, null, null, 0, starts, Now, ownPid: 99);
            Assert.Single(list);
            Assert.Equal("started 3s ago", list[0].Reasons[0]);
        }

        [Fact]
        public void Recent_starts_rank_below_stream_holders_and_are_capped()
        {
            var streams = new List<StreamHolder> { new StreamHolder { Name = "culprit", ProcessId = 1, Active = false } };
            var starts = new List<RecentStart>();
            for (int i = 0; i < 10; i++)
                starts.Add(new RecentStart { Name = "helper" + i, ProcessId = 100 + i, StartedAt = Now.AddSeconds(-i) });
            starts.Add(new RecentStart { Name = "culprit", ProcessId = 1, StartedAt = Now.AddSeconds(-30) });

            var list = SuspectList.Build(EDataFlow.Capture, streams, null, 0, starts, Now, ownPid: 99);

            Assert.Equal("culprit", list[0].Name);
            Assert.Contains("started 30s ago", list[0].Reasons);
            Assert.Equal(1 + SuspectList.MaxRecentStarts, list.Count);
            Assert.Equal("helper0", list[1].Name); // newest first among equals
        }

        [Fact]
        public void Own_process_is_never_a_suspect()
        {
            var streams = new List<StreamHolder> { new StreamHolder { Name = "damn", ProcessId = 99, Active = true } };
            var list = SuspectList.Build(EDataFlow.Capture, streams, "damn", 99, null, Now, ownPid: 99);
            Assert.Empty(list);
            Assert.Equal("suspects: none found", SuspectList.Format(list));
        }

        [Fact]
        public void Short_names_for_notifications()
        {
            var streams = new List<StreamHolder> { new StreamHolder { Name = "Discord", ProcessId = 1, Active = true } };
            var list = SuspectList.Build(EDataFlow.Capture, streams, null, 0, null, Now, 99);
            Assert.Equal("Discord.exe", SuspectList.ShortNames(list));
            Assert.Equal("unknown", SuspectList.ShortNames(new List<Suspect>()));
        }
    }

    public class FightDetectorTests
    {
        [Fact]
        public void Threshold_is_per_key_and_window_slides()
        {
            var f = new FightDetector(3, TimeSpan.FromSeconds(10));
            var t = new DateTime(2026, 1, 1);
            Assert.False(f.RecordRevert("a", t));
            Assert.False(f.RecordRevert("a", t.AddSeconds(1)));
            Assert.False(f.RecordRevert("b", t.AddSeconds(1)));
            Assert.False(f.RecordRevert("a", t.AddSeconds(12))); // first two expired
            Assert.False(f.RecordRevert("a", t.AddSeconds(13)));
            Assert.True(f.RecordRevert("a", t.AddSeconds(14)));
        }
    }

    public class VolumeNotificationTests
    {
        [Fact]
        public void Parses_native_notification_layout()
        {
            var ctx = Guid.NewGuid();
            var bytes = new byte[32];
            ctx.ToByteArray().CopyTo(bytes, 0);
            BitConverter.GetBytes(1).CopyTo(bytes, 16);
            BitConverter.GetBytes(0.34f).CopyTo(bytes, 20);
            BitConverter.GetBytes(1u).CopyTo(bytes, 24);
            BitConverter.GetBytes(0.34f).CopyTo(bytes, 28);
            var p = System.Runtime.InteropServices.Marshal.AllocHGlobal(bytes.Length);
            try
            {
                System.Runtime.InteropServices.Marshal.Copy(bytes, 0, p, bytes.Length);
                var n = VolumeNotification.Parse(p);
                Assert.Equal(ctx, n.EventContext);
                Assert.True(n.State.Muted);
                Assert.Equal(34, n.State.Percent);
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(p);
            }
        }
    }
}
