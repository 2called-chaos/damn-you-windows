using System;
using System.Collections.Generic;
using Damn.Audio;
using Damn.Policy;
using Xunit;

namespace Damn.Tests
{
    public class RouteGuardTests
    {
        private static readonly DateTime T0 = new DateTime(2026, 12, 19, 20, 0, 0);
        private const string Cable = "{0.0.0.00000000}.{cable}";
        private const string SysDefault = "{0.0.0.00000000}.{default}";
        private const string Other = "{0.0.0.00000000}.{other}";
        private const int Game = 4242;

        private static RouteObservation Obs(string saved, params string[] activeOn) => new RouteObservation
        {
            ProcessId = Game,
            Flow = EDataFlow.Render,
            SavedId = saved,
            ActiveOn = new HashSet<string>(activeOn),
            Defaults = new HashSet<string> { SysDefault },
        };

        private static RouteDecision At(RouteGuard g, RouteObservation o, double seconds, bool paused = false)
            => g.Evaluate(o, paused, T0.AddSeconds(seconds));

        [Fact]
        public void Game_on_default_instead_of_saved_device_is_flipped_after_the_grace_period()
        {
            var g = new RouteGuard();
            var wrong = Obs(Cable, SysDefault);
            Assert.Equal(RouteAction.None, At(g, wrong, 0).Action);
            Assert.Equal(RouteAction.None, At(g, wrong, 2).Action);
            var d = At(g, wrong, 3);
            Assert.Equal(RouteAction.Flip, d.Action);
            Assert.Equal(1, d.Attempt);
        }

        [Fact]
        public void Flip_that_worked_is_reported_fixed_once()
        {
            var g = new RouteGuard();
            At(g, Obs(Cable, SysDefault), 0);
            At(g, Obs(Cable, SysDefault), 3);
            var d = At(g, Obs(Cable, Cable), 5);
            Assert.Equal(RouteAction.Fixed, d.Action);
            Assert.Equal(1, d.Attempt);
            Assert.Equal(RouteAction.None, At(g, Obs(Cable, Cable), 7).Action);
        }

        [Fact]
        public void Retries_wait_then_give_up_after_max_attempts()
        {
            var g = new RouteGuard(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8), maxAttempts: 3);
            var wrong = Obs(Cable, SysDefault);
            At(g, wrong, 0);
            Assert.Equal(RouteAction.Flip, At(g, wrong, 3).Action);
            Assert.Equal(RouteAction.None, At(g, wrong, 6).Action); // still waiting for the app to react
            Assert.Equal(2, At(g, wrong, 11).Attempt);
            Assert.Equal(3, At(g, wrong, 19).Attempt);
            Assert.Equal(RouteAction.GiveUp, At(g, wrong, 27).Action);
            Assert.Equal(RouteAction.None, At(g, wrong, 60).Action);
            Assert.True(g.HasGivenUp(Game, EDataFlow.Render));
        }

        [Fact]
        public void App_without_a_saved_device_is_left_alone()
        {
            var g = new RouteGuard(TimeSpan.Zero);
            Assert.Equal(RouteAction.None, At(g, Obs(null, SysDefault), 10).Action);
        }

        [Fact]
        public void App_playing_on_saved_device_and_on_default_is_left_alone()
        {
            // e.g. game audio on the cable, voice chat following the communications default
            Assert.False(RouteGuard.IsMismatch(Obs(Cable, Cable, SysDefault)));
        }

        [Fact]
        public void App_deliberately_playing_on_a_non_default_device_is_left_alone()
        {
            // the app picked its own output in its settings: not Windows' fallback to the default
            Assert.False(RouteGuard.IsMismatch(Obs(Cable, Other)));
        }

        [Fact]
        public void Idle_app_is_not_a_mismatch()
        {
            Assert.False(RouteGuard.IsMismatch(Obs(Cable)));
        }

        [Fact]
        public void Nothing_is_flipped_while_paused()
        {
            var g = new RouteGuard(TimeSpan.Zero);
            Assert.Equal(RouteAction.None, At(g, Obs(Cable, SysDefault), 0, paused: true).Action);
            Assert.Equal(RouteAction.Flip, At(g, Obs(Cable, SysDefault), 1).Action);
        }

        [Fact]
        public void Mismatch_that_clears_by_itself_restarts_the_grace_period()
        {
            var g = new RouteGuard();
            At(g, Obs(Cable, SysDefault), 0);
            At(g, Obs(Cable, Cable), 2);
            Assert.Equal(RouteAction.None, At(g, Obs(Cable, SysDefault), 4).Action);
            Assert.Equal(RouteAction.Flip, At(g, Obs(Cable, SysDefault), 7).Action);
        }

