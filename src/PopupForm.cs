using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace BatteryTray
{
    sealed class RoundedButton : Button
    {
        public Color FillColor = Color.White;
        public Color HoverColor = Color.FromArgb(243, 244, 246);
        public Color DownColor = Color.FromArgb(233, 236, 240);
        public Color BorderColor = Color.FromArgb(223, 226, 230);
        public Color TextColor = Color.FromArgb(31, 35, 40);
        bool _hover;
        bool _down;

        public RoundedButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            BackColor = Color.White;
            Cursor = Cursors.Hand;
            UseVisualStyleBackColor = false;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.White);

            float s = IsHandleCreated ? MenuStyle.DpiScale(Handle) : MenuStyle.DpiScaleAt(PointToScreen(Point.Empty));
            if (s < 1f) s = 1f;
            RectangleF r = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            Color fill = _down ? DownColor : (_hover ? HoverColor : FillColor);
            using (GraphicsPath path = MenuStyle.RoundedPath(r, 7f * s))
            {
                using (SolidBrush br = new SolidBrush(fill))
                    g.FillPath(br, path);
                if (BorderColor != Color.Transparent && BorderColor != Color.Empty)
                {
                    using (Pen pen = new Pen(BorderColor, 1f))
                        g.DrawPath(pen, path);
                }
            }

            TextRenderer.DrawText(g, Text, Font, ClientRectangle, TextColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        }
    }

    sealed class PopupForm : Form
    {
        public event EventHandler RefreshRequested;
        public event EventHandler ExitRequested;

        const int BaseWidth = 352;
        const int HeaderH = 58;
        const int RowH = 66;
        const int HintH = 28;
        const int FooterH = 62;
        const int PadX = 20;

        List<DeviceBattery> _devices = new List<DeviceBattery>();
        DateTime _lastScan = DateTime.MinValue;
        string _error;

        readonly RoundedButton _refreshButton;
        readonly RoundedButton _exitButton;
        float _scale = 1f;
        Font _titleFont, _smallFont, _nameFont, _pctFont, _msgFont;

        public PopupForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.White;
            DoubleBuffered = true;
            KeyPreview = true;
            AutoScaleMode = AutoScaleMode.None;
            Font = new Font("Microsoft YaHei UI", 9.5f);

            _refreshButton = MakeButton("立即刷新", true);
            _refreshButton.Click += delegate
            {
                if (RefreshRequested != null) RefreshRequested(this, EventArgs.Empty);
            };

            _exitButton = MakeButton("退出", false);
            _exitButton.Click += delegate
            {
                if (ExitRequested != null) ExitRequested(this, EventArgs.Empty);
            };

            Controls.Add(_refreshButton);
            Controls.Add(_exitButton);

            Size = new Size(BaseWidth, HeaderH + FooterH + HintH);
            LayoutForm();
        }

        RoundedButton MakeButton(string text, bool primary)
        {
            RoundedButton b = new RoundedButton();
            b.Text = text;
            b.Font = new Font("Microsoft YaHei UI", 9.5f);
            if (primary)
            {
                b.FillColor = MenuStyle.AccentColor;
                b.HoverColor = Color.FromArgb(21, 88, 214);
                b.DownColor = Color.FromArgb(16, 72, 178);
                b.BorderColor = Color.Transparent;
                b.TextColor = Color.White;
            }
            else
            {
                b.FillColor = Color.White;
                b.HoverColor = MenuStyle.HoverColor;
                b.DownColor = Color.FromArgb(233, 236, 240);
                b.BorderColor = MenuStyle.BorderColor;
                b.TextColor = MenuStyle.TextColor;
            }
            return b;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            LayoutForm();
        }

        int S(int v)
        {
            return (int)Math.Round(v * _scale);
        }

        void RefreshScale()
        {
            float s;
            if (Visible && IsHandleCreated)
                s = MenuStyle.DpiScaleAt(new Point(Left + Width / 2, Top + Height / 2));
            else
                s = MenuStyle.DpiScaleAt(Cursor.Position);
            if (s <= 0) s = 1f;
            _scale = s;
        }

        public void SetData(List<DeviceBattery> devices, DateTime lastScan, string error)
        {
            _devices = devices ?? new List<DeviceBattery>();
            _lastScan = lastScan;
            _error = error;
            LayoutForm();
            Invalidate();
        }

        void LayoutForm()
        {
            int oldBottom = Visible ? Bottom : 0;
            RefreshScale();
            bool hasError = _error != null;
            bool empty = !hasError && _devices.Count == 0;
            int rows = (hasError || empty) ? 1 : Math.Max(1, _devices.Count);
            bool hasHint = !hasError && !empty && HasUnknown();
            int height = S(HeaderH) + rows * S(RowH) + (hasHint ? S(HintH) : 0) + S(FooterH);

            Width = S(BaseWidth);
            Height = height;

            int footerTop = height - S(FooterH);
            int btnH = S(34);
            int btnY = footerTop + (S(FooterH) - btnH) / 2;
            _refreshButton.Bounds = new Rectangle(S(PadX), btnY, S(98), btnH);
            _exitButton.Bounds = new Rectangle(Width - S(PadX) - S(78), btnY, S(78), btnH);
            if (IsHandleCreated) MenuStyle.ApplyRoundedRegion(this);

            // 面板已打开时只更新尺寸，保持底部锚定在当前显示器，不跟随鼠标跳到其他屏幕
            if (Visible)
            {
                int newTop = oldBottom - Height;
                try
                {
                    Rectangle wa = Screen.FromPoint(new Point(Left + Width / 2, oldBottom - 1)).WorkingArea;
                    if (newTop < wa.Top + 4) newTop = wa.Top + 4;
                }
                catch { }
                Top = newTop;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_titleFont != null) _titleFont.Dispose();
                if (_smallFont != null) _smallFont.Dispose();
                if (_nameFont != null) _nameFont.Dispose();
                if (_pctFont != null) _pctFont.Dispose();
                if (_msgFont != null) _msgFont.Dispose();
            }
            base.Dispose(disposing);
        }

        void EnsureFonts()
        {
            if (_titleFont != null) return;
            _titleFont = new Font("Microsoft YaHei UI", 11.5f, FontStyle.Bold);
            _smallFont = new Font("Microsoft YaHei UI", 8.5f);
            _nameFont = new Font("Microsoft YaHei UI", 9.75f);
            _pctFont = new Font("Microsoft YaHei UI", 9.75f, FontStyle.Bold);
            _msgFont = new Font("Microsoft YaHei UI", 9.25f);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (IsHandleCreated) MenuStyle.ApplyRoundedRegion(this);
        }

        bool HasUnknown()
        {
            foreach (DeviceBattery d in _devices)
                if (!d.Offline && !d.Percent.HasValue) return true;
            return false;
        }

        public void ShowNearTray()
        {
            _activated = false;
            RefreshScale();
            LayoutForm();
            PositionNearTray();
            Show();
            Activate();
            Native.SetForegroundWindow(Handle);
            Invalidate();
        }

        void PositionNearTray()
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            try
            {
                wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            }
            catch { }

            int x = wa.Right - Width - S(10);
            int y = wa.Bottom - Height - S(10);
            Location = new Point(x, y);
        }

        bool _activated;

        protected override void OnActivated(EventArgs e)
        {
            _activated = true;
            base.OnActivated(e);
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (!_activated) return; // 还没成功激活过（例如被前台锁抢焦点），不要自己关掉
            _activated = false;
            Hide();
            Memory.Trim();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                Hide();
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Color.White);
            EnsureFonts();
            float s = _scale;
            if (s < 1f) s = 1f;

            using (SolidBrush dark = new SolidBrush(MenuStyle.TextColor))
            using (SolidBrush mid = new SolidBrush(MenuStyle.MutedColor))
            using (SolidBrush faint = new SolidBrush(Color.FromArgb(139, 147, 161)))
            {
                g.DrawString("外设电量", _titleFont, dark, S(PadX), S(16));

                string when = _lastScan == DateTime.MinValue
                    ? "正在读取…"
                    : "更新于 " + _lastScan.ToString("MM-dd HH:mm");
                SizeF ws = g.MeasureString(when, _smallFont);
                g.DrawString(when, _smallFont, mid, Width - S(PadX) - ws.Width, S(22));

                if (_error != null)
                {
                    g.DrawString("读取失败：" + _error, _msgFont, mid, S(PadX), S(HeaderH) + S(8));
                }
                else if (_devices.Count == 0)
                {
                    g.DrawString("未发现可显示的外设", _msgFont, dark, S(PadX), S(HeaderH) + S(8));
                    g.DrawString("确认键盘/鼠标/耳机已连接后点「立即刷新」", _smallFont, faint,
                        S(PadX), S(HeaderH) + S(36));
                }
                else
                {
                    for (int i = 0; i < _devices.Count; i++)
                    {
                        DeviceBattery d = _devices[i];
                        int y = S(HeaderH) + i * S(RowH);

                        bool charging = d.Charging == true;
                        string pct = d.Percent.HasValue ? d.Percent.Value + "%" : "未上报";
                        if (charging) pct += " 充电中";
                        SizeF ps = g.MeasureString(pct, _pctFont);
                        float pctLeft = Width - S(PadX) - ps.Width;

                        Color barColor;
                        if (d.Offline) barColor = Color.FromArgb(202, 206, 212);
                        else if (charging) barColor = MenuStyle.AccentColor;
                        else if (d.Percent.HasValue) barColor = BarColor(d.Percent.Value);
                        else barColor = Color.FromArgb(205, 210, 216);

                        Color pctColor;
                        if (d.Offline) pctColor = Color.FromArgb(150, 156, 165);
                        else if (d.Percent.HasValue) pctColor = barColor;
                        else pctColor = Color.FromArgb(165, 171, 180);

                        if (d.Percent.HasValue)
                        {
                            float dotR = 3f * s;
                            float dotCx = pctLeft - 10f * s;
                            float dotCy = y + 8f * s + ps.Height / 2f;
                            using (SolidBrush db = new SolidBrush(pctColor))
                                g.FillEllipse(db, dotCx - dotR, dotCy - dotR, dotR * 2f, dotR * 2f);
                        }

                        string label = d.Name;
                        if (label.Length > 22) label = label.Substring(0, 21) + "…";
                        g.DrawString(label, _nameFont, d.Offline ? mid : dark, S(PadX), y + S(8));

                        if (!string.IsNullOrEmpty(d.Detail))
                        {
                            SizeF ns = g.MeasureString(label, _nameFont);
                            float dx = S(PadX) + ns.Width + S(8);
                            float dw = pctLeft - dx - S(18);
                            if (dw > S(36))
                            {
                                RectangleF dr = new RectangleF(dx, y + S(12), dw, S(18));
                                using (StringFormat sf = new StringFormat(StringFormatFlags.NoWrap))
                                {
                                    sf.Trimming = StringTrimming.EllipsisCharacter;
                                    g.DrawString(d.Detail, _smallFont, faint, dr, sf);
                                }
                            }
                        }

                        using (SolidBrush pb = new SolidBrush(pctColor))
                            g.DrawString(pct, _pctFont, pb, pctLeft, y + S(8));

                        Rectangle bar = new Rectangle(S(PadX), y + S(44), Width - S(PadX) * 2, S(8));
                        using (GraphicsPath bgPath = Rounded(bar, S(4)))
                        using (SolidBrush bgBrush = new SolidBrush(Color.FromArgb(234, 236, 239)))
                            g.FillPath(bgBrush, bgPath);

                        if (d.Percent.HasValue)
                        {
                            int fillW = (int)(bar.Width * Math.Max(3, d.Percent.Value) / 100.0);
                            Rectangle fill = new Rectangle(bar.X, bar.Y, Math.Max(fillW, S(8)), bar.Height);
                            using (GraphicsPath fgPath = Rounded(fill, S(4)))
                            using (SolidBrush fgBrush = new SolidBrush(barColor))
                                g.FillPath(fgBrush, fgPath);
                        }
                    }

                    if (HasUnknown())
                    {
                        int hintY = S(HeaderH) + _devices.Count * S(RowH) + S(2);
                        RectangleF hr = new RectangleF(S(PadX), hintY, Width - S(PadX) * 2, S(18));
                        using (StringFormat sf = new StringFormat(StringFormatFlags.NoWrap))
                        {
                            sf.Trimming = StringTrimming.EllipsisCharacter;
                            g.DrawString("灰色项：设备未上报电量（2.4G 接收器常见）",
                                _smallFont, faint, hr, sf);
                        }
                    }
                }

                int footerTop = Height - S(FooterH);
                using (Pen line = new Pen(MenuStyle.SeparatorColor, 1f))
                    g.DrawLine(line, S(PadX), footerTop, Width - S(PadX), footerTop);

                RectangleF border = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
                using (GraphicsPath bp = MenuStyle.RoundedPath(border, 10.5f * s))
                using (Pen pen = new Pen(MenuStyle.BorderColor, 1f))
                    g.DrawPath(pen, bp);
            }
        }

        static Color BarColor(int pct)
        {
            if (pct <= 20) return Color.FromArgb(226, 62, 62);
            if (pct <= 50) return Color.FromArgb(232, 149, 24);
            return Color.FromArgb(52, 176, 92);
        }

        static GraphicsPath Rounded(Rectangle r, int radius)
        {
            GraphicsPath p = new GraphicsPath();
            if (radius <= 0 || r.Width <= 0 || r.Height <= 0)
            {
                p.AddRectangle(r);
                return p;
            }
            int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }
}
