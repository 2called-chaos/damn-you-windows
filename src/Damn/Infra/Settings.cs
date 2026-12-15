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
