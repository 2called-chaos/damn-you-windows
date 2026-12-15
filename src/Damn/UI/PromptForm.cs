using System;
using System.Drawing;
using System.Windows.Forms;
using Damn.Audio;
using Damn.Engine;

namespace Damn.UI
{
    /// <summary>
    /// Small always-on-top window in the bottom-right corner: "Windows made X your default. DAMN switched back. Keep X?"
    /// Doesn't steal focus. Closes itself after a countdown, which counts as "not now".
    /// </summary>
    public sealed class PromptForm : Form
    {
        private const int TimeoutSeconds = 10;

        private readonly Label _countdown;
        private readonly Timer _timer;
        private int _remaining = TimeoutSeconds;
        private bool _answered;

        public event Action<PromptChoice> Answered;

        public PromptForm(DefaultPrompt prompt, int stackIndex)
        {
            Text = "DAMN — Don't Alter My Noise (you, Windows)";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.Font;
            Font = SystemFonts.MessageBoxFont;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(10);

            var kind = prompt.Flow == EDataFlow.Capture ? "recording" : "playback";
            var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Dock = DockStyle.Fill };
            layout.Controls.Add(new Label
            {
                AutoSize = true,
                MaximumSize = new Size(420, 0),
                Text = $"Windows (or an app) just made \"{prompt.DeviceName}\" your default {kind} device.\n\n" +
                       $"DAMN switched back to \"{prompt.PreferredName}\". What should happen with \"{prompt.DeviceName}\"?",
            });

            var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, Margin = new Padding(0, 10, 0, 0) };
            buttons.Controls.Add(MakeButton($"Use it (always allow)", PromptChoice.AllowAlways));
            buttons.Controls.Add(MakeButton("Never as default", PromptChoice.DenyAlways));
            buttons.Controls.Add(MakeButton("Not now", PromptChoice.NotNow));
            layout.Controls.Add(buttons);

            _countdown = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(0, 6, 0, 0) };
            layout.Controls.Add(_countdown);
            Controls.Add(layout);
            UpdateCountdown();

            _timer = new Timer { Interval = 1000 };
            _timer.Tick += (s, e) =>
            {
                _remaining--;
                if (_remaining <= 0) Answer(PromptChoice.NotNow);
                else UpdateCountdown();
            };

            Load += (s, e) =>
            {
                var area = Screen.PrimaryScreen.WorkingArea;
                Location = new Point(area.Right - Width - 12, area.Bottom - (Height + 12) * (stackIndex + 1));
                _timer.Start();
            };
            // Hovering pauses the countdown so you can read in peace.
            MouseEnter += (s, e) => _timer.Stop();
            FormClosed += (s, e) =>
            {
                _timer.Dispose();
                if (!_answered) Answered?.Invoke(PromptChoice.NotNow);
            };
        }

        protected override bool ShowWithoutActivation => true;

        private Button MakeButton(string text, PromptChoice choice)
        {
            var b = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(6, 2, 6, 2) };
            b.Click += (s, e) => Answer(choice);
            b.MouseEnter += (s, e) => _timer.Stop();
            return b;
        }

        private void UpdateCountdown() =>
            _countdown.Text = $"Closing in {_remaining}s (= \"Not now\": stays switched back, asks again next time)";

        private void Answer(PromptChoice choice)
        {
            if (_answered) return;
            _answered = true;
            _timer.Stop();
            Answered?.Invoke(choice);
            Close();
        }
    }
}
