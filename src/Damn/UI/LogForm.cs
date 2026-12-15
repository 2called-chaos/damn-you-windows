using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Damn.Infra;

namespace Damn.UI
{
    /// <summary>Live view of the log.</summary>
    public sealed class LogForm : Form
    {
        private readonly TextBox _text;
        private readonly DamnLog _log;

        public LogForm(DamnLog log, Icon icon, Action<string> mark)
        {
            _log = log;
            Text = "DAMN — Don't Alter My Noise (you, Windows) — log";
            Icon = icon;
            Size = new Size(1100, 500);
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Font;
            Font = SystemFonts.MessageBoxFont;

            _text = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Dock = DockStyle.Fill,
                Font = new Font("Consolas", 9f),
                BackColor = SystemColors.Window,
            };
            _text.Lines = log.Recent();

            var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(4) };
            var openFile = new Button { Text = "Open log file", AutoSize = true };
            openFile.Click += (s, e) => Shell(log.FilePath);
            var openFolder = new Button { Text = "Open folder", AutoSize = true };
            openFolder.Click += (s, e) => Shell(Paths.DataDir);
            var markButton = new Button { Text = "Add marker line", AutoSize = true };
            markButton.Click += (s, e) => mark("marker added by you");
            bar.Controls.AddRange(new Control[] { openFile, openFolder, markButton });

            Controls.Add(_text);
            Controls.Add(bar);

            _log.LineAdded += OnLine;
            FormClosed += (s, e) => _log.LineAdded -= OnLine;
            Shown += (s, e) => ScrollToEnd();
        }

        private void OnLine(string line)
        {
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed) return;
                _text.AppendText(line + Environment.NewLine);
            }));
        }

        private void ScrollToEnd()
        {
            _text.SelectionStart = _text.TextLength;
            _text.ScrollToCaret();
        }

        private static void Shell(string path)
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
        }
    }
}
