using System;
using System.Drawing;
using System.Windows.Forms;
using Damn.Audio;
using Damn.Engine;

namespace Damn.UI
{
    /// <summary>Slider to change a pinned level from DAMN itself (changes made here are always "yours").</summary>
    public sealed class LevelForm : Form
    {
        public LevelForm(AudioEngine engine, DeviceSnapshot device)
        {
            Text = $"DAMN — {device.Name}";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.Font;
            Font = SystemFonts.MessageBoxFont;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(12);

            var start = device.Pinned ?? device.Current;
            var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 2 };
            var slider = new TrackBar { Minimum = 0, Maximum = 100, TickFrequency = 10, Width = 300, Value = Math.Max(0, Math.Min(100, start.Percent)) };
            var value = new Label { AutoSize = true, Text = $"{slider.Value}%", Anchor = AnchorStyles.Left, MinimumSize = new Size(40, 0) };
            var mute = new CheckBox { Text = "Muted", Checked = start.Muted, AutoSize = true };
            var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.OK };

            void Apply()
            {
                value.Text = $"{slider.Value}%";
                engine.SetPinned(device.Id, new VolumeState(slider.Value / 100f, mute.Checked));
            }

            slider.ValueChanged += (s, e) => Apply();
            mute.CheckedChanged += (s, e) => Apply();

            layout.Controls.Add(new Label { AutoSize = true, Text = "DAMN will keep this level:" }, 0, 0);
            layout.SetColumnSpan(layout.GetControlFromPosition(0, 0), 2);
            layout.Controls.Add(slider, 0, 1);
            layout.Controls.Add(value, 1, 1);
            layout.Controls.Add(mute, 0, 2);
            layout.Controls.Add(close, 1, 3);
            Controls.Add(layout);
            AcceptButton = close;
        }
    }
}
