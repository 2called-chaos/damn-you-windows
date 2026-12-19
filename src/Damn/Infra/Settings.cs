using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using Damn.Audio;
using Damn.Policy;

namespace Damn.Infra
{
    [DataContract]
    public sealed class DeviceSettings
    {
        [DataMember(Order = 1)] public string Id;
        [DataMember(Order = 2)] public string Name;
        [DataMember(Order = 3)] public EDataFlow Flow;
        /// <summary>Revert volume/mute changes that weren't made by you.</summary>
        [DataMember(Order = 4)] public bool Lock;
        /// <summary>What to do when this device becomes the default without you asking.</summary>
        [DataMember(Order = 5)] public DevicePolicy DefaultPolicy;
        [DataMember(Order = 6)] public string FirstSeen;
        /// <summary>Last level DAMN saw, to spot changes made while DAMN wasn't running.</summary>
        [DataMember(Order = 7)] public float? LastLevel;
        [DataMember(Order = 8)] public bool? LastMuted;
    }

    [DataContract]
    public sealed class Settings
    {
        [DataMember(Order = 1)] public List<DeviceSettings> Devices = new List<DeviceSettings>();
        /// <summary>Turns off fixing apps that ignore their saved device. (Negative, so a missing value means on.)</summary>
        [DataMember(Order = 2)] public bool DisableRouteFix;
        /// <summary>Exe paths (after the volume) whose saved device you removed: don't restore them from old entries.</summary>
        [DataMember(Order = 3)] public List<string> NoRestoreRoutes = new List<string>();
        /// <summary>Seconds between checks for apps playing on the default instead of their saved device. 0 = default (2).</summary>
        [DataMember(Order = 4)] public int RouteScanSeconds;

        public const int DefaultRouteScanSeconds = 2;
        public int RouteScanInterval => RouteScanSeconds > 0 ? Math.Min(RouteScanSeconds, 3600) : DefaultRouteScanSeconds;

        public DeviceSettings Find(string id) => Devices.FirstOrDefault(d => d.Id == id);

        public static Settings Load(string path)
        {
            try
            {
                if (!File.Exists(path)) return new Settings();
                using (var fs = File.OpenRead(path))
                {
                    var s = (Settings)Serializer().ReadObject(fs);
                    s.Devices = s.Devices ?? new List<DeviceSettings>();
                    s.NoRestoreRoutes = s.NoRestoreRoutes ?? new List<string>();
                    return s;
                }
            }
            catch
            {
                // Corrupt settings: keep a copy and start fresh rather than refusing to run.
                try { File.Copy(path, path + ".broken", true); } catch { }
                return new Settings();
            }
        }

        public void Save(string path)
        {
            var tmp = path + ".tmp";
            using (var fs = File.Create(tmp))
            using (var writer = JsonReaderWriterFactory.CreateJsonWriter(fs, Encoding.UTF8, false, true, "  "))
            {
                Serializer().WriteObject(writer, this);
                writer.Flush();
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        private static DataContractJsonSerializer Serializer() => new DataContractJsonSerializer(typeof(Settings));
    }
}
