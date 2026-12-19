using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Damn.Audio;
using Damn.Engine;
using Damn.Infra;
using Damn.Policy;

namespace Damn.UI
{
    public sealed class TrayApp : ApplicationContext
    {
        public const string Title = "DAMN — Don't Alter My Noise (you, Windows)";

        private readonly AudioEngine _engine;
        private readonly DamnLog _log;
        private readonly NotifyIcon _tray;
        private readonly Control _ui; // for marshalling engine events onto the UI thread
        private readonly VolumeKeyWatcher _keys;
        private readonly Icon _iconActive = IconFactory.Create(paused: false);
        private readonly Icon _iconPaused = IconFactory.Create(paused: true);
        private readonly List<PromptForm> _prompts = new List<PromptForm>();
        private readonly Timer _pauseTimer;
        private LogForm _logForm;
        private DateTime _pausedUntil;

        public TrayApp(AudioEngine engine, DamnLog log)
        {
            _engine = engine;
            _log = log;

            _ui = new Control();
            _ui.CreateControl();
            GC.KeepAlive(_ui.Handle); // force handle creation on this (UI) thread

            _keys = new VolumeKeyWatcher();
            _engine.VolumeKeyAge = _keys.Age;

            var menu = new ContextMenuStrip();
            menu.Opening += (s, e) => BuildMenu(menu);

            _tray = new NotifyIcon
            {
                Icon = _iconActive,
                Text = "DAMN — Don't Alter My Noise",
                ContextMenuStrip = menu,
                Visible = true,
            };
            _tray.DoubleClick += (s, e) => ShowLog();
            menu.Items.Add("..."); // so the menu has something to open with

            _pauseTimer = new Timer { Interval = 1000 };
            _pauseTimer.Tick += (s, e) =>
            {
                if (DateTime.Now >= _pausedUntil)
                {
                    _pauseTimer.Stop();
                    _tray.Icon = _iconActive;
                    _tray.Text = "DAMN — Don't Alter My Noise";
                }
            };

            _engine.Notify += (title, text) => OnUi(() => _tray.ShowBalloonTip(5000, title, Trim(text, 250), ToolTipIcon.Warning));
            _engine.PromptRequested += p => OnUi(() => ShowPrompt(p));
            _engine.Start();
        }

