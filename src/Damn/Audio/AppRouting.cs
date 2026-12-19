using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Damn.Audio
{
    /// <summary>One app's saved output/input device, as Windows keeps it in the registry.</summary>
    public sealed class SavedRoute
    {
        /// <summary>Exe path as Windows stores it: \Device\HarddiskVolumeN\...</summary>
        public string NativePath;
        public EDataFlow Flow;
        public ERole Role;
        /// <summary>Core Audio device id, e.g. {0.0.0.00000000}.{guid}</summary>
        public string DeviceId;
        public DateTime Written;
    }

    /// <summary>
    /// Tells cheaply whether Windows changed any saved route since the last call, so the registry is only read when
    /// something happened. Must be created and polled on the same long-lived thread (Windows ends the watch when the
    /// thread that started it exits).
    /// </summary>
    public sealed class RouteRegistryWatch : IDisposable
    {
        private const uint NotifyName = 0x1, NotifyLastSet = 0x4;
        private readonly RegistryKey _key;
        private readonly System.Threading.AutoResetEvent _event = new System.Threading.AutoResetEvent(false);
        private bool _armed;

        public RouteRegistryWatch()
        {
            // Watch the parent: DefaultEndpoint doesn't exist until the first app gets a saved device.
            _key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Multimedia\Audio");
            Arm();
        }

        private void Arm()
        {
            _armed = _key != null &&
                     AppRouting.RegNotifyChangeKeyValue(_key.Handle, true, NotifyName | NotifyLastSet, _event.SafeWaitHandle, true) == 0;
        }

        /// <summary>True once after every change (and always if watching isn't possible).</summary>
        public bool Changed()
        {
            if (!_armed)
            {
                Arm();
                return true;
            }
            if (!_event.WaitOne(0)) return false;
            Arm();
            return true;
        }

        public void Dispose()
        {
            _key?.Dispose();
            _event.Dispose();
        }
    }

    /// <summary>
    /// Per-app device routing ("App volume and device preferences" in Windows Settings).
    /// Uses the undocumented Windows.Media.Internal.AudioPolicyConfig factory, the same one EarTrumpet and
    /// SoundVolumeView use. Its methods are called through the vtable by slot number, because only the
    /// interface IID changed between Windows builds, not the layout.
    /// </summary>
    public static class AppRouting
    {
        private const string MmDevApiToken = @"\\?\SWD#MMDEVAPI#";
        private const string RenderInterface = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
        private const string CaptureInterface = "#{2eef81be-33fa-4800-9670-1cd474972c3f}";
        private const string RegistryPath = @"Software\Microsoft\Multimedia\Audio\DefaultEndpoint";

        // IUnknown (3) + IInspectable (3) + 19 methods we don't use, then:
        private const int SlotSetPersisted = 25;
        private const int SlotGetPersisted = 26;

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetPersistedFn(IntPtr self, uint processId, EDataFlow flow, ERole role, IntPtr deviceId);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetPersistedFn(IntPtr self, uint processId, EDataFlow flow, ERole role, out IntPtr deviceId);

        private static IntPtr _factory;
        private static SetPersistedFn _set;
        private static GetPersistedFn _get;
        private static string _initError;

        public static bool Available => EnsureFactory();
        public static string InitError => _initError;

        /// <summary>The device Windows has saved for this process, or null if it follows the default.</summary>
        public static string GetSaved(int pid, EDataFlow flow, ERole role)
        {
            if (!EnsureFactory()) return null;
            var hr = _get(_factory, (uint)pid, flow, role, out var hstring);
            if (hr < 0 || hstring == IntPtr.Zero) return null;
            try
            {
                var raw = WindowsGetStringRawBuffer(hstring, out var length);
                return ParseDeviceId(raw == IntPtr.Zero ? null : Marshal.PtrToStringUni(raw, (int)length));
            }
            finally
            {
                WindowsDeleteString(hstring);
            }
        }

        /// <summary>Saves a device for this process (null: follow the default). Windows tells the app right away.</summary>
        public static void SetSaved(int pid, EDataFlow flow, ERole role, string deviceId)
        {
            if (!EnsureFactory()) throw new InvalidOperationException("per-app routing unavailable: " + _initError);
            var hstring = IntPtr.Zero;
            try
            {
                if (!string.IsNullOrEmpty(deviceId))
                {
                    var full = MmDevApiToken + deviceId + (flow == EDataFlow.Capture ? CaptureInterface : RenderInterface);
                    CoreAudio.Check(WindowsCreateString(full, full.Length, out hstring), "WindowsCreateString");
                }
                CoreAudio.Check(_set(_factory, (uint)pid, flow, role, hstring), "SetPersistedDefaultAudioEndpoint");
            }
            finally
            {
                if (hstring != IntPtr.Zero) WindowsDeleteString(hstring);
            }
        }

        /// <summary>\\?\SWD#MMDEVAPI#{0.0.0.00000000}.{guid}#{interface} -> {0.0.0.00000000}.{guid}</summary>
        public static string ParseDeviceId(string persisted)
        {
            if (string.IsNullOrEmpty(persisted)) return null;
            var s = persisted;
            if (s.StartsWith(MmDevApiToken, StringComparison.OrdinalIgnoreCase)) s = s.Substring(MmDevApiToken.Length);
            var hash = s.IndexOf('#');
            if (hash >= 0) s = s.Substring(0, hash);
            return s.Length == 0 ? null : s;
        }

        /// <summary>The part of a \Device\HarddiskVolumeN\... path after the volume, which survives volume renumbering.</summary>
        public static string PathTail(string nativePath)
        {
            if (nativePath == null) return null;
            var m = Regex.Match(nativePath, @"^\\Device\\[^\\]+\\(.+)$");
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>Exe path the way Windows keys saved routes (\Device\HarddiskVolumeN\...), or null.</summary>
        public static string NativeImagePath(int pid)
        {
            var h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, (uint)pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                var size = (uint)sb.Capacity;
                return QueryFullProcessImageNameW(h, 1 /* PROCESS_NAME_NATIVE */, sb, ref size) ? sb.ToString() : null;
            }
            finally
            {
                CloseHandle(h);
            }
        }

        /// <summary>Every saved route in the registry, including stale ones for old volume numbers.</summary>
        public static List<SavedRoute> ReadRegistry()
        {
            var result = new List<SavedRoute>();
            using (var root = Registry.CurrentUser.OpenSubKey(RegistryPath))
            {
                if (root == null) return result;
                foreach (var name in root.GetSubKeyNames())
                {
                    try
                    {
                        using (var key = root.OpenSubKey(name))
                        {
                            if (key == null || !(key.GetValue("") is string path)) continue;
                            var written = LastWrite(key);
                            foreach (var valueName in key.GetValueNames())
                            {
                                // "RRR_FFF" = role_flow (000_000 = console playback). "_p" values are property keys.
                                var m = Regex.Match(valueName, @"^(\d{3})_(\d{3})$");
                                if (!m.Success) continue;
                                var id = ParseDeviceId(key.GetValue(valueName) as string);
                                if (id == null) continue;
                                result.Add(new SavedRoute
                                {
                                    NativePath = path,
                                    Role = (ERole)int.Parse(m.Groups[1].Value),
                                    Flow = (EDataFlow)int.Parse(m.Groups[2].Value),
                                    DeviceId = id,
                                    Written = written,
                                });
                            }
                        }
                    }
                    catch
                    {
                        // one unreadable key shouldn't hide the others
                    }
                }
            }
            return result;
        }

        /// <summary>When the process was started (FILETIME), or 0 if it isn't running. Tells a reused pid from the old process.</summary>
        public static long ProcessStartTime(int pid)
        {
            var h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, (uint)pid);
            if (h == IntPtr.Zero) return 0;
            try
            {
                if (GetExitCodeProcess(h, out var code) && code != 259 /* STILL_ACTIVE */) return 0;
                return GetProcessTimes(h, out var created, out _, out _, out _) ? created : 0;
            }
            finally
            {
                CloseHandle(h);
            }
        }

        private static bool EnsureFactory()
        {
            if (_factory != IntPtr.Zero) return true;
            if (_initError != null) return false;
            var name = "Windows.Media.Internal.AudioPolicyConfig";
            var hName = IntPtr.Zero;
            try
            {
                // The interface IID changed in build 21390 (Windows 11 dev); the vtable layout did not.
                var iid = Environment.OSVersion.Version.Build >= 21390
                    ? new Guid("ab3d4648-e242-459f-b02f-541c70306324")
                    : new Guid("2a59116d-6c4f-45e0-a74f-707e3fef9258");
                CoreAudio.Check(WindowsCreateString(name, name.Length, out hName), "WindowsCreateString");
                var hr = RoGetActivationFactory(hName, ref iid, out var factory);
                if (hr == unchecked((int)0x800401F0)) // CO_E_NOTINITIALIZED
                {
                    RoInitialize(1 /* multithreaded */);
                    hr = RoGetActivationFactory(hName, ref iid, out factory);
                }
                CoreAudio.Check(hr, "RoGetActivationFactory(AudioPolicyConfig)");
                var vtable = Marshal.ReadIntPtr(factory);
                _set = Marshal.GetDelegateForFunctionPointer<SetPersistedFn>(Marshal.ReadIntPtr(vtable, SlotSetPersisted * IntPtr.Size));
                _get = Marshal.GetDelegateForFunctionPointer<GetPersistedFn>(Marshal.ReadIntPtr(vtable, SlotGetPersisted * IntPtr.Size));
                _factory = factory; // kept for the life of the process
                return true;
            }
            catch (Exception ex)
            {
                _initError = ex.Message;
                return false;
            }
            finally
            {
                if (hName != IntPtr.Zero) WindowsDeleteString(hName);
            }
        }

        private static DateTime LastWrite(RegistryKey key)
        {
            try
            {
                if (RegQueryInfoKey(key.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                        IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var ft) == 0)
                    return DateTime.FromFileTime(ft);
            }
            catch
            {
            }
            return DateTime.MinValue;
        }

        [DllImport("combase.dll")]
        private static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);

        [DllImport("combase.dll")]
        private static extern int RoInitialize(int initType);

        [DllImport("combase.dll", CharSet = CharSet.Unicode)]
        private static extern int WindowsCreateString(string source, int length, out IntPtr hstring);

        [DllImport("combase.dll")]
        private static extern int WindowsDeleteString(IntPtr hstring);

        [DllImport("combase.dll")]
        private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

        [DllImport("kernel32.dll")]
        private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder name, ref uint size);

        [DllImport("kernel32.dll")]
        private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

        [DllImport("kernel32.dll")]
        private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

        [DllImport("advapi32.dll")]
        internal static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key, bool watchSubtree, uint filter,
            Microsoft.Win32.SafeHandles.SafeWaitHandle evt, bool asynchronous);

        [DllImport("advapi32.dll")]
        private static extern int RegQueryInfoKey(SafeRegistryHandle key, IntPtr cls, IntPtr clsLen, IntPtr reserved, IntPtr subKeys,
            IntPtr maxSubKeyLen, IntPtr maxClassLen, IntPtr values, IntPtr maxValueNameLen, IntPtr maxValueLen,
            IntPtr securityDescriptor, out long lastWriteTime);
    }
}
