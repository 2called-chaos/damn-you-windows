// Friendly wrappers around the raw Core Audio COM interfaces.
// Shared between damn.exe and the damn-poke test tool, so keep it free of app dependencies.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Damn.Audio
{
    public sealed class DeviceInfo
    {
        public string Id;
        public string Name;
        public EDataFlow Flow;
        public DeviceState State;

        public override string ToString() => $"{Name} [{Flow}, {State}]";
    }

    public struct VolumeState
    {
        public const float Epsilon = 0.005f; // half a percent

        public float Level; // 0.0 .. 1.0
        public bool Muted;

        public VolumeState(float level, bool muted)
        {
            Level = level;
            Muted = muted;
        }

        public bool SameAs(VolumeState other) => Muted == other.Muted && Math.Abs(Level - other.Level) < Epsilon;

        public int Percent => (int)Math.Round(Level * 100);

        public override string ToString() => Muted ? $"{Percent}% (muted)" : $"{Percent}%";
    }

    public sealed class SessionInfo
    {
        public int ProcessId;
        public AudioSessionState State;
        public bool IsSystemSounds;
    }

    /// <summary>Parsed AUDIO_VOLUME_NOTIFICATION_DATA.</summary>
    public struct VolumeNotification
    {
        public Guid EventContext;
        public VolumeState State;

        public static VolumeNotification Parse(IntPtr data)
        {
            // struct { GUID guidEventContext; BOOL bMuted; float fMasterVolume; UINT nChannels; float afChannelVolumes[]; }
            var context = Marshal.PtrToStructure<Guid>(data);
            var muted = Marshal.ReadInt32(data, 16) != 0;
            var level = BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(data, 20)), 0);
            return new VolumeNotification { EventContext = context, State = new VolumeState(level, muted) };
        }
    }

    public static class CoreAudio
    {
        public static readonly ERole[] AllRoles = { ERole.Console, ERole.Multimedia, ERole.Communications };

        public static IMMDeviceEnumerator CreateEnumerator() => (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();

        public static void Check(int hr, string what)
        {
            if (hr < 0) throw new COMException($"{what} failed (0x{hr:X8})", hr);
        }

        public static List<DeviceInfo> ListDevices(IMMDeviceEnumerator enumerator, EDataFlow flow, DeviceState mask)
        {
            var result = new List<DeviceInfo>();
            Check(enumerator.EnumAudioEndpoints(flow, mask, out var collection), "EnumAudioEndpoints");
            try
            {
                Check(collection.GetCount(out var count), "GetCount");
                for (uint i = 0; i < count; i++)
                {
                    if (collection.Item(i, out var device) < 0) continue;
                    try
                    {
                        result.Add(Describe(device));
                    }
                    finally
                    {
                        Release(device);
                    }
                }
            }
            finally
            {
                Release(collection);
            }
            return result;
        }

        public static DeviceInfo Describe(IMMDevice device)
        {
            device.GetId(out var id);
            device.GetState(out var state);
            return new DeviceInfo { Id = id, Name = GetFriendlyName(device) ?? id, Flow = GetFlow(device), State = state };
        }

        public static IMMDevice GetDevice(IMMDeviceEnumerator enumerator, string id)
        {
            return enumerator.GetDevice(id, out var device) >= 0 ? device : null;
        }

        public static string GetDefaultId(IMMDeviceEnumerator enumerator, EDataFlow flow, ERole role)
        {
            if (enumerator.GetDefaultAudioEndpoint(flow, role, out var device) < 0 || device == null) return null;
            try
            {
                device.GetId(out var id);
                return id;
            }
            finally
            {
                Release(device);
            }
        }

        public static EDataFlow GetFlow(IMMDevice device)
        {
            if (device is IMMEndpoint endpoint && endpoint.GetDataFlow(out var flow) >= 0) return flow;
            return EDataFlow.All;
        }

        public static string GetFriendlyName(IMMDevice device)
        {
            if (device.OpenPropertyStore(0 /* STGM_READ */, out var store) < 0 || store == null) return null;
            try
            {
                var key = PropertyKeys.DeviceFriendlyName;
                if (store.GetValue(ref key, out var value) < 0) return null;
                try
                {
                    return value.GetString();
                }
                finally
                {
                    NativeOle.PropVariantClear(ref value);
                }
            }
            finally
            {
                Release(store);
            }
        }

        public static IAudioEndpointVolume GetEndpointVolume(IMMDevice device)
        {
            var iid = ComIds.IAudioEndpointVolume;
            Check(device.Activate(ref iid, ComIds.CLSCTX_ALL, IntPtr.Zero, out var obj), "Activate(IAudioEndpointVolume)");
            return (IAudioEndpointVolume)obj;
        }

        public static VolumeState GetVolume(IAudioEndpointVolume volume)
        {
            volume.GetMasterVolumeLevelScalar(out var level);
            volume.GetMute(out var muted);
            return new VolumeState(level, muted);
        }

        /// <summary>Sets level and mute, tagging the change with <paramref name="context"/> so listeners can recognise it.</summary>
        public static void SetVolume(IAudioEndpointVolume volume, VolumeState target, Guid context)
        {
            var current = GetVolume(volume);
            if (Math.Abs(current.Level - target.Level) >= VolumeState.Epsilon / 2)
                Check(volume.SetMasterVolumeLevelScalar(Clamp(target.Level), ref context), "SetMasterVolumeLevelScalar");
            if (current.Muted != target.Muted)
                Check(volume.SetMute(target.Muted, ref context), "SetMute");
        }

        public static List<SessionInfo> GetSessions(IMMDevice device)
        {
            var result = new List<SessionInfo>();
            var iid = ComIds.IAudioSessionManager2;
            if (device.Activate(ref iid, ComIds.CLSCTX_ALL, IntPtr.Zero, out var obj) < 0) return result;
            var manager = (IAudioSessionManager2)obj;
            try
            {
                if (manager.GetSessionEnumerator(out var sessions) < 0 || sessions == null) return result;
                try
                {
                    sessions.GetCount(out var count);
                    for (int i = 0; i < count; i++)
                    {
                        if (sessions.GetSession(i, out var raw) < 0 || raw == null) continue;
                        try
                        {
                            if (!(raw is IAudioSessionControl2 control)) continue;
                            control.GetState(out var state);
                            control.GetProcessId(out var pid);
                            result.Add(new SessionInfo
                            {
                                ProcessId = (int)pid,
                                State = state,
                                IsSystemSounds = control.IsSystemSoundsSession() == 0, // S_OK means yes
                            });
                        }
                        finally
                        {
                            Release(raw);
                        }
                    }
                }
                finally
                {
                    Release(sessions);
                }
            }
            finally
            {
                Release(manager);
            }
            return result;
        }

        public static void SetDefault(string deviceId, ERole role)
        {
            var policy = (IPolicyConfig)new PolicyConfigClientComObject();
            try
            {
                Check(policy.SetDefaultEndpoint(deviceId, role), "SetDefaultEndpoint");
            }
            finally
            {
                Release(policy);
            }
        }

        public static void Release(object comObject)
        {
            if (comObject != null && Marshal.IsComObject(comObject)) Marshal.ReleaseComObject(comObject);
        }

        private static float Clamp(float v) => v < 0 ? 0 : v > 1 ? 1 : v;

        public static string FlowName(EDataFlow flow) => flow == EDataFlow.Capture ? "MIC" : flow == EDataFlow.Render ? "SPEAKER" : "DEVICE";

        public static string RoleName(ERole role) => role == ERole.Communications ? "communications" : role == ERole.Multimedia ? "multimedia" : "default";
    }
}