        [Fact]
        public void Exited_process_is_forgotten()
        {
            var g = new RouteGuard(TimeSpan.Zero, TimeSpan.Zero, maxAttempts: 1);
            At(g, Obs(Cable, SysDefault), 0);
            At(g, Obs(Cable, SysDefault), 1);
            Assert.True(g.HasGivenUp(Game, EDataFlow.Render));
            g.Prune(new HashSet<int>());
            Assert.False(g.HasGivenUp(Game, EDataFlow.Render));
        }

        // ------------------------------------------------------------ routes lost to volume renumbering

        private static SavedRoute Saved(string path, string device, ERole role, int day) => new SavedRoute
        {
            NativePath = path, Flow = EDataFlow.Render, Role = role, DeviceId = device, Written = T0.AddDays(day),
        };

        private const string Now4 = @"\Device\HarddiskVolume4\SteamLibrary\steamapps\common\7 Days To Die\7DaysToDie.exe";
        private const string Old6 = @"\Device\HarddiskVolume6\SteamLibrary\steamapps\common\7 Days To Die\7DaysToDie.exe";
        private const string Old5 = @"\Device\HarddiskVolume5\SteamLibrary\steamapps\common\7 Days To Die\7DaysToDie.exe";

        [Fact]
        public void Route_saved_under_an_old_volume_number_is_picked()
        {
            var registry = new List<SavedRoute>
            {
                Saved(Old6, Cable, ERole.Console, 1),
                Saved(Old6, Cable, ERole.Multimedia, 1),
                Saved(@"\Device\HarddiskVolume6\Other\game.exe", Other, ERole.Console, 9),
            };
            var picked = RouteGuard.PickLostRoutes(registry, Now4, EDataFlow.Render);
            Assert.Equal(2, picked.Count);
            Assert.All(picked, r => Assert.Equal(Cable, r.DeviceId));
        }

        [Fact]
        public void Newest_old_entry_wins()
        {
            var registry = new List<SavedRoute> { Saved(Old6, Other, ERole.Console, 1), Saved(Old5, Cable, ERole.Console, 5) };
            Assert.Equal(Cable, Assert.Single(RouteGuard.PickLostRoutes(registry, Now4, EDataFlow.Render)).DeviceId);
        }

        [Fact]
        public void Nothing_is_picked_when_windows_has_the_current_path()
        {
            var registry = new List<SavedRoute> { Saved(Old6, Cable, ERole.Console, 1), Saved(Now4, Other, ERole.Console, 0) };
            Assert.Empty(RouteGuard.PickLostRoutes(registry, Now4, EDataFlow.Render));
        }

        [Fact]
        public void Removed_route_is_reported_by_its_path_tail()
        {
            var before = new List<SavedRoute> { Saved(Now4, Cable, ERole.Console, 0), Saved(Now4, Cable, ERole.Multimedia, 0) };
            var (removed, added) = RouteGuard.DiffRegistry(before, new List<SavedRoute>());
            Assert.Equal(AppRouting.PathTail(Now4).ToLowerInvariant(), Assert.Single(removed));
            Assert.Empty(added);
        }

        [Fact]
        public void Route_moving_to_a_new_volume_number_is_not_a_removal()
        {
            var (removed, added) = RouteGuard.DiffRegistry(
                new List<SavedRoute> { Saved(Old6, Cable, ERole.Console, 0) },
                new List<SavedRoute> { Saved(Now4, Cable, ERole.Console, 1) });
            Assert.Empty(removed);
            Assert.Single(added);
        }

        [Fact]
        public void Unchanged_registry_has_no_diff()
        {
            var routes = new List<SavedRoute> { Saved(Now4, Cable, ERole.Console, 0), Saved(Now4, Cable, ERole.Console, 0) };
            var (removed, added) = RouteGuard.DiffRegistry(routes, routes);
            Assert.Empty(removed);
            Assert.Empty(added);
        }

        [Fact]
        public void Process_being_fixed_stays_tracked_until_forgotten()
        {
            var g = new RouteGuard(TimeSpan.Zero);
            At(g, Obs(Cable, SysDefault), 0);
            Assert.Contains((Game, EDataFlow.Render), g.Tracked);
            g.Forget(Game);
            Assert.Empty(g.Tracked);
        }

        [Fact]
        public void Path_tail_ignores_the_volume()
        {
            Assert.Equal(AppRouting.PathTail(Old6), AppRouting.PathTail(Now4));
            Assert.Null(AppRouting.PathTail(@"C:\no\native\path.exe"));
        }

        [Fact]
        public void Device_id_is_parsed_from_the_persisted_form()
        {
            Assert.Equal("{0.0.0.00000000}.{24cf29c3-2d10-4540-8b78-3bd6176174c5}",
                AppRouting.ParseDeviceId(@"\\?\SWD#MMDEVAPI#{0.0.0.00000000}.{24cf29c3-2d10-4540-8b78-3bd6176174c5}#{e6327cad-dcec-4949-ae8a-991e976a79d2}"));
            Assert.Null(AppRouting.ParseDeviceId(""));
        }
    }
}
