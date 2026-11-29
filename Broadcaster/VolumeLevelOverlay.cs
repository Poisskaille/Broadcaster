using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Broadcaster
{
    /// <summary>
    /// Non-activating volume OSD. Separate owned window so it also works when
    /// DXGI/EVR draws directly into the capture panel; it never touches HDMI or D3D.
    /// </summary>
    internal sealed class VolumeLevelOverlay : Form
    {
        private readonly System.Windows.Forms.Timer _hideTimer =
            new System.Windows.Forms.Timer { Interval = 1450 };
        private readonly Font _labelFont = new Font("Segoe UI", 11f, FontStyle.Bold);
        private readonly Font _valueFont = new Font("Segoe UI", 12f, FontStyle.Bold);
        private int _percent;
        private const int OsdWidth = 286;
        private const int OsdHeight = 82;

        public VolumeLevelOverlay()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            Width = OsdWidth;
            Height = OsdHeight;
            BackColor = Color.FromArgb(31, 35, 40);
            ForeColor = Color.White;
            Opacity = 0.92;
            DoubleBuffered = true;
            _hideTimer.Tick += (s, e) => { _hideTimer.Stop(); Hide(); };
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x20;       // WS_EX_TRANSPARENT : click-through
                cp.ExStyle |= 0x80;       // WS_EX_TOOLWINDOW : Alt+Tab hidden
                cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE : no focus steal
                return cp;
            }
        }

        public void ShowLevel(IWin32Window owner, int percent, Rectangle videoBounds)
        {
            if (IsDisposed || videoBounds.Width < 30 || videoBounds.Height < 30)
                return;
            _percent = Math.Max(0, Math.Min(100, percent));
            MoveOver(videoBounds);
            Invalidate();
            if (!Visible) Show(owner);
            _hideTimer.Stop();
            _hideTimer.Start();
        }

        public void MoveOver(Rectangle videoBounds)
        {
            if (IsDisposed || videoBounds.Width < 30 || videoBounds.Height < 30)
                return;
            int width = Math.Min(OsdWidth, videoBounds.Width - 16);
            int height = Math.Min(OsdHeight, videoBounds.Height - 16);
            int left = videoBounds.Left + (videoBounds.Width - width) / 2;
            int top = videoBounds.Bottom - height - Math.Max(20, videoBounds.Height / 12);
            Bounds = new Rectangle(left, top, width, height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int left = 20;
            string title = "VOLUME";
            string value = _percent + " %";
            using (var labelBrush = new SolidBrush(Color.FromArgb(227, 234, 241)))
                g.DrawString(title, _labelFont, labelBrush, left - 1, 10);
            using (var valueBrush = new SolidBrush(Color.White))
            using (var format = new StringFormat { Alignment = StringAlignment.Far })
                g.DrawString(value, _valueFont, valueBrush,
                    new RectangleF(Width - 105, 10, 87, 30), format);
            Rectangle track = new Rectangle(left, Height - 28, Math.Max(1, Width - left * 2), 11);
            using (var bg = new SolidBrush(Color.FromArgb(85, 92, 102)))
                g.FillRectangle(bg, track);
            int fill = (int)Math.Round(track.Width * _percent / 100.0);
            if (fill > 0)
            {
                using (var fg = new SolidBrush(Color.FromArgb(108, 205, 241)))
                    g.FillRectangle(fg, new Rectangle(track.Left, track.Top, fill, track.Height));
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hideTimer.Stop();
                _hideTimer.Dispose();
                _labelFont.Dispose();
                _valueFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
