using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace BatteryTray
{
    // 任务栏电量条的自绘悬浮提示框（分层子窗口上原生 Tooltip 无法稳定挂接，改为独立无激活弹窗）。
    sealed class TipForm : Form
    {
        readonly System.Windows.Forms.Timer _hideTimer;
        int _tipW, _tipH;
        float _scale = 1f;
        Font _font;

        public TipForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(32, 32, 32);
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None;
            Cursor = Cursors.Default;
            _hideTimer = new System.Windows.Forms.Timer();
            _hideTimer.Interval = 4000;
            _hideTimer.Tick += delegate { _hideTimer.Stop(); Hide(); };
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 | 0x00000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                return cp;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hideTimer.Stop();
                _hideTimer.Dispose();
                if (_font != null) { _font.Dispose(); _font = null; }
            }
            base.Dispose(disposing);
        }

        void SetScale(float scale)
        {
            if (scale <= 0) scale = 1f;
            if (_font != null && Math.Abs(_scale - scale) < 0.001f) return;
            _scale = scale;
            if (_font != null) _font.Dispose();
            _font = new Font("Microsoft YaHei UI", 13f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        }

        string _text = "";

        public void ShowFor(string text, Rectangle anchor)
        {
            if (string.IsNullOrEmpty(text)) return;
            _text = text;
            // 使用锚点所在显示器的真实 DPI；无边框窗体在首次显示前 DeviceDpi 可能是 96
            float scale = MenuStyle.DpiScaleAt(new Point(anchor.Left + anchor.Width / 2, anchor.Top + anchor.Height / 2));
            SetScale(scale);

            using (Graphics g = CreateGraphics())
            {
                Size proposed = new Size((int)(420 * _scale), (int)(600 * _scale));
                Size measured = TextRenderer.MeasureText(g, text, _font, proposed,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak);
                int padX = (int)Math.Round(11f * _scale);
                int padY = (int)Math.Round(8f * _scale);
                _tipW = measured.Width + padX * 2;
                _tipH = measured.Height + padY * 2;
            }

            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            try { wa = Screen.FromPoint(new Point(anchor.Left, anchor.Bottom - 1)).WorkingArea; } catch { }

            int gap = (int)Math.Round(6f * _scale);
            int x, y;
            if (anchor.Height > anchor.Width * 2)
            {
                // 竖向任务栏上的电量条：提示框放到其右侧（空间不够则左侧），垂直居中
                x = anchor.Right + gap;
                if (x + _tipW > wa.Right - 4) x = anchor.Left - gap - _tipW;
                if (x < wa.Left + 4) x = wa.Left + 4;
                y = anchor.Top + (anchor.Height - _tipH) / 2;
                if (y < wa.Top + 4) y = wa.Top + 4;
                if (y + _tipH > wa.Bottom - 4) y = wa.Bottom - 4 - _tipH;
            }
            else
            {
                x = anchor.Right - _tipW;
                if (x < wa.Left + 4) x = wa.Left + 4;
                if (x + _tipW > wa.Right - 4) x = wa.Right - 4 - _tipW;
                y = anchor.Top - _tipH - gap;
                if (y < wa.Top + 4) y = wa.Top + 4;
            }

            Bounds = new Rectangle(x, y, _tipW, _tipH);
            Region old = Region;
            using (GraphicsPath path = RoundedPath(new RectangleF(0, 0, _tipW, _tipH), 6f * _scale))
                Region = new Region(path);
            if (old != null) old.Dispose();
            if (!Visible) Show();
            Invalidate();
            _hideTimer.Stop();
            _hideTimer.Start();
        }

        public void HideTip()
        {
            _hideTimer.Stop();
            if (Visible) Hide();
        }

        static GraphicsPath RoundedPath(RectangleF r, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            float d = radius * 2f;
            if (d <= 0 || d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (_font == null) SetScale(MenuStyle.DpiScaleAt(new Point(Left + Width / 2, Top + Height / 2)));
            int padX = (int)Math.Round(11f * _scale);
            int padY = (int)Math.Round(8f * _scale);
            TextRenderer.DrawText(e.Graphics, _text, _font, new Rectangle(padX, padY, _tipW - padX * 2, _tipH - padY * 2),
                Color.FromArgb(248, 248, 248),
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak);
        }
    }
}
