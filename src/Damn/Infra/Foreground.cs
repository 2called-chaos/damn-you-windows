using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Damn.Infra
{
    public struct ProcessRef
    {
        public int Pid;
        public string Name;

        public override string ToString() => Pid > 0 ? $"{Name}.exe (pid {Pid})" : "unknown";
    }

    /// <summary>Which process owns the foreground window. Handles UWP apps (Settings) hosted by ApplicationFrameHost.</summary>
    public static class Foreground
    {
        public static ProcessRef Get()
        {
            try
            {
                var hwnd = GetForegroundWindow();
                if (hwnd == IntPtr.Zero) return default;
                GetWindowThreadProcessId(hwnd, out var pid);
                var name = NameOf((int)pid);

                if (string.Equals(name, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                {
                    // The real UWP app (e.g. SystemSettings) is a child window owned by another process.
                    uint hostPid = pid, realPid = 0;
                    EnumChildWindows(hwnd, (child, _) =>
                    {
                        GetWindowThreadProcessId(child, out var childPid);
                        if (childPid != hostPid)
                        {
                            realPid = childPid;
                            return false;
                        }
                        return true;
                    }, IntPtr.Zero);
                    if (realPid != 0)
                    {
                        pid = realPid;
                        name = NameOf((int)pid);
                    }
                }

                return new ProcessRef { Pid = (int)pid, Name = name };
            }
            catch
            {
                return default;
            }
        }

        public static string NameOf(int pid)
        {
            try
            {
                using (var p = Process.GetProcessById(pid))
                    return p.ProcessName;
            }
            catch
            {
                return $"pid{pid}";
            }
        }

        public static bool IsElevated()
        {
            using (var id = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);
    }
}
