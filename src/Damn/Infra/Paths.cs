using System;
using System.IO;
using System.Reflection;

namespace Damn.Infra
{
    /// <summary>Where DAMN keeps its log and settings: next to damn.exe if writable, else %LOCALAPPDATA%\DAMN.</summary>
    public static class Paths
    {
        public static string ExePath { get; } = Assembly.GetEntryAssembly()?.Location ?? "damn.exe";

        public static string DataDir { get; } = ResolveDataDir();

        public static string LogFile => Path.Combine(DataDir, "damn.log");

        public static string SettingsFile => Path.Combine(DataDir, "damn.settings.json");

        private static string ResolveDataDir()
        {
            var exeDir = Path.GetDirectoryName(ExePath);
            if (!string.IsNullOrEmpty(exeDir) && IsWritable(exeDir)) return exeDir;

            var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DAMN");
            Directory.CreateDirectory(fallback);
            return fallback;
        }

        private static bool IsWritable(string dir)
        {
            try
            {
                var probe = Path.Combine(dir, $".damn-write-test-{Guid.NewGuid():N}");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
