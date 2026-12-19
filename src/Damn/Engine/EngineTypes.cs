using System;
using System.Collections.Generic;
using Damn.Audio;
using Damn.Policy;

namespace Damn.Engine
{
    /// <summary>"Windows made X your default. Keep it?"</summary>
    public sealed class DefaultPrompt
    {
        public string DeviceId;
        public string DeviceName;
        public string PreferredName;
        public EDataFlow Flow;
    }

    public enum PromptChoice
    {
        /// <summary>Use the new device, and allow it to become default in future.</summary>
        AllowAlways,
        /// <summary>Keep switching back, and never ask again for this device.</summary>
        DenyAlways,
        /// <summary>Switched back this time; ask again next time (also used when the prompt times out).</summary>
        NotNow,
    }

    public sealed class DeviceSnapshot
    {
        public string Id;
        public string Name;
        public EDataFlow Flow;
        public bool Locked;
        public VolumeState Current;
        public VolumeState? Pinned;
        public bool StoodDown;
        public DevicePolicy Policy;
    }

    public sealed class EngineSnapshot
    {
        public List<DeviceSnapshot> Devices = new List<DeviceSnapshot>();
        public Dictionary<(EDataFlow, ERole), string> Preferred = new Dictionary<(EDataFlow, ERole), string>();
        public Dictionary<(EDataFlow, ERole), string> CurrentDefault = new Dictionary<(EDataFlow, ERole), string>();
        public HashSet<(EDataFlow, ERole)> DefaultStoodDown = new HashSet<(EDataFlow, ERole)>();
        public DateTime PausedUntil;
        public string ProcessTrackingMode;
        public bool RouteFixEnabled;
        public bool RouteFixAvailable;
    }
}
