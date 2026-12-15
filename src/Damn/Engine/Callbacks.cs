using System;
using System.Runtime.InteropServices;
using Damn.Audio;

namespace Damn.Engine
{
    // These are called by Windows on its own worker threads. They only capture what they must right now
    // (the notification data and who is in the foreground) and hand everything else to the engine's queue.

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    internal sealed class NotificationClient : IMMNotificationClient
    {
        private readonly AudioEngine _engine;

        public NotificationClient(AudioEngine engine)
        {
            _engine = engine;
        }

        public int OnDeviceStateChanged(string deviceId, DeviceState newState)
        {
            Safe(() => _engine.OnDeviceStateChanged(deviceId, newState));
            return 0;
        }

        public int OnDeviceAdded(string deviceId)
        {
            Safe(() => _engine.OnDeviceAdded(deviceId));
            return 0;
        }

        public int OnDeviceRemoved(string deviceId)
        {
            Safe(() => _engine.OnDeviceRemoved(deviceId));
            return 0;
        }

        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string defaultDeviceId)
        {
            Safe(() => _engine.OnDefaultDeviceChanged(flow, role, defaultDeviceId));
            return 0;
        }

        public int OnPropertyValueChanged(string deviceId, PropertyKey key) => 0;

        private static void Safe(Action a)
        {
            try { a(); } catch { /* never throw into Windows */ }
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    internal sealed class VolumeCallback : IAudioEndpointVolumeCallback
    {
        private readonly AudioEngine _engine;
        private readonly string _deviceId;

        public VolumeCallback(AudioEngine engine, string deviceId)
        {
            _engine = engine;
            _deviceId = deviceId;
        }

        public int OnNotify(IntPtr notifyData)
        {
            try
            {
                if (notifyData != IntPtr.Zero)
                    _engine.OnVolumeNotify(_deviceId, VolumeNotification.Parse(notifyData));
            }
            catch
            {
            }
            return 0;
        }
    }
}
