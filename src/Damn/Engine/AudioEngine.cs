using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Damn.Audio;
using Damn.Infra;
using Damn.Policy;

namespace Damn.Engine
{
    /// <summary>
    /// Owns every Core Audio object. All audio work runs on one dedicated MTA thread, in order, so the
    /// UI thread can never deadlock it and revert decisions never race each other.
    /// Events are raised on that worker thread: UI code must marshal to its own thread.
    /// </summary>
    public sealed class AudioEngine : IDisposable
    {
        /// <summary>Tag on every change DAMN makes, so its own reverts are recognised and ignored.</summary>
        public static readonly Guid OwnContext = new Guid("7d4a3e1c-5b2f-4c8a-9e6d-44414d4e2121");

        private static readonly TimeSpan CoalesceQuiet = TimeSpan.FromMilliseconds(800);
        private static readonly TimeSpan JustConnected = TimeSpan.FromSeconds(15);

        private sealed class Endpoint
        {
            public string Id;
            public string Name;
            public EDataFlow Flow;
            public IMMDevice Device;
            public IAudioEndpointVolume Volume;
            public VolumeCallback Callback;
        }

        private sealed class PendingPrompt
        {
            public EDataFlow Flow;
            public readonly HashSet<ERole> Roles = new HashSet<ERole>();
        }

        private sealed class Coalesced
        {
            public string Header;
            public VolumeState From;
            public VolumeState To;
            public string Tail;
            public int Count;
            public DateTime Last;
        }

        private readonly DamnLog _log;
        private readonly Settings _settings;
        private readonly string _settingsPath;
        private readonly ProcessTracker _tracker;
        private readonly VolumeGuard _volumeGuard;
        private readonly DefaultGuard _defaultGuard;
        private readonly int _ownPid = Process.GetCurrentProcess().Id;

        private readonly BlockingCollection<Action> _queue = new BlockingCollection<Action>();
        private readonly Thread _worker;
        private Timer _housekeeping;

        private IMMDeviceEnumerator _enumerator;
        private NotificationClient _notificationClient;
        private readonly Dictionary<string, Endpoint> _endpoints = new Dictionary<string, Endpoint>();
        private readonly Dictionary<string, PendingPrompt> _pendingPrompts = new Dictionary<string, PendingPrompt>();
        private readonly Dictionary<string, Coalesced> _coalesced = new Dictionary<string, Coalesced>();
        private readonly Dictionary<string, DateTime> _connectedAt = new Dictionary<string, DateTime>();
        private readonly HashSet<string> _notified = new HashSet<string>();
        private DateTime _pausedUntil = DateTime.MinValue;
        private bool _pauseEndPending;
        private bool _dirty;
        private DateTime _lastSave = DateTime.MinValue;

        // per-app routing fix
        private static readonly TimeSpan FlipHold = TimeSpan.FromSeconds(1);
        private readonly RouteGuard _routeGuard = new RouteGuard();
        /// <summary>Flips in progress: saved devices to put back, and when.</summary>
        private readonly Dictionary<(int, EDataFlow), (DateTime At, List<(ERole Role, string Id)> Saved)> _flips =
            new Dictionary<(int, EDataFlow), (DateTime, List<(ERole, string)>)>();
        private readonly HashSet<(int, EDataFlow)> _routeRestoreChecked = new HashSet<(int, EDataFlow)>();
        private readonly Dictionary<EDataFlow, HashSet<string>> _currentDefaults = new Dictionary<EDataFlow, HashSet<string>>();
        private bool _defaultsDirty = true;
        private RouteRegistryWatch _routeRegistry;
        private List<SavedRoute> _routeSnapshot;
        private bool _routeRegistryPending = true;
        /// <summary>Start time of each process DAMN looked at, to forget it when it exits (or its pid gets reused).</summary>
        private readonly Dictionary<int, long> _pidStart = new Dictionary<int, long>();
        private DateTime _lastPidPrune = DateTime.MinValue;
        private DateTime _lastRouteScan = DateTime.MinValue;

        /// <summary>How long ago a volume key was pressed (set by the UI, which owns the raw-input window).</summary>
        public Func<TimeSpan?> VolumeKeyAge { get; set; } = () => null;

        public event Action<DefaultPrompt> PromptRequested;
        public event Action<string, string> Notify;
        public event Action StateChanged;

        public AudioEngine(DamnLog log, Settings settings, string settingsPath, ProcessTracker tracker)
        {
            _log = log;
            _settings = settings;
            _settingsPath = settingsPath;
            _tracker = tracker;
            var fights = new FightDetector();
            _volumeGuard = new VolumeGuard(fights);
            _defaultGuard = new DefaultGuard(fights);

            _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "DAMN audio engine" };
            _worker.SetApartmentState(ApartmentState.MTA);
        }

        // ---------------------------------------------------------------- lifecycle

        public void Start()
        {
            _worker.Start();
            Post(Init);
            _housekeeping = new Timer(_ => Post(Housekeeping), null, 500, 500);
        }

        public void Dispose()
        {
            _housekeeping?.Dispose();
            var done = new ManualResetEventSlim();
            Post(() =>
            {
                try
                {
                    FlushCoalesced(force: true);
                    FinishFlips(force: true); // never leave an app switched to default
                    _routeRegistry?.Dispose();
                    if (_notificationClient != null) _enumerator.UnregisterEndpointNotificationCallback(_notificationClient);
                    foreach (var id in _endpoints.Keys.ToList()) Detach(id);
                    SaveSettings();
                    _log.Write("DAMN stopped");
                }
                finally
                {
                    done.Set();
                }
            });
            done.Wait(TimeSpan.FromSeconds(3));
            _queue.CompleteAdding();
        }

