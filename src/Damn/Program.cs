using System;
using System.Threading;
using System.Windows.Forms;
using Damn.Engine;
using Damn.Infra;
using Damn.UI;

namespace Damn
{
    internal static class Program
    {
        [STAThread]
        private static int Main()
        {
            using (var mutex = new Mutex(true, @"Local\DAMN-DontAlterMyNoise", out var firstInstance))
            {
                if (!firstInstance)
                {
                    MessageBox.Show("DAMN is already running (look for the red D in the tray).", TrayApp.Title,
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 1;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                var log = new DamnLog(Paths.LogFile);
                Application.ThreadException += (s, e) => log.Write($"ERROR (UI) {e.Exception}");
                AppDomain.CurrentDomain.UnhandledException += (s, e) => log.Write($"FATAL {e.ExceptionObject}");

                var settings = Settings.Load(Paths.SettingsFile);
                using (var tracker = new ProcessTracker())
                {
                    tracker.Start();
                    var engine = new AudioEngine(log, settings, Paths.SettingsFile, tracker);
                    Application.Run(new TrayApp(engine, log));
                }
                return 0;
            }
        }
    }
}
