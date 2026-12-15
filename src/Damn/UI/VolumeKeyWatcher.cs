using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace Damn.UI
{
    /// <summary>
    /// Notices when you press a volume/media key, so playback volume changes right after it count as yours.
    /// Uses Raw Input (a normal window message in DAMN's own process), not a hook, and never records which
    /// other keys are pressed: anything that isn't a volume key is ignored on the spot.
    /// </summary>
    public sealed class VolumeKeyWatcher : NativeWindow, IDisposable
    {
        private const int WM_INPUT = 0x00FF;
        private const uint RIDEV_INPUTSINK = 0x00000100;
        private const uint RID_INPUT = 0x10000003;
        private const uint RIM_TYPEKEYBOARD = 1;
        private const uint RIM_TYPEHID = 2;
        private const ushort VK_VOLUME_MUTE = 0xAD, VK_VOLUME_DOWN = 0xAE, VK_VOLUME_UP = 0xAF;

        private long _lastTicks;

        public VolumeKeyWatcher()
        {
            CreateHandle(new CreateParams { Caption = "DAMN volume keys" });
            var devices = new[]
            {
                // Generic desktop / keyboard
                new RAWINPUTDEVICE { UsagePage = 0x01, Usage = 0x06, Flags = RIDEV_INPUTSINK, Target = Handle },
                // Consumer control (media keys, volume knobs)
                new RAWINPUTDEVICE { UsagePage = 0x0C, Usage = 0x01, Flags = RIDEV_INPUTSINK, Target = Handle },
            };
            RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        }

        /// <summary>Time since the last volume key press, or null if none seen yet.</summary>
        public TimeSpan? Age()
        {
            var t = Interlocked.Read(ref _lastTicks);
            return t == 0 ? (TimeSpan?)null : DateTime.UtcNow - new DateTime(t, DateTimeKind.Utc);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_INPUT)
            {
                try { Inspect(m.LParam); } catch { }
            }
            base.WndProc(ref m);
        }

        private void Inspect(IntPtr hRawInput)
        {
            uint size = 0;
            var headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
            GetRawInputData(hRawInput, RID_INPUT, IntPtr.Zero, ref size, headerSize);
            if (size == 0) return;
            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (GetRawInputData(hRawInput, RID_INPUT, buffer, ref size, headerSize) != size) return;
                var header = Marshal.PtrToStructure<RAWINPUTHEADER>(buffer);
                bool isVolume = false;
                if (header.Type == RIM_TYPEKEYBOARD)
                {
                    // RAWKEYBOARD: MakeCode(2) Flags(2) Reserved(2) VKey(2) ...
                    var vkey = (ushort)Marshal.ReadInt16(buffer, (int)headerSize + 6);
                    isVolume = vkey == VK_VOLUME_UP || vkey == VK_VOLUME_DOWN || vkey == VK_VOLUME_MUTE;
                }
                else if (header.Type == RIM_TYPEHID)
                {
                    // Consumer control report (volume knob, media keys). Not parsed: any such input counts.
                    isVolume = true;
                }
                if (isVolume) Interlocked.Exchange(ref _lastTicks, DateTime.UtcNow.Ticks);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        public void Dispose() => DestroyHandle();

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICE
        {
            public ushort UsagePage;
            public ushort Usage;
            public uint Flags;
            public IntPtr Target;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTHEADER
        {
            public uint Type;
            public uint Size;
            public IntPtr Device;
            public IntPtr WParam;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);

        [DllImport("user32.dll")]
        private static extern uint GetRawInputData(IntPtr hRawInput, uint command, IntPtr data, ref uint size, uint headerSize);
    }
}