        private void WorkerLoop()
        {
            foreach (var work in _queue.GetConsumingEnumerable())
            {
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    _log.Write($"ERROR  {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        private void Post(Action work)
        {
            try { _queue.Add(work); } catch (InvalidOperationException) { /* shutting down */ }
        }

        private T Invoke<T>(Func<T> work, T fallback)
        {
            if (Thread.CurrentThread == _worker) return work();
            T result = fallback;
            var done = new ManualResetEventSlim();
            Post(() =>
            {
                try { result = work(); }
                finally { done.Set(); }
            });
            done.Wait(TimeSpan.FromSeconds(2));
            return result;
        }

        private void Init()
        {
            var os = Environment.OSVersion.Version;
            _log.Write($"DAMN {typeof(AudioEngine).Assembly.GetName().Version} started on Windows build {os.Build}, " +
                       $"admin: {(Foreground.IsElevated() ? "yes" : "no")}, process tracking: {_tracker.Mode}");
            _log.Write($"Log and settings live in {Paths.DataDir}");

            _enumerator = CoreAudio.CreateEnumerator();
            var firstRun = _settings.Devices.Count == 0;

            foreach (var flow in new[] { EDataFlow.Render, EDataFlow.Capture })
            foreach (var info in CoreAudio.ListDevices(_enumerator, flow, DeviceState.All))
                EnsureDeviceSettings(info, quiet: firstRun);

            foreach (var flow in new[] { EDataFlow.Capture, EDataFlow.Render })
            foreach (var info in CoreAudio.ListDevices(_enumerator, flow, DeviceState.Active))
            {
                var ep = Attach(info.Id);
                if (ep == null) continue;
                var ds = _settings.Find(ep.Id);
                _volumeGuard.TryGetPin(ep.Id, out var pinned);
                _log.Write($"watching {Label(ep)}: {pinned}, {(ds.Lock ? "LOCKED" : "log only")}");
            }

            foreach (var flow in new[] { EDataFlow.Capture, EDataFlow.Render })
            foreach (var role in CoreAudio.AllRoles)
            {
                var id = CoreAudio.GetDefaultId(_enumerator, flow, role);
                if (id == null) continue;
                _defaultGuard.SetPreferred(flow, role, id);
                _log.Write($"preferred {FlowWord(flow)} device ({CoreAudio.RoleName(role)}): \"{NameOf(id)}\"");
            }

            _log.Write(!AppRouting.Available
                ? $"fixing apps that ignore their saved device: unavailable on this Windows ({AppRouting.InitError})"
                : $"fixing apps that ignore their saved device: {(_settings.DisableRouteFix ? "off" : $"on, checking every {_settings.RouteScanInterval}s")}");

            _notificationClient = new NotificationClient(this);
            CoreAudio.Check(_enumerator.RegisterEndpointNotificationCallback(_notificationClient), "RegisterEndpointNotificationCallback");
            _dirty = true;
            SaveSettings();
            RaiseStateChanged();
        }

        // ---------------------------------------------------------------- Windows callbacks (any thread)

        internal void OnVolumeNotify(string deviceId, VolumeNotification n)
        {
            var fg = Foreground.Get();
            var keyAge = VolumeKeyAge();
            var now = DateTime.Now;
            Post(() => HandleVolume(deviceId, n, fg, keyAge, now));
        }

        internal void OnDefaultDeviceChanged(EDataFlow flow, ERole role, string id)
        {
            var fg = Foreground.Get();
            var now = DateTime.Now;
            Post(() => HandleDefault(flow, role, id, fg, now));
        }

        internal void OnDeviceStateChanged(string id, DeviceState state) => Post(() => HandleDeviceState(id, state));

        internal void OnDeviceAdded(string id) => Post(() =>
        {
            var dev = CoreAudio.GetDevice(_enumerator, id);
            if (dev == null) return;
            dev.GetState(out var state);
            CoreAudio.Release(dev);
            HandleDeviceState(id, state);
        });

        internal void OnDeviceRemoved(string id) => Post(() => HandleDeviceState(id, DeviceState.NotPresent));

        // ---------------------------------------------------------------- handlers (worker thread)

        private void HandleVolume(string id, VolumeNotification n, ProcessRef fg, TimeSpan? keyAge, DateTime now)
        {
            if (!_endpoints.TryGetValue(id, out var ep)) return;
            var ds = _settings.Find(id);
            var own = n.EventContext == OwnContext;
            var verdict = own ? UserVerdict.No : UserChangeDetector.Classify(ep.Flow, ChangeKind.Volume, fg.Name, keyAge);
            var paused = now < _pausedUntil;

            var d = _volumeGuard.OnChange(id, n.State, own, verdict.ByUser, ds?.Lock ?? false, paused, now);

            if (ds != null)
            {
                ds.LastLevel = n.State.Level;
                ds.LastMuted = n.State.Muted;
                _dirty = true;
            }

            if (d.Action == VolumeAction.None) return;

            var ctx = n.EventContext == Guid.Empty ? "" : $"  ctx={n.EventContext}";
            switch (d.Action)
            {
                case VolumeAction.Revert:
                {
                    var suspects = FindSuspects(ep, fg, now);
                    string result;
                    try
                    {
                        CoreAudio.SetVolume(ep.Volume, d.Pinned, OwnContext);
                        result = $"REVERTED to {d.Pinned}";
                    }
                    catch (Exception ex)
                    {
                        result = $"REVERT FAILED ({ex.Message})";
                    }
                    FlushCoalesced(force: true, onlyKey: id);
                    _log.Write($"{Label(ep)} {d.Previous} -> {n.State}  {result}  {SuspectList.Format(suspects)}{ctx}");
                    if (_notified.Add("vol:" + id))
                        RaiseNotify("DAMN", $"Put \"{ep.Name}\" back to {d.Pinned} (was set to {n.State}; suspects: {SuspectList.ShortNames(suspects)})");
                    break;
                }
                case VolumeAction.StandDown:
                {
                    var suspects = FindSuspects(ep, fg, now);
                    _log.Write($"{Label(ep)} {d.Previous} -> {n.State}  GAVE UP: something undid DAMN's fix 5 times in 10s, " +
                               $"no longer reverting until you re-arm it  {SuspectList.Format(suspects)}{ctx}");
                    RaiseNotify("DAMN: something keeps fighting", $"Something keeps changing \"{ep.Name}\" ({SuspectList.ShortNames(suspects)}). " +
                                                                   "DAMN stopped reverting it. Re-arm it from the tray menu.");
                    break;
                }
                case VolumeAction.AcceptedUser:
                    Coalesce(id, Label(ep), d.Previous, n.State, $"accepted as your change ({verdict.Reason}){ctx}", now);
                    break;
                case VolumeAction.AcceptedPaused:
                    Coalesce(id, Label(ep), d.Previous, n.State, $"accepted (protection paused)  {SuspectList.Format(FindSuspects(ep, fg, now))}{ctx}", now);
                    break;
                case VolumeAction.LoggedUnlocked:
                    Coalesce(id, Label(ep), d.Previous, n.State, $"logged only (not locked)  {SuspectList.Format(FindSuspects(ep, fg, now))}{ctx}", now);
                    break;
                case VolumeAction.LoggedStoodDown:
                    Coalesce(id, Label(ep), d.Previous, n.State, $"not reverted (DAMN gave up on this one)  {SuspectList.Format(FindSuspects(ep, fg, now))}{ctx}", now);
                    break;
            }
            RaiseStateChanged();
        }

        private void HandleDefault(EDataFlow flow, ERole role, string newId, ProcessRef fg, DateTime now)
        {
            _defaultsDirty = true;
            if (flow != EDataFlow.Render && flow != EDataFlow.Capture) return;

            var before = _defaultGuard.GetPreferred(flow, role);
            var verdict = UserChangeDetector.Classify(flow, ChangeKind.DefaultDevice, fg.Name, null);
            var paused = now < _pausedUntil;
            var d = _defaultGuard.OnDefaultChanged(flow, role, newId, verdict.ByUser, paused, IsActive, PolicyOf, now);
            if (d.Action == DefaultAction.None) return;

            var header = $"DEFAULT {FlowWord(flow)} ({CoreAudio.RoleName(role)}) \"{NameOf(before)}\" -> \"{NameOf(newId)}\"";
            string WhoDidIt()
            {
                var hint = _connectedAt.TryGetValue(newId, out var at) && now - at < JustConnected
                    ? $"likely Windows itself: \"{NameOf(newId)}\" was connected {(int)(now - at).TotalSeconds}s earlier; "
                    : "";
                var suspects = SuspectList.Build(flow, null, fg.Name, fg.Pid, _tracker.Snapshot(), now, _ownPid);
                return hint + SuspectList.Format(suspects);
            }

            switch (d.Action)
            {
                case DefaultAction.Initialized:
                    _log.Write($"{header}  noted as preferred");
                    break;
                case DefaultAction.AcceptedUser:
                    _log.Write($"{header}  accepted as your change ({verdict.Reason}), now preferred");
                    break;
                case DefaultAction.AcceptedPaused:
                    _log.Write($"{header}  accepted (protection paused), now preferred  {WhoDidIt()}");
                    break;
                case DefaultAction.AcceptedAllowed:
                    _log.Write($"{header}  accepted (you allowed this device), now preferred");
                    break;
                case DefaultAction.AcceptedPreferredMissing:
                    _log.Write($"{header}  accepted: your preferred \"{NameOf(before)}\" isn't connected; DAMN switches back when it returns");
                    break;
                case DefaultAction.Revert:
                case DefaultAction.RevertAndAsk:
                {
                    string result;
                    try
                    {
                        CoreAudio.SetDefault(before, role);
                        result = $"REVERTED to \"{NameOf(before)}\"";
                    }
                    catch (Exception ex)
                    {
                        result = $"REVERT FAILED ({ex.Message})";
                    }
                    var policyNote = d.Action == DefaultAction.Revert ? " (you said never for this device)" : "";
                    _log.Write($"{header}  {result}{policyNote}  {WhoDidIt()}");

                    if (d.Action == DefaultAction.RevertAndAsk)
                    {
                        if (!_pendingPrompts.TryGetValue(newId, out var pending))
                        {
                            _pendingPrompts[newId] = pending = new PendingPrompt { Flow = flow };
                            pending.Roles.Add(role);
                            var prompt = new DefaultPrompt { DeviceId = newId, DeviceName = NameOf(newId), PreferredName = NameOf(before), Flow = flow };
                            try { PromptRequested?.Invoke(prompt); } catch { }
                        }
                        else
                        {
                            pending.Roles.Add(role);
                        }
                    }
                    else if (_notified.Add($"def:{flow}"))
                    {
                        RaiseNotify("DAMN", $"Switched your default {FlowWord(flow)} device back to \"{NameOf(before)}\" (something picked \"{NameOf(newId)}\")");
                    }
                    break;
                }
                case DefaultAction.StandDown:
                    _log.Write($"{header}  GAVE UP: the default was switched away 5 times in 10s, no longer reverting until you re-arm it  {WhoDidIt()}");
                    RaiseNotify("DAMN: something keeps fighting", $"Something keeps switching your default {FlowWord(flow)} device. DAMN stopped reverting it. Re-arm it from the tray menu.");
                    break;
                case DefaultAction.LoggedStoodDown:
                    _log.Write($"{header}  not reverted (DAMN gave up on this one)  {WhoDidIt()}");
                    break;
            }
            RaiseStateChanged();
        }

        private void HandleDeviceState(string id, DeviceState state)
        {
            _defaultsDirty = true; // a device that comes or goes can change the default
            if (state == DeviceState.Active)
            {
                if (_endpoints.ContainsKey(id)) return;
                var ep = Attach(id);
                if (ep == null) return;
                _connectedAt[id] = DateTime.Now;
                _volumeGuard.TryGetPin(id, out var pinned);
                var ds = _settings.Find(id);
                _log.Write($"CONNECTED {Label(ep)}: {pinned}, {(ds.Lock ? "LOCKED" : "log only")}");

                if (DateTime.Now >= _pausedUntil)
                {
                    var roles = _defaultGuard.RolesToRestore(ep.Flow, id, r => CoreAudio.GetDefaultId(_enumerator, ep.Flow, r));
                    foreach (var role in roles)
                    {
                        try { CoreAudio.SetDefault(id, role); }
                        catch (Exception ex) { _log.Write($"ERROR restoring default: {ex.Message}"); }
                    }
                    if (roles.Count > 0)
                        _log.Write($"RESTORED your preferred {FlowWord(ep.Flow)} device \"{ep.Name}\" as default ({string.Join(", ", roles.Select(CoreAudio.RoleName))})");
                }
            }
            else if (_endpoints.TryGetValue(id, out var ep))
            {
                Detach(id);
                _log.Write($"DISCONNECTED {Label(ep)} ({state})");
            }
            RaiseStateChanged();
        }

        // ---------------------------------------------------------------- endpoint management

        private Endpoint Attach(string id)
        {
            var device = CoreAudio.GetDevice(_enumerator, id);
            if (device == null) return null;
            var info = CoreAudio.Describe(device);
            if (info.Flow != EDataFlow.Render && info.Flow != EDataFlow.Capture)
            {
                CoreAudio.Release(device);
                return null;
            }

            var ds = EnsureDeviceSettings(info, quiet: false);
            IAudioEndpointVolume volume;
            try
            {
                volume = CoreAudio.GetEndpointVolume(device);
            }
            catch (Exception ex)
            {
                _log.Write($"ERROR cannot watch \"{info.Name}\": {ex.Message}");
                CoreAudio.Release(device);
                return null;
            }

            var ep = new Endpoint { Id = id, Name = info.Name, Flow = info.Flow, Device = device, Volume = volume };
            ep.Callback = new VolumeCallback(this, id);
            CoreAudio.Check(volume.RegisterControlChangeNotify(ep.Callback), "RegisterControlChangeNotify");

            var state = CoreAudio.GetVolume(volume);
            if (ds.LastLevel.HasValue)
            {
                var last = new VolumeState(ds.LastLevel.Value, ds.LastMuted ?? false);
                if (!last.SameAs(state))
                    _log.Write($"{Label(ep)} {last} -> {state}  changed while DAMN wasn't watching (culprit unknown)");
            }
            ds.LastLevel = state.Level;
            ds.LastMuted = state.Muted;
            _dirty = true;

            _volumeGuard.SetPin(id, state);
            _endpoints[id] = ep;
            return ep;
        }

        private void Detach(string id)
        {
            if (!_endpoints.TryGetValue(id, out var ep)) return;
            _endpoints.Remove(id);
            _volumeGuard.Remove(id);
            try { ep.Volume.UnregisterControlChangeNotify(ep.Callback); } catch { }
            CoreAudio.Release(ep.Volume);
            CoreAudio.Release(ep.Device);
        }

        private DeviceSettings EnsureDeviceSettings(DeviceInfo info, bool quiet)
        {
            var ds = _settings.Find(info.Id);
            if (ds == null)
            {
                ds = new DeviceSettings
                {
                    Id = info.Id,
                    Name = info.Name,
                    Flow = info.Flow,
                    // Mic levels are locked by default. Playback volume changes constantly by your own hand
                    // (keyboard knobs, headset buttons, in-app sliders), so speakers start as "log only".
                    Lock = info.Flow == EDataFlow.Capture,
                    DefaultPolicy = DevicePolicy.Ask,
                    FirstSeen = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                };
                _settings.Devices.Add(ds);
                _dirty = true;
                if (!quiet) _log.Write($"NEW DEVICE seen for the first time: {CoreAudio.FlowName(info.Flow)} \"{info.Name}\"");
            }
            else if (!string.IsNullOrEmpty(info.Name) && info.Name != ds.Name)
            {
                ds.Name = info.Name;
                _dirty = true;
            }
            return ds;
        }

        private bool IsActive(string id)
        {
            if (id == null) return false;
            var dev = CoreAudio.GetDevice(_enumerator, id);
            if (dev == null) return false;
            try
            {
                return dev.GetState(out var state) >= 0 && state == DeviceState.Active;
            }
            finally
            {
                CoreAudio.Release(dev);
            }
        }

        private DevicePolicy PolicyOf(string id) => _settings.Find(id)?.DefaultPolicy ?? DevicePolicy.Ask;

        // ---------------------------------------------------------------- suspects

        private List<Suspect> FindSuspects(Endpoint ep, ProcessRef fg, DateTime now)
        {
            List<StreamHolder> streams;
            try
            {
                streams = CoreAudio.GetSessions(ep.Device)
                    .Where(s => !s.IsSystemSounds && s.State != AudioSessionState.Expired && s.ProcessId > 0)
                    .Select(s => new StreamHolder { ProcessId = s.ProcessId, Name = Foreground.NameOf(s.ProcessId), Active = s.State == AudioSessionState.Active })
                    .ToList();
            }
            catch
            {
                streams = new List<StreamHolder>();
            }
            return SuspectList.Build(ep.Flow, streams, fg.Name, fg.Pid, _tracker.Snapshot(), now, _ownPid);
        }

        // ---------------------------------------------------------------- per-app routing

        /// <summary>
        /// Finds apps that play on the default device although Windows has another device saved for them,
        /// and flips their saved device to default and back so they reopen their stream on the right one.
        /// Also puts back saved devices Windows lost because the drive's volume number changed.
        ///
        /// Cheap by design: an app that ignores its saved device always ends up on a default device, so only the
        /// default devices' sessions are listed. An app's saved device is listed only while that app plays on a
        /// default device (to see whether it plays there too) or while DAMN is fixing it.
        /// </summary>
        private void ScanRoutes()
        {
            if (_settings.DisableRouteFix || _enumerator == null || !AppRouting.Available) return;
            var now = DateTime.Now;
            var paused = now < _pausedUntil;

            if (_defaultsDirty)
            {
                _defaultsDirty = false;
                foreach (var flow in new[] { EDataFlow.Render, EDataFlow.Capture })
                    _currentDefaults[flow] = new HashSet<string>(CoreAudio.AllRoles.Select(r => CoreAudio.GetDefaultId(_enumerator, flow, r)).Where(id => id != null));
            }
            CheckRouteRegistry();
            if (now - _lastPidPrune > TimeSpan.FromSeconds(30)) PruneRoutePids(now);

            // 1. who is on a default device (idle sessions too: a lost route shows up there first)
            var listed = new Dictionary<string, List<SessionInfo>>();
            var seen = new Dictionary<(int Pid, EDataFlow Flow), HashSet<string>>();
            void List(string endpointId, bool addNew)
            {
                if (listed.ContainsKey(endpointId) || !_endpoints.TryGetValue(endpointId, out var ep)) return;
                List<SessionInfo> sessions;
                try { sessions = CoreAudio.GetSessions(ep.Device); } catch { sessions = new List<SessionInfo>(); }
                listed[endpointId] = sessions;
                foreach (var s in sessions)
                {
                    if (s.ProcessId <= 0 || s.ProcessId == _ownPid || s.IsSystemSounds || s.State == AudioSessionState.Expired) continue;
                    var key = (s.ProcessId, ep.Flow);
                    if (!seen.TryGetValue(key, out var active))
                    {
                        if (!addNew) continue;
                        seen[key] = active = new HashSet<string>();
                    }
                    if (s.State == AudioSessionState.Active) active.Add(ep.Id);
                }
            }
            foreach (var pair in _currentDefaults)
            foreach (var id in pair.Value)
                List(id, addNew: true);
            foreach (var key in _routeGuard.Tracked)
                if (!seen.ContainsKey(key)) seen[key] = new HashSet<string>();

            foreach (var pair in seen)
            {
                var key = pair.Key;
                if (_flips.ContainsKey(key)) continue;
                if (!_pidStart.ContainsKey(key.Pid)) _pidStart[key.Pid] = AppRouting.ProcessStartTime(key.Pid);

                var saved = SavedRoute(key.Pid, key.Flow);
                if (saved == null && _routeRestoreChecked.Add(key)) saved = TryRestoreLostRoute(key.Pid, key.Flow, AppRouting.NativeImagePath(key.Pid));

                // 2. only now look at its saved device: does it play there as well?
                if (saved != null && !pair.Value.Contains(saved) && (pair.Value.Count > 0 || _routeGuard.Tracked.Contains(key)))
                    List(saved, addNew: false);

                var defaults = _currentDefaults.TryGetValue(key.Flow, out var d0) ? d0 : new HashSet<string>();
                var obs = new RouteObservation { ProcessId = key.Pid, Flow = key.Flow, SavedId = saved, ActiveOn = pair.Value, Defaults = defaults };
                var d = _routeGuard.Evaluate(obs, paused, now);
                var wrong = pair.Value.FirstOrDefault(id => id != saved && defaults.Contains(id));
                if (d.Action == RouteAction.None) continue; // the app's name costs a process lookup: only when there's something to say
                var header = $"ROUTING {AppLabel(key.Pid)}";
                switch (d.Action)
                {
                    case RouteAction.Flip:
                        StartFlip(key.Pid, key.Flow, now);
                        _log.Write($"{header} plays on \"{NameOf(wrong)}\" (the default) instead of its saved {FlowWord(key.Flow)} device " +
                                   $"\"{NameOf(saved)}\"  FLIPPED to default and back (try {d.Attempt}/{_routeGuard.MaxAttempts})");
                        break;
                    case RouteAction.Fixed:
                        _log.Write($"{header} now plays on its saved device \"{NameOf(saved)}\"  FIXED after {d.Attempt} {(d.Attempt == 1 ? "try" : "tries")}");
                        if (_notified.Add("route:" + Foreground.NameOf(key.Pid)))
                            RaiseNotify("DAMN", $"{Foreground.NameOf(key.Pid)} ignored its saved device and played on the default. Moved it back to \"{NameOf(saved)}\".");
                        break;
                    case RouteAction.GiveUp:
                        _log.Write($"{header} still plays on \"{NameOf(wrong)}\" instead of \"{NameOf(saved)}\"  GAVE UP after {d.Attempt} tries " +
                                   "(DAMN tries again when the app restarts)");
                        RaiseNotify("DAMN: couldn't move an app", $"{Foreground.NameOf(key.Pid)} keeps playing on \"{NameOf(wrong)}\" instead of its saved \"{NameOf(saved)}\".");
                        break;
                }
            }
        }

        /// <summary>
        /// A saved device that disappears from the registry was removed by you (Settings: back to "Default", or the
        /// Reset button). DAMN only removes one during a flip, and puts it back within a second. Remember the removal,
        /// so DAMN never resurrects it from an old entry for another volume number.
        /// </summary>
        private void CheckRouteRegistry()
        {
            if (_routeRegistry == null) _routeRegistry = new RouteRegistryWatch(); // created on the worker thread, which lives as long as DAMN
            if (_routeRegistry.Changed()) _routeRegistryPending = true;
            if (!_routeRegistryPending || _flips.Count > 0) return; // mid-flip the registry is briefly missing the entry
            _routeRegistryPending = false;

            List<SavedRoute> now;
            try { now = AppRouting.ReadRegistry(); } catch { return; }
            if (_routeSnapshot != null)
            {
                var (removed, added) = RouteGuard.DiffRegistry(_routeSnapshot, now);
                foreach (var tail in added)
                    if (_settings.NoRestoreRoutes.Remove(tail)) _dirty = true;
                foreach (var tail in removed)
                {
                    if (!_settings.NoRestoreRoutes.Contains(tail))
                    {
                        _settings.NoRestoreRoutes.Add(tail);
                        _dirty = true;
                    }
                    _log.Write($"ROUTING saved device of \"{System.IO.Path.GetFileName(tail)}\" was removed in Windows, " +
                               "taken as your change: DAMN won't put it back");
                }
            }
            _routeSnapshot = now;
        }

        private void PruneRoutePids(DateTime now)
        {
            _lastPidPrune = now;
            foreach (var pair in _pidStart.ToList())
            {
                if (AppRouting.ProcessStartTime(pair.Key) == pair.Value && pair.Value != 0) continue;
                _pidStart.Remove(pair.Key);
                _routeGuard.Forget(pair.Key);
                _routeRestoreChecked.RemoveWhere(k => k.Item1 == pair.Key);
            }
        }

        private static string SavedRoute(int pid, EDataFlow flow)
            => AppRouting.GetSaved(pid, flow, ERole.Console) ?? AppRouting.GetSaved(pid, flow, ERole.Multimedia);

        private void StartFlip(int pid, EDataFlow flow, DateTime now)
        {
            var saved = CoreAudio.AllRoles
                .Select(r => (Role: r, Id: AppRouting.GetSaved(pid, flow, r)))
                .Where(x => x.Id != null)
                .ToList();
            if (saved.Count == 0) return;
            _flips[(pid, flow)] = (now + FlipHold, saved);
            try
            {
                foreach (var (role, _) in saved) AppRouting.SetSaved(pid, flow, role, null);
            }
            catch (Exception ex)
            {
                _log.Write($"ERROR switching {AppLabel(pid)} to default: {ex.Message}");
                FinishFlips(force: true);
            }
        }

        private void FinishFlips(bool force)
        {
            var now = DateTime.Now;
            foreach (var pair in _flips.Where(f => force || now >= f.Value.At).ToList())
            {
                _flips.Remove(pair.Key);
                foreach (var (role, id) in pair.Value.Saved)
                {
                    try { AppRouting.SetSaved(pair.Key.Item1, pair.Key.Item2, role, id); }
                    catch (Exception ex) { _log.Write($"ERROR putting {AppLabel(pair.Key.Item1)} back on \"{NameOf(id)}\": {ex.Message}"); }
                }
            }
        }

        /// <summary>Windows keys saved devices by \Device\HarddiskVolumeN\... and that number can change between boots.
        /// Then the app silently follows the default. Put back the newest entry for the same path on another volume number.</summary>
        private string TryRestoreLostRoute(int pid, EDataFlow flow, string nativePath)
        {
            var tail = AppRouting.PathTail(nativePath);
            if (tail == null || _settings.NoRestoreRoutes.Contains(tail.ToLowerInvariant())) return null;
            List<SavedRoute> lost;
            try { lost = RouteGuard.PickLostRoutes(AppRouting.ReadRegistry(), nativePath, flow); }
            catch { return null; }
            lost = lost.Where(r => _endpoints.ContainsKey(r.DeviceId)).ToList();
            if (lost.Count == 0) return null;
            try
            {
                foreach (var r in lost) AppRouting.SetSaved(pid, flow, r.Role, r.DeviceId);
            }
            catch (Exception ex)
            {
                _log.Write($"ERROR restoring the saved device of {AppLabel(pid)}: {ex.Message}");
                return null;
            }
            var id = lost.First().DeviceId;
            _log.Write($"ROUTING {AppLabel(pid)} had lost its saved {FlowWord(flow)} device (Windows saved it for " +
                       $"{lost.First().NativePath.Split('\\').Skip(2).FirstOrDefault()}, the drive is now {nativePath.Split('\\').Skip(2).FirstOrDefault()})  " +
                       $"RESTORED \"{NameOf(id)}\"");
            return SavedRoute(pid, flow) ?? id;
        }

        private static string AppLabel(int pid) => $"{Foreground.NameOf(pid)}.exe (pid {pid})";

        public void SetRouteFix(bool enabled) => Post(() =>
        {
            _settings.DisableRouteFix = !enabled;
            _dirty = true;
            if (!enabled) FinishFlips(force: true);
            _log.Write($"fixing apps that ignore their saved device: {(enabled ? "on" : "off")} (set by you)");
            RaiseStateChanged();
        });

        // ---------------------------------------------------------------- log coalescing & housekeeping

        /// <summary>Dragging a slider produces dozens of events per second. Merge them into one line.</summary>
        private void Coalesce(string key, string header, VolumeState from, VolumeState to, string tail, DateTime now)
        {
            if (_coalesced.TryGetValue(key, out var c) && c.Header == header)
            {
                c.To = to;
                c.Tail = tail;
                c.Count++;
                c.Last = now;
                return;
            }
            FlushCoalesced(force: true, onlyKey: key);
            _coalesced[key] = new Coalesced { Header = header, From = from, To = to, Tail = tail, Count = 1, Last = now };
        }

        private void FlushCoalesced(bool force, string onlyKey = null)
        {
            var now = DateTime.Now;
            foreach (var key in _coalesced.Keys.ToList())
            {
                if (onlyKey != null && key != onlyKey) continue;
                var c = _coalesced[key];
                if (!force && now - c.Last < CoalesceQuiet) continue;
                _coalesced.Remove(key);
                var steps = c.Count > 1 ? $" ({c.Count} steps)" : "";
                _log.Write($"{c.Header} {c.From} -> {c.To}{steps}  {c.Tail}");
            }
        }

        private void Housekeeping()
        {
            FlushCoalesced(force: false);
            FinishFlips(force: false);
            if (DateTime.Now - _lastRouteScan >= TimeSpan.FromSeconds(_settings.RouteScanInterval))
            {
                _lastRouteScan = DateTime.Now;
                ScanRoutes();
            }
            if (_pauseEndPending && DateTime.Now >= _pausedUntil)
            {
                _pauseEndPending = false;
                _log.Write("protection resumed");
                RaiseStateChanged();
            }
            if (_dirty && DateTime.Now - _lastSave > TimeSpan.FromSeconds(3)) SaveSettings();
        }

        private void SaveSettings()
        {
            if (!_dirty) return;
            try
            {
                _settings.Save(_settingsPath);
                _dirty = false;
                _lastSave = DateTime.Now;
            }
            catch (Exception ex)
            {
                _log.Write($"ERROR saving settings: {ex.Message}");
                _lastSave = DateTime.Now;
            }
        }

        // ---------------------------------------------------------------- commands from the UI (any thread)

        public EngineSnapshot GetSnapshot() => Invoke(() =>
        {
            var snap = new EngineSnapshot
            {
                PausedUntil = _pausedUntil,
                ProcessTrackingMode = _tracker.Mode,
                RouteFixEnabled = !_settings.DisableRouteFix,
                RouteFixAvailable = AppRouting.Available,
            };
            foreach (var ep in _endpoints.Values.OrderBy(e => e.Flow).ThenBy(e => e.Name))
            {
                var ds = _settings.Find(ep.Id);
                VolumeState current;
                try { current = CoreAudio.GetVolume(ep.Volume); } catch { current = default; }
                snap.Devices.Add(new DeviceSnapshot
                {
                    Id = ep.Id,
                    Name = ep.Name,
                    Flow = ep.Flow,
                    Locked = ds?.Lock ?? false,
                    Current = current,
                    Pinned = _volumeGuard.TryGetPin(ep.Id, out var p) ? p : (VolumeState?)null,
                    StoodDown = _volumeGuard.IsStoodDown(ep.Id),
                    Policy = ds?.DefaultPolicy ?? DevicePolicy.Ask,
                });
            }
            foreach (var flow in new[] { EDataFlow.Capture, EDataFlow.Render })
            foreach (var role in CoreAudio.AllRoles)
            {
                snap.Preferred[(flow, role)] = _defaultGuard.GetPreferred(flow, role);
                snap.CurrentDefault[(flow, role)] = _enumerator == null ? null : CoreAudio.GetDefaultId(_enumerator, flow, role);
                if (_defaultGuard.IsStoodDown(flow, role)) snap.DefaultStoodDown.Add((flow, role));
            }
            return snap;
        }, new EngineSnapshot());

        public void SetLocked(string id, bool locked) => Post(() =>
        {
            var ds = _settings.Find(id);
            if (ds == null || !_endpoints.TryGetValue(id, out var ep)) return;
            ds.Lock = locked;
            _dirty = true;
            var current = CoreAudio.GetVolume(ep.Volume);
            _volumeGuard.SetPin(id, current);
            _log.Write(locked ? $"{Label(ep)} LOCKED by you at {current}" : $"{Label(ep)} unlocked by you (log only)");
            RaiseStateChanged();
        });

        public void SetPinned(string id, VolumeState state) => Post(() =>
        {
            if (!_endpoints.TryGetValue(id, out var ep)) return;
            _volumeGuard.SetPin(id, state);
            CoreAudio.SetVolume(ep.Volume, state, OwnContext);
            Coalesce(id, Label(ep), state, state, "pinned by you from the DAMN tray", DateTime.Now);
            RaiseStateChanged();
        });

        public void Rearm(string id) => Post(() =>
        {
            if (!_endpoints.TryGetValue(id, out var ep)) return;
            var restore = _volumeGuard.Rearm(id);
            if (restore.HasValue) CoreAudio.SetVolume(ep.Volume, restore.Value, OwnContext);
            _log.Write($"{Label(ep)} re-armed by you, restored {restore}");
            RaiseStateChanged();
        });

        public void RearmDefault(EDataFlow flow, ERole role) => Post(() =>
        {
            _defaultGuard.Rearm(flow, role);
            var preferred = _defaultGuard.GetPreferred(flow, role);
            if (preferred != null && IsActive(preferred)) CoreAudio.SetDefault(preferred, role);
            _log.Write($"DEFAULT {FlowWord(flow)} ({CoreAudio.RoleName(role)}) re-armed by you, restored \"{NameOf(preferred)}\"");
            RaiseStateChanged();
        });

        public void SetPreferred(EDataFlow flow, IEnumerable<ERole> roles, string id) => Post(() =>
        {
            foreach (var role in roles)
            {
                _defaultGuard.SetPreferred(flow, role, id);
                CoreAudio.SetDefault(id, role);
                _log.Write($"DEFAULT {FlowWord(flow)} ({CoreAudio.RoleName(role)}) set to \"{NameOf(id)}\" by you from the DAMN tray");
            }
            RaiseStateChanged();
        });

        public void SetPolicy(string id, DevicePolicy policy) => Post(() =>
        {
            var ds = _settings.Find(id);
            if (ds == null) return;
            ds.DefaultPolicy = policy;
            _dirty = true;
            _log.Write($"\"{ds.Name}\" may become default: {PolicyWord(policy)} (set by you)");
            RaiseStateChanged();
        });

        public void ResolvePrompt(string id, PromptChoice choice) => Post(() =>
        {
            _pendingPrompts.TryGetValue(id, out var pending);
            _pendingPrompts.Remove(id);
            var ds = _settings.Find(id);
            var name = NameOf(id);

            switch (choice)
            {
                case PromptChoice.AllowAlways:
                    if (ds != null) ds.DefaultPolicy = DevicePolicy.Allow;
                    if (pending != null)
                    {
                        foreach (var role in pending.Roles)
                        {
                            _defaultGuard.SetPreferred(pending.Flow, role, id);
                            try { CoreAudio.SetDefault(id, role); }
                            catch (Exception ex) { _log.Write($"ERROR switching to \"{name}\": {ex.Message}"); }
                        }
                    }
                    _log.Write($"you chose: use \"{name}\" and always allow it to become default");
                    break;
                case PromptChoice.DenyAlways:
                    if (ds != null) ds.DefaultPolicy = DevicePolicy.Deny;
                    _log.Write($"you chose: never let \"{name}\" become default");
                    break;
                default:
                    _log.Write($"\"{name}\" stays switched back for now (DAMN asks again next time)");
                    break;
            }
            _dirty = true;
            RaiseStateChanged();
        });

        public void Pause(TimeSpan duration) => Post(() =>
        {
            _pausedUntil = DateTime.Now + duration;
            _pauseEndPending = true;
            _log.Write($"protection PAUSED by you until {_pausedUntil:HH:mm:ss}; changes meanwhile are accepted and pinned");
            RaiseStateChanged();
        });

        public void Mark(string text) => Post(() => _log.Write($"--- {text} ---"));

        // ---------------------------------------------------------------- helpers

        private void RaiseNotify(string title, string text)
        {
            try { Notify?.Invoke(title, text); } catch { }
        }

        private void RaiseStateChanged()
        {
            try { StateChanged?.Invoke(); } catch { }
        }

        private string NameOf(string id)
        {
            if (id == null) return "(none)";
            if (_endpoints.TryGetValue(id, out var ep)) return ep.Name;
            return _settings.Find(id)?.Name ?? id;
        }

        private static string Label(Endpoint ep) => $"{CoreAudio.FlowName(ep.Flow)} \"{ep.Name}\"";

        private static string FlowWord(EDataFlow flow) => flow == EDataFlow.Capture ? "recording" : "playback";

        public static string PolicyWord(DevicePolicy p) => p == DevicePolicy.Allow ? "always" : p == DevicePolicy.Deny ? "never" : "ask";
    }
}
