using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Damn.Audio;

namespace DamnPoke
{
    /// <summary>
    /// Plays the culprit: changes audio settings like a misbehaving app would (no DAMN event context),
    /// optionally while holding the mic open so it shows up in DAMN's suspect list.
    /// </summary>
    internal static class Program
    {
        private const string Usage = @"damn-poke: pretend to be the app that messes with your audio settings

  damn-poke list
  damn-poke vol   <target> <percent> [--hold <seconds>]   set volume (optionally while holding a stream open)
  damn-poke mute  <target> on|off
  damn-poke fight <target> <percent> [count=8] [intervalMs=300]   keep pushing a level (tests DAMN giving up)
  damn-poke hold  <target> <seconds>                            just open a stream on the device
  damn-poke default <target> [all|console|multimedia|communications]
  damn-poke route <exe name or pid>                             show the app's saved device (Windows per-app routing)
  damn-poke flip  <exe name or pid>                             switch its saved device to default and back

  <target> = mic | speaker | part of a device name | a device id";

        [MTAThread]
        private static int Main(string[] args)
        {
            try
            {
                if (args.Length == 0) { Console.WriteLine(Usage); return 1; }
                var e = CoreAudio.CreateEnumerator();
                switch (args[0].ToLowerInvariant())
                {
                    case "list": return List(e);
                    case "vol": return Vol(e, args);
                    case "mute": return Mute(e, args);
                    case "fight": return Fight(e, args);
                    case "hold": return HoldCmd(e, args);
                    case "default": return Default(e, args);
                    case "route": return Route(e, args, flip: false);
                    case "flip": return Route(e, args, flip: true);
                    default: Console.WriteLine(Usage); return 1;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("error: " + ex.Message);
                return 2;
            }
        }

        private static int List(IMMDeviceEnumerator e)
        {
            foreach (var flow in new[] { EDataFlow.Capture, EDataFlow.Render })
            {
                Console.WriteLine(flow == EDataFlow.Capture ? "Recording devices:" : "Playback devices:");
                var def = CoreAudio.GetDefaultId(e, flow, ERole.Console);
                var com = CoreAudio.GetDefaultId(e, flow, ERole.Communications);
                foreach (var d in CoreAudio.ListDevices(e, flow, DeviceState.Active))
                {
                    var dev = CoreAudio.GetDevice(e, d.Id);
                    var vol = CoreAudio.GetVolume(CoreAudio.GetEndpointVolume(dev));
                    var marks = (d.Id == def ? " [default]" : "") + (d.Id == com ? " [communications]" : "");
                    Console.WriteLine($"  {vol,-14} {d.Name}{marks}");
                    Console.WriteLine($"                 {d.Id}");
                }
            }
            return 0;
        }

        private static int Vol(IMMDeviceEnumerator e, string[] a)
        {
            var dev = Resolve(e, a[1]);
            var percent = int.Parse(a[2]);
            var holdIdx = Array.IndexOf(a, "--hold");
            var holdSeconds = holdIdx > 0 ? int.Parse(a[holdIdx + 1]) : 0;

            var vol = CoreAudio.GetEndpointVolume(dev);
            var muted = CoreAudio.GetVolume(vol).Muted;
            using (holdSeconds > 0 ? Hold(dev) : null)
            {
                if (holdSeconds > 0) Thread.Sleep(500);
                Set(vol, new VolumeState(percent / 100f, muted));
                Thread.Sleep(Math.Max(300, holdSeconds * 1000 - 500));
            }
            Console.WriteLine($"now: {CoreAudio.GetVolume(vol)} (DAMN should have put it back if locked)");
            return 0;
        }

        private static int Mute(IMMDeviceEnumerator e, string[] a)
        {
            var vol = CoreAudio.GetEndpointVolume(Resolve(e, a[1]));
            var state = CoreAudio.GetVolume(vol);
            Set(vol, new VolumeState(state.Level, a[2].Equals("on", StringComparison.OrdinalIgnoreCase)));
            Thread.Sleep(300);
            Console.WriteLine($"now: {CoreAudio.GetVolume(vol)}");
            return 0;
        }

        private static int Fight(IMMDeviceEnumerator e, string[] a)
        {
            var dev = Resolve(e, a[1]);
            var percent = int.Parse(a[2]);
            var count = a.Length > 3 ? int.Parse(a[3]) : 8;
            var interval = a.Length > 4 ? int.Parse(a[4]) : 300;
            var vol = CoreAudio.GetEndpointVolume(dev);
            using (Hold(dev))
            {
                for (int i = 0; i < count; i++)
                {
                    // Nudge so every push is a real change even if DAMN didn't revert yet.
                    Set(vol, new VolumeState((percent + (i % 2)) / 100f, false));
                    Thread.Sleep(interval);
                    Console.WriteLine($"push {i + 1}/{count}: now {CoreAudio.GetVolume(vol)}");
                }
            }
            return 0;
        }

        private static int HoldCmd(IMMDeviceEnumerator e, string[] a)
        {
            var dev = Resolve(e, a[1]);
            using (Hold(dev))
            {
                Console.WriteLine($"holding a stream open for {a[2]}s...");
                Thread.Sleep(int.Parse(a[2]) * 1000);
            }
            return 0;
        }

        private static int Default(IMMDeviceEnumerator e, string[] a)
        {
            var dev = Resolve(e, a[1]);
            dev.GetId(out var id);
            var which = a.Length > 2 ? a[2].ToLowerInvariant() : "all";
            var roles = which == "all" ? CoreAudio.AllRoles
                : new[] { (ERole)Enum.Parse(typeof(ERole), which, ignoreCase: true) };
            foreach (var role in roles) CoreAudio.SetDefault(id, role);
            Thread.Sleep(500);
            var flow = CoreAudio.GetFlow(dev);
            Console.WriteLine($"default now: {NameOf(e, CoreAudio.GetDefaultId(e, flow, ERole.Console))} (DAMN may have switched back)");
            return 0;
        }

        private static int Route(IMMDeviceEnumerator e, string[] a, bool flip)
        {
            var pids = int.TryParse(a[1], out var pid)
                ? new[] { pid }
                : System.Diagnostics.Process.GetProcessesByName(a[1].Replace(".exe", "")).Select(p => p.Id).ToArray();
            if (pids.Length == 0) throw new ArgumentException($"no running process matches '{a[1]}'");
            if (!AppRouting.Available) throw new InvalidOperationException("per-app routing unavailable: " + AppRouting.InitError);
            foreach (var p in pids)
            {
                Console.WriteLine($"pid {p}  {AppRouting.NativeImagePath(p)}");
                var saved = new System.Collections.Generic.List<(EDataFlow, ERole, string)>();
                foreach (var flow in new[] { EDataFlow.Render, EDataFlow.Capture })
                foreach (var role in CoreAudio.AllRoles)
                {
                    var id = AppRouting.GetSaved(p, flow, role);
                    Console.WriteLine($"  {flow,-7} {role,-14} {(id == null ? "(default)" : NameOf(e, id) + "  " + id)}");
                    if (id != null) saved.Add((flow, role, id));
                }
                if (!flip) continue;
                if (saved.Count == 0) { Console.WriteLine("  nothing saved, nothing to flip"); continue; }
                foreach (var (flow, role, _) in saved) AppRouting.SetSaved(p, flow, role, null);
                Console.WriteLine("  switched to default, waiting 1s...");
                Thread.Sleep(1000);
                foreach (var (flow, role, id) in saved) AppRouting.SetSaved(p, flow, role, id);
                Console.WriteLine("  switched back");
            }
            return 0;
        }

        // A culprit doesn't tag its changes, so use an empty event context.
        private static void Set(IAudioEndpointVolume vol, VolumeState s) => CoreAudio.SetVolume(vol, s, Guid.Empty);

        private static IMMDevice Resolve(IMMDeviceEnumerator e, string target)
        {
            string id;
            if (target.Equals("mic", StringComparison.OrdinalIgnoreCase)) id = CoreAudio.GetDefaultId(e, EDataFlow.Capture, ERole.Console);
            else if (target.Equals("speaker", StringComparison.OrdinalIgnoreCase)) id = CoreAudio.GetDefaultId(e, EDataFlow.Render, ERole.Console);
            else
            {
                var all = CoreAudio.ListDevices(e, EDataFlow.All, DeviceState.Active);
                var match = all.FirstOrDefault(d => d.Id == target)
                            ?? all.FirstOrDefault(d => d.Name.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0);
                id = match?.Id;
            }
            if (id == null) throw new ArgumentException($"no active device matches '{target}'");
            return CoreAudio.GetDevice(e, id);
        }

        private static string NameOf(IMMDeviceEnumerator e, string id)
        {
            if (id == null) return "(none)";
            var d = CoreAudio.GetDevice(e, id);
            return d == null ? id : CoreAudio.GetFriendlyName(d);
        }

        /// <summary>Opens a shared-mode stream on the device so this process shows up as having it open.</summary>
        private static IDisposable Hold(IMMDevice device)
        {
            var iid = ComIds.IAudioClient;
            CoreAudio.Check(device.Activate(ref iid, ComIds.CLSCTX_ALL, IntPtr.Zero, out var obj), "Activate(IAudioClient)");
            var client = (IAudioClient)obj;
            CoreAudio.Check(client.GetMixFormat(out var format), "GetMixFormat");
            try
            {
                CoreAudio.Check(client.Initialize(0 /* shared */, 0, 10_000_000 /* 1s */, 0, format, IntPtr.Zero), "Initialize");
            }
            finally
            {
                Marshal.FreeCoTaskMem(format);
            }
            CoreAudio.Check(client.Start(), "Start");
            return new Releaser(() =>
            {
                client.Stop();
                CoreAudio.Release(client);
            });
        }

        private sealed class Releaser : IDisposable
        {
            private Action _a;
            public Releaser(Action a) => _a = a;
            public void Dispose()
            {
                _a?.Invoke();
                _a = null;
            }
        }
    }
}
