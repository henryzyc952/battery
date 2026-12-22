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
    static class MenuStyle
    {
        public static readonly Color TextColor = Color.FromArgb(31, 35, 40);
        public static readonly Color IconColor = Color.FromArgb(55, 65, 81);
        public static readonly Color MutedColor = Color.FromArgb(107, 114, 128);
        public static readonly Color HoverColor = Color.FromArgb(243, 244, 246);
        public static readonly Color SeparatorColor = Color.FromArgb(229, 231, 235);
        public static readonly Color BorderColor = Color.FromArgb(223, 226, 230);
        public static readonly Color AccentColor = Color.FromArgb(29, 99, 237);

        public const float RowHeight = 34f;
        public const float SeparatorHeight = 15f;
        public const float VerticalPadding = 5f;
        public const float IconCenterX = 25f;
        public const float TextLeftX = 44f;
        public const float RightPadding = 15f;
        public const float ArrowReserve = 12f;

        [DllImport("user32.dll")]
        static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll")]
        static extern IntPtr MonitorFromPoint(Native.POINT pt, uint flags);
        [DllImport("shcore.dll")]
        static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        public static float DpiScale()
        {
            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                {
                    float s = g.DpiX / 96f;
                    if (s < 1f) s = 1f;
                    return s;
                }
            }
            catch { return 1f; }
        }

        public static float DpiScale(IntPtr hwnd)
        {
            try
            {
                if (hwnd != IntPtr.Zero)
                {
                    uint d = GetDpiForWindow(hwnd);
                    if (d >= 72)
                    {
                        float s = d / 96f;
                        return s < 1f ? 1f : s;
                    }
                }
            }
            catch { }
            return DpiScale();
        }

        // 多显示器且缩放比例不同时，按目标点所在显示器取 DPI
        public static float DpiScaleAt(Point pt)
        {
            try
            {
                Native.POINT p = new Native.POINT();
                p.X = pt.X;
                p.Y = pt.Y;
                IntPtr mon = MonitorFromPoint(p, 2); // MONITOR_DEFAULTTONEAREST
                if (mon != IntPtr.Zero)
                {
                    uint dx, dy;
                    if (GetDpiForMonitor(mon, 0, out dx, out dy) == 0 && dx >= 72)
                    {
                        float s = dx / 96f;
                        return s < 1f ? 1f : s;
                    }
                }
            }
            catch { }
            return DpiScale();
        }

        public static GraphicsPath RoundedPath(RectangleF r, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            float d = radius * 2f;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            if (d <= 0)
            {
                p.AddRectangle(r);
                return p;
            }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void LayoutMenu(ToolStripDropDown menu, int minLogicalWidth)
        {
            LayoutMenu(menu, minLogicalWidth, DpiScale());
        }

        public static void LayoutMenu(ToolStripDropDown menu, int minLogicalWidth, float s)
        {
            if (s < 1f) s = 1f;
            int padY = (int)Math.Round(VerticalPadding * s);
            menu.Padding = new Padding(0, padY, 0, padY);

            int maxText = 0;
            bool hasArrow = false;
            foreach (ToolStripItem it in menu.Items)
            {
                ToolStripMenuItem mi = it as ToolStripMenuItem;
                if (mi == null) continue;
                Size sz = TextRenderer.MeasureText(mi.Text, mi.Font,
                    new Size(int.MaxValue, int.MaxValue),
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                if (sz.Width > maxText) maxText = sz.Width;
                if (mi.HasDropDownItems) hasArrow = true;
            }

            float reserve = RightPadding + (hasArrow ? ArrowReserve : 0f);
            int width = (int)Math.Ceiling((TextLeftX + reserve) * s) + maxText + 2;
            int minW = (int)Math.Ceiling(minLogicalWidth * s);
            if (width < minW) width = minW;

            int rowH = (int)Math.Round(RowHeight * s);
            int sepH = (int)Math.Round(SeparatorHeight * s);
            int totalH = padY * 2;
            foreach (ToolStripItem it in menu.Items)
            {
                it.Margin = Padding.Empty;
                it.AutoSize = false;
                if (it is ToolStripSeparator)
                {
                    it.Size = new Size(width, sepH);
                    totalH += sepH;
                }
                else
                {
                    it.Size = new Size(width, rowH);
                    totalH += rowH;
                }
            }
            menu.AutoSize = false;
            menu.Size = new Size(width, totalH);
            menu.Tag = s; // 记录当前布局所用 DPI，弹出时若在另一缩放比例的显示器上则重新布局
        }

        public static void ApplyRoundedRegion(Control c)
        {
            if (c == null || c.Width <= 0 || c.Height <= 0) return;
            float s = c.IsHandleCreated ? DpiScale(c.Handle) : DpiScale();
            Region old = c.Region;
            using (GraphicsPath path = RoundedPath(new RectangleF(0, 0, c.Width, c.Height), 11f * s))
                c.Region = new Region(path);
            if (old != null) old.Dispose();
        }
    }

    // 仿 Docker Desktop 风格：白色圆角卡片、深灰文字、细灰分隔线、左侧线性图标和蓝色勾选。
    sealed class DockerMenuRenderer : ToolStripProfessionalRenderer
    {
        static Pen RoundPen(Color color, float width)
        {
            Pen p = new Pen(color, width);
            p.StartCap = LineCap.Round;
            p.EndCap = LineCap.Round;
            p.LineJoin = LineJoin.Round;
            return p;
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            e.Graphics.Clear(Color.White);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            float s = e.Graphics.DpiX / 96f;
            if (s < 1f) s = 1f;
            Graphics g = e.Graphics;
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            try
            {
                RectangleF r = new RectangleF(0.5f, 0.5f, e.ToolStrip.Width - 1f, e.ToolStrip.Height - 1f);
                using (GraphicsPath path = MenuStyle.RoundedPath(r, 10.5f * s))
                using (Pen pen = new Pen(MenuStyle.BorderColor, 1f))
                    g.DrawPath(pen, path);
            }
            finally { g.SmoothingMode = old; }
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }

        protected override void OnRenderItemImage(ToolStripItemImageRenderEventArgs e) { }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            ToolStripItem item = e.Item;
            if (!item.Enabled) return;

            float s = e.Graphics.DpiX / 96f;
            if (s < 1f) s = 1f;
            // ToolStrip 会把 Graphics 裁剪并平移到每个 item 的局部坐标，按 (0,0) 起绘制
            Rectangle b = new Rectangle(0, 0, item.Width, item.Height);
            bool selected = item.Selected;
            ToolStripMenuItem mi = item as ToolStripMenuItem;
            if (mi != null && mi.Pressed) selected = true;

            Graphics g = e.Graphics;
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            try
            {
                if (selected)
                {
                    RectangleF hr = new RectangleF(b.Left + 4f * s, b.Top + 1f * s,
                        b.Width - 8f * s, b.Height - 2f * s);
                    using (GraphicsPath path = MenuStyle.RoundedPath(hr, 6f * s))
                    using (SolidBrush br = new SolidBrush(MenuStyle.HoverColor))
                        g.FillPath(br, path);
                }

                float cx = b.Left + MenuStyle.IconCenterX * s;
                float cy = b.Top + b.Height / 2f;
                Color fg = item.Enabled ? MenuStyle.IconColor : Color.FromArgb(160, 166, 175);
                string kind = item.Name ?? "";

                bool isChecked = mi != null && mi.Checked;
                switch (kind)
                {
                    case "check":
                        if (isChecked) DrawCheck(g, cx, cy, s, MenuStyle.AccentColor);
                        break;
                    case "taskbar":
                        if (isChecked) DrawCheck(g, cx, cy, s, MenuStyle.AccentColor);
                        break;
                    case "power":
                        if (isChecked) DrawCheck(g, cx, cy, s, MenuStyle.AccentColor);
                        break;
                    case "battery": DrawBattery(g, cx, cy, s, fg); break;
                    case "refresh": DrawRefresh(g, cx, cy, s, fg); break;
                    case "clock": DrawClock(g, cx, cy, s, fg); break;
                    case "doc": DrawDocument(g, cx, cy, s, fg); break;
                    case "exit": DrawExit(g, cx, cy, s, fg); break;
                }
            }
            finally { g.SmoothingMode = old; }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            float s = e.Graphics.DpiX / 96f;
            if (s < 1f) s = 1f;
            Rectangle b = new Rectangle(0, 0, e.Item.Width, e.Item.Height);
            ToolStripMenuItem mi = e.Item as ToolStripMenuItem;
            bool hasArrow = mi != null && mi.HasDropDownItems;
            float reserve = MenuStyle.RightPadding + (hasArrow ? MenuStyle.ArrowReserve : 0f);
            int left = b.Left + (int)Math.Round(MenuStyle.TextLeftX * s);
            int right = b.Right - (int)Math.Round(reserve * s);
            Rectangle r = new Rectangle(left, b.Top, Math.Max(10, right - left), b.Height);
            Color color = e.Item.Enabled ? MenuStyle.TextColor : Color.FromArgb(156, 163, 175);
            TextRenderer.DrawText(e.Graphics, e.Item.Text, e.Item.Font, r, color,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            float s = e.Graphics.DpiX / 96f;
            if (s < 1f) s = 1f;
            int inset = (int)Math.Round(10f * s);
            int y = e.Item.Height / 2;
            using (Pen p = new Pen(MenuStyle.SeparatorColor, 1f))
                e.Graphics.DrawLine(p, inset, y, e.Item.Width - inset, y);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            float s = e.Graphics.DpiX / 96f;
            if (s < 1f) s = 1f;
            Rectangle b = new Rectangle(0, 0, e.Item.Width, e.Item.Height);
            float cx = b.Right - 15f * s;
            float cy = b.Top + b.Height / 2f;
            Color c = e.Item.Enabled ? MenuStyle.MutedColor : Color.FromArgb(180, 186, 195);
            Graphics g = e.Graphics;
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            try
            {
                using (Pen p = RoundPen(c, 1.6f * s))
                {
                    float w = 3.2f * s, h = 4.8f * s;
                    g.DrawLines(p, new PointF[]
                    {
                        new PointF(cx - w, cy - h),
                        new PointF(cx + w, cy),
                        new PointF(cx - w, cy + h)
                    });
                }
            }
            finally { g.SmoothingMode = old; }
        }

        static void DrawCheck(Graphics g, float cx, float cy, float s, Color color)
        {
            using (Pen p = RoundPen(color, 1.9f * s))
            {
                g.DrawLines(p, new PointF[]
                {
                    new PointF(cx - 4.6f * s, cy + 0.2f * s),
                    new PointF(cx - 1.4f * s, cy + 3.5f * s),
                    new PointF(cx + 4.8f * s, cy - 3.5f * s)
                });
            }
        }

        static void DrawBattery(Graphics g, float cx, float cy, float s, Color color)
        {
            using (Pen p = RoundPen(color, 1.5f * s))
            {
                RectangleF body = new RectangleF(cx - 6.6f * s, cy - 3.5f * s, 10.8f * s, 7f * s);
                using (GraphicsPath bp = MenuStyle.RoundedPath(body, 1.8f * s))
                    g.DrawPath(p, bp);
                g.DrawLine(p, cx + 4.2f * s, cy - 1.8f * s, cx + 6.2f * s, cy - 1.8f * s);
                g.DrawLine(p, cx + 6.2f * s, cy - 1.8f * s, cx + 6.2f * s, cy + 1.8f * s);
                g.DrawLine(p, cx + 4.2f * s, cy + 1.8f * s, cx + 6.2f * s, cy + 1.8f * s);
            }
            using (SolidBrush br = new SolidBrush(color))
                g.FillRectangle(br, cx - 4.4f * s, cy - 1.6f * s, 4.6f * s, 3.2f * s);
        }

        static void DrawRefresh(Graphics g, float cx, float cy, float s, Color color)
        {
            using (Pen p = RoundPen(color, 1.5f * s))
            {
                RectangleF arc = new RectangleF(cx - 5.5f * s, cy - 5.5f * s, 11f * s, 11f * s);
                g.DrawArc(p, arc, -50f, 285f);
                double a = 235.0 * Math.PI / 180.0;
                float ex = cx + 5.5f * s * (float)Math.Cos(a);
                float ey = cy + 5.5f * s * (float)Math.Sin(a);
                double t = a + Math.PI / 2.0;
                float ax = ex - 4.2f * s * (float)Math.Cos(t - 0.55);
                float ay = ey - 4.2f * s * (float)Math.Sin(t - 0.55);
                float bx = ex - 4.2f * s * (float)Math.Cos(t + 0.55);
                float by = ey - 4.2f * s * (float)Math.Sin(t + 0.55);
                g.DrawLine(p, ex, ey, ax, ay);
                g.DrawLine(p, ex, ey, bx, by);
            }
        }

        static void DrawClock(Graphics g, float cx, float cy, float s, Color color)
        {
            using (Pen p = RoundPen(color, 1.5f * s))
            {
                g.DrawEllipse(p, cx - 5.6f * s, cy - 5.6f * s, 11.2f * s, 11.2f * s);
                g.DrawLine(p, cx, cy, cx, cy - 3.6f * s);
                g.DrawLine(p, cx, cy, cx + 3f * s, cy + 1.2f * s);
            }
        }

        static void DrawDocument(Graphics g, float cx, float cy, float s, Color color)
        {
            using (Pen p = RoundPen(color, 1.5f * s))
            {
                RectangleF body = new RectangleF(cx - 4.8f * s, cy - 6.2f * s, 9.6f * s, 12.4f * s);
                using (GraphicsPath bp = MenuStyle.RoundedPath(body, 1.6f * s))
                    g.DrawPath(p, bp);
                g.DrawLine(p, cx - 2.5f * s, cy - 2.2f * s, cx + 2.5f * s, cy - 2.2f * s);
                g.DrawLine(p, cx - 2.5f * s, cy + 0.6f * s, cx + 2.5f * s, cy + 0.6f * s);
                g.DrawLine(p, cx - 2.5f * s, cy + 3.4f * s, cx + 1f * s, cy + 3.4f * s);
            }
        }

        static void DrawExit(Graphics g, float cx, float cy, float s, Color color)
        {
            using (Pen p = RoundPen(color, 1.5f * s))
            {
                g.DrawLines(p, new PointF[]
                {
                    new PointF(cx - 1.2f * s, cy - 5.4f * s),
                    new PointF(cx - 5.2f * s, cy - 5.4f * s),
                    new PointF(cx - 5.2f * s, cy + 5.4f * s),
                    new PointF(cx - 1.2f * s, cy + 5.4f * s)
                });
                g.DrawLine(p, cx - 2.4f * s, cy, cx + 5.8f * s, cy);
                g.DrawLines(p, new PointF[]
                {
                    new PointF(cx + 2.8f * s, cy - 3f * s),
                    new PointF(cx + 5.8f * s, cy),
                    new PointF(cx + 2.8f * s, cy + 3f * s)
                });
            }
        }
    }

    // 任务栏/托盘弹出的右键菜单。必须带 WS_EX_TOOLWINDOW，否则由自绘电量条弹出时
    // Windows 会把它当成普通应用窗口，在任务栏多出一个默认图标的按钮。
    sealed class TrayMenu : ContextMenuStrip
    {
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
                return cp;
            }
        }
    }

    // 二级子菜单（如「检查间隔」）是独立的 WinForms 弹出窗口，不会继承主菜单的样式，
    // 同样需要 WS_EX_TOOLWINDOW，否则展开子菜单时任务栏也会多出默认图标按钮。
    sealed class TraySubMenu : ToolStripDropDownMenu
    {
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
                return cp;
            }
        }
    }
}
