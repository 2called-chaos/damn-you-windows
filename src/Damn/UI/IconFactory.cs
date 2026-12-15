using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Damn.UI
{
    /// <summary>Draws the tray icon at runtime, so the repo needs no binary .ico file.</summary>
    public static class IconFactory
    {
        public static Icon Create(bool paused)
        {
            var size = SystemInformation.SmallIconSize.Width;
            if (size < 16) size = 16;
            using (var bmp = new Bitmap(size, size))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    g.Clear(Color.Transparent);
                    var bg = paused ? Color.FromArgb(150, 150, 150) : Color.FromArgb(200, 40, 40);
                    using (var brush = new SolidBrush(bg))
                        g.FillEllipse(brush, 0, 0, size - 1, size - 1);
                    using (var font = new Font("Segoe UI", size * 0.55f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        g.DrawString("D", font, Brushes.White, new RectangleF(0, 0, size, size + 1), fmt);
                }
                var hIcon = bmp.GetHicon();
                try
                {
                    return (Icon)Icon.FromHandle(hIcon).Clone();
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
        }

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);
    }
}