        private void OnUi(Action a)
        {
            if (_ui.IsDisposed) return;
            try { _ui.BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        // ------------------------------------------------------------ menu

        private void BuildMenu(ContextMenuStrip menu)
        {
            var snap = _engine.GetSnapshot();
            menu.Items.Clear();

            menu.Items.Add(new ToolStripMenuItem(Title) { Enabled = false });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Show log", null, (s, e) => ShowLog());

            var paused = DateTime.Now < snap.PausedUntil;
            menu.Items.Add(paused ? $"Protection paused until {snap.PausedUntil:HH:mm:ss}" : "Pause protection for 1 minute", null, (s, e) =>
            {
                _engine.Pause(TimeSpan.FromMinutes(1));
                _pausedUntil = DateTime.Now.AddMinutes(1);
                _tray.Icon = _iconPaused;
                _tray.Text = "DAMN — paused for 1 minute";
                _pauseTimer.Start();
            });

            menu.Items.Add(new ToolStripSeparator());
            AddDeviceSection(menu, snap, EDataFlow.Capture, "Microphones");
            AddDeviceSection(menu, snap, EDataFlow.Render, "Speakers / headphones");

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(BuildDefaultsMenu(snap));
            var routeFix = new ToolStripMenuItem(snap.RouteFixAvailable
                ? "Fix apps that ignore their device from Windows Settings"
                : "Fix apps that ignore their device (unavailable on this Windows)")
            {
                Checked = snap.RouteFixAvailable && snap.RouteFixEnabled,
                Enabled = snap.RouteFixAvailable,
                ToolTipText = "When an app plays on the default device although Windows Settings has another device saved for it, " +
                              "DAMN switches its device to default and back so it moves to the right one.",
            };
            routeFix.Click += (s, e) => _engine.SetRouteFix(!snap.RouteFixEnabled);
            menu.Items.Add(routeFix);
            menu.Items.Add(BuildKnownDevicesHint());

            menu.Items.Add(new ToolStripSeparator());
            var autostart = new ToolStripMenuItem("Start with Windows") { Checked = SafeAutostart() };
            autostart.Click += (s, e) =>
            {
                try { Autostart.Set(!autostart.Checked); }
                catch (Exception ex) { MessageBox.Show("Could not change autostart: " + ex.Message, Title); }
            };
            menu.Items.Add(autostart);
            menu.Items.Add("Exit", null, (s, e) => ExitThread());
        }

        private void AddDeviceSection(ContextMenuStrip menu, EngineSnapshot snap, EDataFlow flow, string heading)
        {
            var devices = snap.Devices.Where(d => d.Flow == flow).ToList();
            menu.Items.Add(new ToolStripMenuItem(heading) { Enabled = false });
            if (devices.Count == 0)
            {
                menu.Items.Add(new ToolStripMenuItem("   (none connected)") { Enabled = false });
                return;
            }

            foreach (var d in devices)
            {
                var status = d.StoodDown ? "GAVE UP" : d.Locked ? $"locked at {d.Pinned}" : $"log only, {d.Current}";
                var item = new ToolStripMenuItem($"   {d.Name}  —  {status}");
                if (d.StoodDown) item.ForeColor = Color.DarkRed;

                var lockItem = new ToolStripMenuItem("Lock level and mute") { Checked = d.Locked };
                lockItem.Click += (s, e) => _engine.SetLocked(d.Id, !d.Locked);
                item.DropDownItems.Add(lockItem);

                var pinItem = new ToolStripMenuItem("Set level...") { Enabled = d.Locked };
                pinItem.Click += (s, e) => new LevelForm(_engine, d).Show();
                item.DropDownItems.Add(pinItem);

                if (d.StoodDown)
                {
                    var rearm = new ToolStripMenuItem($"Re-arm (restore {d.Pinned})");
                    rearm.Click += (s, e) => _engine.Rearm(d.Id);
                    item.DropDownItems.Add(rearm);
                }

                item.DropDownItems.Add(new ToolStripSeparator());
                item.DropDownItems.Add(new ToolStripMenuItem("May become default without asking:") { Enabled = false });
                foreach (var policy in new[] { DevicePolicy.Ask, DevicePolicy.Allow, DevicePolicy.Deny })
                {
                    var label = policy == DevicePolicy.Ask ? "Ask me" : policy == DevicePolicy.Allow ? "Always (allow)" : "Never (switch back silently)";
                    var p = policy;
                    var pi = new ToolStripMenuItem("   " + label) { Checked = d.Policy == policy };
                    pi.Click += (s, e) => _engine.SetPolicy(d.Id, p);
                    item.DropDownItems.Add(pi);
                }
                menu.Items.Add(item);
            }
        }

        private ToolStripMenuItem BuildDefaultsMenu(EngineSnapshot snap)
        {
            var root = new ToolStripMenuItem("Preferred default devices");
            var groups = new[]
            {
                (EDataFlow.Render, new[] { ERole.Console, ERole.Multimedia }, "Playback"),
                (EDataFlow.Render, new[] { ERole.Communications }, "Playback (communications)"),
                (EDataFlow.Capture, new[] { ERole.Console, ERole.Multimedia }, "Recording"),
                (EDataFlow.Capture, new[] { ERole.Communications }, "Recording (communications)"),
            };

            foreach (var (flow, roles, label) in groups)
            {
                snap.Preferred.TryGetValue((flow, roles[0]), out var preferredId);
                var preferred = snap.Devices.FirstOrDefault(d => d.Id == preferredId);
                var sub = new ToolStripMenuItem($"{label}: {preferred?.Name ?? "(not connected)"}");
                foreach (var d in snap.Devices.Where(d => d.Flow == flow))
                {
                    var dev = d;
                    var item = new ToolStripMenuItem(d.Name) { Checked = d.Id == preferredId };
                    item.Click += (s, e) => _engine.SetPreferred(flow, roles, dev.Id);
                    sub.DropDownItems.Add(item);
                }
                foreach (var role in roles.Where(r => snap.DefaultStoodDown.Contains((flow, r))))
                {
                    var r = role;
                    sub.ForeColor = Color.DarkRed;
                    var rearm = new ToolStripMenuItem($"Re-arm ({CoreAudio.RoleName(r)}): DAMN gave up after a fight");
                    rearm.Click += (s, e) => _engine.RearmDefault(flow, r);
                    sub.DropDownItems.Add(rearm);
                }
                root.DropDownItems.Add(sub);
            }
            return root;
        }

        private ToolStripMenuItem BuildKnownDevicesHint()
        {
            return new ToolStripMenuItem("Open log folder", null, (s, e) =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Paths.DataDir) { UseShellExecute = true }); } catch { }
            });
        }

        // ------------------------------------------------------------ windows

        private void ShowLog()
        {
            if (_logForm == null || _logForm.IsDisposed)
            {
                _logForm = new LogForm(_log, _iconActive, _engine.Mark);
                _logForm.Show();
            }
            else
            {
                if (_logForm.WindowState == FormWindowState.Minimized) _logForm.WindowState = FormWindowState.Normal;
                _logForm.Activate();
            }
        }

        private void ShowPrompt(DefaultPrompt prompt)
        {
            var form = new PromptForm(prompt, _prompts.Count);
            _prompts.Add(form);
            form.Answered += choice => _engine.ResolvePrompt(prompt.DeviceId, choice);
            form.FormClosed += (s, e) => _prompts.Remove(form);
            form.Show();
        }

        private static bool SafeAutostart()
        {
            try { return Autostart.IsEnabled; } catch { return false; }
        }

        private static string Trim(string s, int max) => s.Length <= max ? s : s.Substring(0, max - 1) + "…";

        protected override void ExitThreadCore()
        {
            _tray.Visible = false;
            foreach (var p in _prompts.ToList()) p.Close();
            _engine.Dispose();
            _keys.Dispose();
            _tray.Dispose();
            _ui.Dispose();
            base.ExitThreadCore();
        }
    }
}
