using System;
using System.Collections.Generic;
using Damn.Audio;

namespace Damn.Policy
{
    public enum ChangeKind
    {
        Volume,
        DefaultDevice,
    }

    public struct UserVerdict
    {
        public bool ByUser;
        public string Reason; // e.g. "Sound control panel in foreground"

        public static UserVerdict No => new UserVerdict { ByUser = false };
    }

    /// <summary>
    /// Windows doesn't tell us who changed a setting. This guesses whether it was *you*:
    /// a Windows sound UI was in the foreground, or you just pressed a volume key.
    /// </summary>
    public static class UserChangeDetector
    {
        public static readonly TimeSpan VolumeKeyWindow = TimeSpan.FromSeconds(2);

        // Windows' own sound UIs. Process names, lower case, without ".exe".
        private static readonly Dictionary<string, string> SoundUis = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["sndvol"] = "volume mixer",
            ["systemsettings"] = "Windows Settings",
            ["rundll32"] = "Sound control panel",
            ["mmc"] = "management console",
            // DAMN itself is deliberately NOT here: its own changes carry DAMN's event context instead,
            // and having the log window focused must not whitelist a culprit.
        };

        // Shell surfaces that can change *playback* volume/default (taskbar flyout, quick settings), but not the mic.
        private static readonly Dictionary<string, string> ShellUis = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["explorer"] = "taskbar volume flyout",
            ["shellexperiencehost"] = "Windows quick settings",
        };

        public static UserVerdict Classify(EDataFlow flow, ChangeKind kind, string foregroundProcess, TimeSpan? sinceVolumeKey)
        {
            var name = Normalize(foregroundProcess);

            if (name != null && SoundUis.TryGetValue(name, out var ui))
                return new UserVerdict { ByUser = true, Reason = $"{ui} was in the foreground" };

            if (flow == EDataFlow.Render)
            {
                if (name != null && ShellUis.TryGetValue(name, out var shell))
                    return new UserVerdict { ByUser = true, Reason = $"{shell} was in the foreground" };

                if (kind == ChangeKind.Volume && sinceVolumeKey.HasValue && sinceVolumeKey.Value <= VolumeKeyWindow)
                    return new UserVerdict { ByUser = true, Reason = "a volume key was just pressed" };
            }

            return UserVerdict.No;
        }

        private static string Normalize(string process)
        {
            if (string.IsNullOrWhiteSpace(process)) return null;
            var p = process.Trim();
            return p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p.Substring(0, p.Length - 4) : p;
        }
    }
}
