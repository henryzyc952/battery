using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace BatteryTray
{
    // 任务栏内嵌电量条：在每个任务栏（主任务栏 Shell_TrayWnd 与副屏 Shell_SecondaryTrayWnd）
    // 的托盘旁贴一个不可激活的透明子窗口。横向任务栏显示为托盘左侧的一行；
    // 纵向任务栏（Windows 10 竖向任务栏）显示为托盘上方/下方旋转 90° 的一列。
    sealed class TaskbarWidget : IDisposable
    {
        sealed class Piece
        {
            public string Glyph;
            public string Text;
            public float SizePx;
            public Color Color;
            public int Alpha;
            public float GapBefore;
            public float GapAfter;
            public bool Divider;
            public float Width;
            public float Height;
        }

        sealed class FontSet
        {
            public Font Icon, Bolt, Text;
        }

        // 每个任务栏对应一个宿主窗口，独立维护 DPI、窗口句柄与位置缓存
        sealed class BarHost
        {
            public IntPtr Taskbar = IntPtr.Zero, Hwnd = IntPtr.Zero, Notify = IntPtr.Zero;
            public IntPtr Feeds = IntPtr.Zero, Comp = IntPtr.Zero, Rebar = IntPtr.Zero;
            public bool FeedsChecked, CompChecked, RebarChecked;
            public int Dpi = 96;
            public bool Light;
            public bool Vertical;
            public int W, H;
            public int LastLeft = -1, LastTop = -1, LastW = -1, LastH = -1;
            public bool Hover;
            public bool Dirty = true;
            public int Tick;
        }

        const string ClassName = "BatteryTrayTaskbarWidget";
        const uint WS_CHILD = 0x40000000, WS_CLIPSIBLINGS = 0x04000000, WS_VISIBLE = 0x10000000;
        const uint WS_EX_LAYERED = 0x00080000, WS_EX_NOACTIVATE = 0x08000000;
        const uint SWP_NOACTIVATE = 0x0010, SWP_SHOWWINDOW = 0x0040;
        const uint ULW_ALPHA = 2;
        const int GWL_EXSTYLE = -20, GW_HWNDPREV = 3;
        const int WS_EX_LAYOUTRTL = 0x00400000;
        const uint TME_LEAVE = 2;
        const uint WM_MOUSEMOVE = 0x0200, WM_LBUTTONUP = 0x0202, WM_RBUTTONUP = 0x0205;
        const uint WM_MOUSELEAVE = 0x02A3, WM_MOUSEACTIVATE = 0x0021;
        const int MA_NOACTIVATE = 3;
        const uint ERROR_CLASS_ALREADY_EXISTS = 1410;

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        struct SIZE { public int CX, CY; }

        [StructLayout(LayoutKind.Sequential)]
        struct BLENDFUNCTION
        {
            public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct TRACKMOUSEEVENT
        {
            public uint cbSize, dwFlags;
            public IntPtr hwndTrack;
            public uint dwHoverTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth, biHeight;
            public ushort biPlanes, biBitCount;
            public uint biCompression, biSizeImage;
            public int biXPelsPerMeter, biYPelsPerMeter;
            public uint biClrUsed, biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WNDCLASSEXW
        {
            public uint cbSize, style;
            public WndProcDelegate lpfnWndProc;
            public int cbClsExtra, cbWndExtra;
            public IntPtr hInstance, hIcon, hCursor, hbrBackground;
            public string lpszMenuName, lpszClassName;
            public IntPtr hIconSm;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr FindWindowW(string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll")]
        static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassNameW(IntPtr hwnd, StringBuilder sb, int maxCount);
        [DllImport("user32.dll")]
        static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")]
        static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")]
        static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")]
        static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")]
        static extern bool ScreenToClient(IntPtr h, ref POINT p);
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")]
        static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")]
        static extern int GetWindowLongW(IntPtr h, int index);
        [DllImport("user32.dll")]
        static extern uint GetDpiForWindow(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateWindowExW(uint exStyle, string cls, string name, uint style,
            int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll")]
        static extern bool DestroyWindow(IntPtr h);
        [DllImport("user32.dll")]
        static extern IntPtr DefWindowProcW(IntPtr h, uint msg, IntPtr wp, IntPtr lp);
        [DllImport("user32.dll")]
        static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT tme);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr LoadCursorW(IntPtr inst, IntPtr name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr GetModuleHandleW(string name);
        [DllImport("user32.dll")]
        static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")]
        static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, IntPtr pptDst, ref SIZE psize,
            IntPtr hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint flags);
        [DllImport("gdi32.dll")]
        static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")]
        static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")]
        static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")]
        static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll", SetLastError = true)]
        static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage,
            out IntPtr bits, IntPtr hSection, uint offset);
        [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")]
        static extern void CopyMemory(IntPtr dst, IntPtr src, int len);

        static TaskbarWidget _active;
        static WndProcDelegate _wndProc;
        static bool _registered;

        readonly List<BarHost> _hosts = new List<BarHost>();
        readonly System.Windows.Forms.Timer _timer;
        readonly System.Windows.Forms.Timer _tipTimer;
        readonly TipForm _tip;
        readonly Dictionary<int, FontSet> _fonts = new Dictionary<int, FontSet>();
        List<DeviceBattery> _devices = new List<DeviceBattery>();
        BarHost _hoverHost;
        bool _enabled;
        int _tick;
        string _tipText = "外设电量";
        FontFamily _iconFamily, _textFamily;

        public event EventHandler Click;
        public event EventHandler RightClick;

        public TaskbarWidget(bool enabled)
        {
            _enabled = enabled;
            _active = this;
            _iconFamily = PickFamily("Segoe Fluent Icons", "Segoe MDL2 Assets");
            _textFamily = PickFamily("Segoe UI Semibold", "Segoe UI");

            _timer = new System.Windows.Forms.Timer();
            _timer.Interval = 1000;
            _timer.Tick += delegate { Ensure(); };
            _timer.Start();

            _tip = new TipForm();
            _tipTimer = new System.Windows.Forms.Timer();
            _tipTimer.Interval = 450;
            _tipTimer.Tick += delegate
            {
                _tipTimer.Stop();
                if (_hoverHost != null && _hoverHost.Hwnd != IntPtr.Zero) ShowTip();
            };
            Ensure();
        }

        public void SetEnabled(bool enabled)
        {
            if (_enabled == enabled) return;
            _enabled = enabled;
            if (!enabled)
            {
                DestroyAllHosts();
            }
            else
            {
                _tick = 0;
                Ensure();
            }
        }

        public void SetDevices(List<DeviceBattery> devices)
        {
            _devices = devices != null ? new List<DeviceBattery>(devices) : new List<DeviceBattery>();
            _tipText = BuildTipText();
            HideTip();
            // 鼠标仍悬停在电量条上时，数据刷新后自动重新显示最新提示，无需移动鼠标
            if (_hoverHost != null && _hoverHost.Hwnd != IntPtr.Zero)
            {
                _tipTimer.Stop();
                _tipTimer.Start();
            }
            foreach (BarHost h in _hosts)
            {
                h.Dirty = true;
                if (h.Hwnd != IntPtr.Zero)
                {
                    Repaint(h);
                    h.Dirty = false;
                    UpdatePosition(h);
                }
            }
        }

        public void Dispose()
        {
            _timer.Stop();
            _timer.Dispose();
            DestroyAllHosts();
            _tipTimer.Dispose();
            _tip.Dispose();
            DisposeFonts();
            if (_iconFamily != null) { _iconFamily.Dispose(); _iconFamily = null; }
            if (_textFamily != null) { _textFamily.Dispose(); _textFamily = null; }
            if (_active == this) _active = null;
        }

        // ---- 生命周期与定位 ----

        void Ensure()
        {
            if (!_enabled) return;
            _tick++;

            // 主任务栏与副屏任务栏列表每 2 秒刷新一次，已缓存的句柄不重复查找
            if (_tick == 1 || (_tick % 2) == 0 || _hosts.Count == 0)
                SyncTaskbars();

            for (int i = _hosts.Count - 1; i >= 0; i--)
            {
                BarHost h = _hosts[i];
                if (!IsWindow(h.Taskbar))
                {
                    RemoveHost(i);
                    continue;
                }
                h.Tick++;
                if (h.Notify == IntPtr.Zero || !IsWindow(h.Notify))
                {
                    h.Notify = FindWindowExW(h.Taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
                    if (h.Notify == IntPtr.Zero)
                    {
                        DestroyHostWindow(h);
                        continue;
                    }
                }
                if (h.Hwnd == IntPtr.Zero || !IsWindow(h.Hwnd))
                    CreateHostWindow(h);
                if (h.Hwnd == IntPtr.Zero) continue;

                // 主题和 DPI 查询有注册表/系统调用开销，每 5 秒检查一次即可
                if (h.Tick == 1 || (h.Tick % 5) == 0)
                {
                    bool light = ReadLightTheme();
                    int dpi = DpiForTaskbar(h.Taskbar);
                    if (light != h.Light || dpi != h.Dpi)
                    {
                        h.Light = light;
                        h.Dpi = dpi;
                        h.Dirty = true;
                    }
                }
                if (h.Dirty)
                {
                    Repaint(h);
                    h.Dirty = false;
                }
                UpdatePosition(h);
            }
        }

        void SyncTaskbars()
        {
            List<IntPtr> bars = new List<IntPtr>();
            IntPtr primary = FindWindowW("Shell_TrayWnd", null);
            if (primary != IntPtr.Zero) bars.Add(primary);
            EnumWindows(delegate(IntPtr hwnd, IntPtr lParam)
            {
                if (bars.Contains(hwnd)) return true;
                StringBuilder sb = new StringBuilder(64);
                if (GetClassNameW(hwnd, sb, sb.Capacity) > 0 &&
                    string.Equals(sb.ToString(), "Shell_SecondaryTrayWnd", StringComparison.Ordinal))
                    bars.Add(hwnd);
                return true;
            }, IntPtr.Zero);

            for (int i = _hosts.Count - 1; i >= 0; i--)
            {
                if (!bars.Contains(_hosts[i].Taskbar) || !IsWindow(_hosts[i].Taskbar))
                    RemoveHost(i);
            }

            foreach (IntPtr tb in bars)
            {
                BarHost existing = null;
                foreach (BarHost h in _hosts)
                    if (h.Taskbar == tb) { existing = h; break; }
                if (existing == null)
                {
                    BarHost h = new BarHost();
                    h.Taskbar = tb;
                    h.Light = ReadLightTheme();
                    h.Dpi = DpiForTaskbar(tb);
                    _hosts.Add(h);
                    CreateHostWindow(h);
                }
                else if (existing.Hwnd == IntPtr.Zero || !IsWindow(existing.Hwnd))
                {
                    CreateHostWindow(existing);
                }
            }
        }

        void RemoveHost(int index)
        {
            BarHost h = _hosts[index];
            if (_hoverHost == h)
            {
                _hoverHost = null;
                HideTip();
            }
            DestroyHostWindow(h);
            _hosts.RemoveAt(index);
        }

        void DestroyAllHosts()
        {
            for (int i = _hosts.Count - 1; i >= 0; i--)
            {
                DestroyHostWindow(_hosts[i]);
                _hosts.RemoveAt(i);
            }
            _hoverHost = null;
            _tipTimer.Stop();
            HideTip();
        }

        void DestroyHostWindow(BarHost h)
        {
            if (h.Hover && _hoverHost == h)
            {
                _hoverHost = null;
                HideTip();
            }
            if (h.Hwnd != IntPtr.Zero)
            {
                IntPtr x = h.Hwnd;
                h.Hwnd = IntPtr.Zero;
                DestroyWindow(x);
            }
            h.Notify = IntPtr.Zero;
            h.Feeds = IntPtr.Zero;
            h.Comp = IntPtr.Zero;
            h.Rebar = IntPtr.Zero;
            h.FeedsChecked = false;
            h.CompChecked = false;
            h.RebarChecked = false;
            h.LastLeft = -1; h.LastTop = -1; h.LastW = -1; h.LastH = -1;
            h.Hover = false;
        }

        int DpiForTaskbar(IntPtr taskbar)
        {
            try
            {
                if (taskbar != IntPtr.Zero)
                {
                    uint d = GetDpiForWindow(taskbar);
                    if (d >= 72) return (int)d;
                }
            }
            catch { }
            return 96;
        }

        static bool ReadLightTheme()
        {
            try
            {
                object v = Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "SystemUsesLightTheme", 0);
                if (v is int) return (int)v != 0;
            }
            catch { }
            return false;
        }

        void CreateHostWindow(BarHost h)
        {
            if (h.Taskbar == IntPtr.Zero) return;

            if (!_registered)
            {
                WNDCLASSEXW wc = new WNDCLASSEXW();
                wc.cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEXW));
                _wndProc = new WndProcDelegate(StaticWndProc);
                wc.lpfnWndProc = _wndProc;
                wc.hInstance = GetModuleHandleW(null);
                wc.hCursor = LoadCursorW(IntPtr.Zero, new IntPtr(32512)); // IDC_ARROW
                wc.lpszClassName = ClassName;
                if (RegisterClassExW(ref wc) == 0 && Marshal.GetLastWin32Error() != ERROR_CLASS_ALREADY_EXISTS)
                    return;
                _registered = true;
            }

            h.Hwnd = CreateWindowExW(WS_EX_LAYERED | WS_EX_NOACTIVATE, ClassName, "",
                WS_CHILD | WS_CLIPSIBLINGS | WS_VISIBLE, 0, 0, 1, 1, h.Taskbar, IntPtr.Zero,
                GetModuleHandleW(null), IntPtr.Zero);
            if (h.Hwnd == IntPtr.Zero) return;

            h.LastLeft = -1; h.LastTop = -1; h.LastW = -1; h.LastH = -1;
            h.Dirty = true;
        }

        void UpdatePosition(BarHost h)
        {
            if (h.Hwnd == IntPtr.Zero || h.Notify == IntPtr.Zero || h.W <= 0 || h.H <= 0) return;

            RECT tr, br, bar;
            if (!GetWindowRect(h.Notify, out tr)) return;
            if (!GetWindowRect(h.Taskbar, out br)) return;
            if (!GetClientRect(h.Taskbar, out bar)) return;

            bool vertical = (bar.Bottom - bar.Top) > (bar.Right - bar.Left);
            float s = h.Dpi / 96f;
            int margin = (int)Math.Round(2f * s);
            int left, top;

            if (vertical)
            {
                // 竖向任务栏：窗口宽度等于任务栏宽度，沿任务栏方向紧贴托盘上方/下方
                bool trayAtBottom = (tr.Top + tr.Bottom) > (br.Top + br.Bottom);
                POINT pt = new POINT();
                pt.X = br.Left;
                pt.Y = trayAtBottom ? tr.Top : tr.Bottom;
                ScreenToClient(h.Taskbar, ref pt);
                int clientH = bar.Bottom - bar.Top;
                left = 0;
                top = trayAtBottom ? pt.Y - h.H - margin : pt.Y + margin;
                if (top < 0) top = 0;
                if (top + h.H > clientH) top = Math.Max(0, clientH - h.H);
            }
            else
            {
                bool rtl = (GetWindowLongW(h.Taskbar, GWL_EXSTYLE) & WS_EX_LAYOUTRTL) != 0;
                int edge = rtl ? tr.Right : tr.Left;

                // Windows 10 的「资讯和兴趣」紧挨托盘左侧；不存在时只查一次并缓存结果
                if (!rtl)
                {
                    if (!h.FeedsChecked || (h.Feeds != IntPtr.Zero && !IsWindow(h.Feeds)))
                    {
                        h.Feeds = FindWindowExW(h.Taskbar, IntPtr.Zero, "ShellFeedsTaskbarViewWindow", null);
                        h.FeedsChecked = true;
                    }
                    if (h.Feeds != IntPtr.Zero && IsWindowVisible(h.Feeds))
                    {
                        RECT fr;
                        if (GetWindowRect(h.Feeds, out fr) && fr.Left < edge && fr.Right > fr.Left) edge = fr.Left;
                    }
                }

                POINT p = new POINT();
                p.X = edge;
                p.Y = br.Top;
                ScreenToClient(h.Taskbar, ref p);
                left = p.X - h.W - margin;
                top = 0;

                // Windows 10：任务按钮在 ReBarWindow32 里，收窄它以免按钮滑到电量条下面
                if (!h.CompChecked || (h.Comp != IntPtr.Zero && !IsWindow(h.Comp)))
                {
                    h.Comp = FindWindowExW(h.Taskbar, IntPtr.Zero, "Windows.UI.Composition.DesktopWindowContentBridge", null);
                    h.CompChecked = true;
                }
                if (h.Comp == IntPtr.Zero)
                {
                    if (!h.RebarChecked || (h.Rebar != IntPtr.Zero && !IsWindow(h.Rebar)))
                    {
                        h.Rebar = FindWindowExW(h.Taskbar, IntPtr.Zero, "ReBarWindow32", null);
                        h.RebarChecked = true;
                    }
                    if (h.Rebar != IntPtr.Zero)
                    {
                        RECT rr;
                        if (GetWindowRect(h.Rebar, out rr))
                        {
                            POINT tl = new POINT();
                            tl.X = rtl ? rr.Right : rr.Left;
                            tl.Y = rr.Top;
                            ScreenToClient(h.Taskbar, ref tl);
                            if (tl.X + (rr.Right - rr.Left) > left && left > tl.X)
                                SetWindowPos(h.Rebar, IntPtr.Zero, tl.X, tl.Y, left - tl.X, rr.Bottom - rr.Top, SWP_NOACTIVATE);
                        }
                    }
                }
            }

            bool covered = GetWindow(h.Hwnd, GW_HWNDPREV) != IntPtr.Zero;
            bool changed = left != h.LastLeft || top != h.LastTop || h.W != h.LastW || h.H != h.LastH;
            if (covered || changed)
            {
                SetWindowPos(h.Hwnd, IntPtr.Zero, left, top, h.W, h.H, SWP_NOACTIVATE | SWP_SHOWWINDOW);
                h.LastLeft = left; h.LastTop = top; h.LastW = h.W; h.LastH = h.H;
            }
        }

        // ---- 窗口消息 ----

        static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp)
        {
            TaskbarWidget w = _active;
            if (w != null) return w.WndProc(hwnd, msg, wp, lp);
            return DefWindowProcW(hwnd, msg, wp, lp);
        }

        BarHost FindHost(IntPtr hwnd)
        {
            foreach (BarHost h in _hosts)
                if (h.Hwnd == hwnd) return h;
            return null;
        }

        IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp)
        {
            if (msg == WM_MOUSEMOVE)
            {
                BarHost h = FindHost(hwnd);
                if (h != null && !h.Hover)
                {
                    h.Hover = true;
                    _hoverHost = h;
                    TRACKMOUSEEVENT tme = new TRACKMOUSEEVENT();
                    tme.cbSize = (uint)Marshal.SizeOf(typeof(TRACKMOUSEEVENT));
                    tme.dwFlags = TME_LEAVE;
                    tme.hwndTrack = hwnd;
                    TrackMouseEvent(ref tme);
                    Repaint(h);
                    _tipTimer.Stop();
                    _tipTimer.Start();
                }
                return IntPtr.Zero;
            }
            if (msg == WM_MOUSELEAVE)
            {
                BarHost h = FindHost(hwnd);
                if (h != null)
                {
                    h.Hover = false;
                    if (_hoverHost == h) _hoverHost = null;
                    Repaint(h);
                }
                _tipTimer.Stop();
                HideTip();
                return IntPtr.Zero;
            }
            if (msg == WM_LBUTTONUP)
            {
                _tipTimer.Stop();
                HideTip();
                EventHandler h = Click;
                if (h != null) h(this, EventArgs.Empty);
                return IntPtr.Zero;
            }
            if (msg == WM_RBUTTONUP)
            {
                _tipTimer.Stop();
                HideTip();
                EventHandler h = RightClick;
                if (h != null) h(this, EventArgs.Empty);
                return IntPtr.Zero;
            }
            if (msg == WM_MOUSEACTIVATE) return new IntPtr(MA_NOACTIVATE);
            return DefWindowProcW(hwnd, msg, wp, lp);
        }

        // ---- 内容 ----

        static int WidgetOrder(string kind)
        {
            if (kind == "键鼠" || kind == "鼠标") return 0;
            if (kind == "键盘") return 1;
            if (kind == "耳机") return 2;
            if (kind == "手柄") return 3;
            return 4;
        }

        static char KindGlyph(DeviceBattery d)
        {
            if (d.Kind == "耳机") return (char)0xE7F6;      // Headphone
            if (d.Kind == "鼠标" || d.Kind == "键鼠") return (char)0xE962; // Mouse
            if (d.Kind == "键盘") return (char)0xE765;      // KeyboardClassic
            if (d.Kind == "手柄") return (char)0xE7FC;      // Game
            if (d.Detail != null && d.Detail.StartsWith("蓝牙")) return (char)0xE702; // Bluetooth
            return (char)0xE772;                            // Devices
        }

        List<Piece> BuildPieces(BarHost h)
        {
            float s = h.Dpi / 96f;
            bool light = h.Light;
            Color fg = light ? Color.FromArgb(28, 28, 28) : Color.FromArgb(245, 245, 245);
            Color good = light ? Color.FromArgb(22, 138, 76) : Color.FromArgb(82, 198, 118);
            Color low = light ? Color.FromArgb(196, 36, 48) : Color.FromArgb(255, 96, 96);
            Color charge = light ? Color.FromArgb(0, 108, 205) : Color.FromArgb(96, 200, 255);
            Color sep = light ? Color.FromArgb(0, 0, 0) : Color.FromArgb(255, 255, 255);

            List<DeviceBattery> shown = new List<DeviceBattery>();
            foreach (DeviceBattery d in _devices)
                if (d.Percent.HasValue) shown.Add(d);
            shown.Sort(delegate(DeviceBattery a, DeviceBattery b)
            {
                int ka = WidgetOrder(a.Kind), kb = WidgetOrder(b.Kind);
                if (ka != kb) return ka.CompareTo(kb);
                return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
            });

            List<Piece> list = new List<Piece>();
            if (shown.Count == 0)
            {
                Piece ph = new Piece();
                ph.Glyph = ((char)0xE996).ToString(); // BatteryUnknown
                ph.SizePx = 16f; ph.Color = fg; ph.Alpha = 130;
                list.Add(ph);
                return list;
            }

            for (int i = 0; i < shown.Count; i++)
            {
                DeviceBattery d = shown[i];
                int pct = d.Percent.Value;
                bool charging = d.Charging == true;
                bool lowBat = pct <= 20 && !charging;

                Piece icon = new Piece();
                icon.Glyph = KindGlyph(d).ToString();
                icon.SizePx = 16f; icon.Color = fg; icon.Alpha = d.Offline ? 130 : 255;
                icon.GapAfter = 4f * s;
                list.Add(icon);

                Piece text = new Piece();
                text.Text = pct + "%";
                text.SizePx = 13.5f;
                // 充电中：百分比改为蓝色并紧跟醒目的闪电图标，和普通绿色百分比明显区分
                text.Color = charging ? charge : (lowBat ? low : good);
                text.Alpha = d.Offline ? 105 : 255;
                text.GapAfter = charging ? 3f * s : 0;
                list.Add(text);

                if (charging)
                {
                    Piece bolt = new Piece();
                    bolt.Glyph = ((char)0xE945).ToString(); // LightningBolt
                    bolt.SizePx = 14f; bolt.Color = charge; bolt.Alpha = 255;
                    list.Add(bolt);
                }

                if (i < shown.Count - 1)
                {
                    Piece div = new Piece();
                    div.Divider = true; div.Color = sep; div.Alpha = 60;
                    div.GapBefore = 8f * s; div.GapAfter = 8f * s;
                    list.Add(div);
                }
            }
            return list;
        }

        string BuildTipText()
        {
            StringBuilder sb = new StringBuilder();
            foreach (DeviceBattery d in _devices)
            {
                if (!d.Percent.HasValue) continue;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(d.Name).Append('：').Append(d.Percent.Value).Append('%');
                if (d.Charging == true) sb.Append("（充电中）");
                if (d.Offline) sb.Append("（").Append(d.Detail).Append("）");
                else if (d.Percent.Value <= 20) sb.Append("（电量偏低）");
            }
            if (sb.Length == 0) sb.Append("外设电量：暂未发现可显示的外设");
            return sb.ToString();
        }

        void ShowTip()
        {
            if (_hoverHost == null || _hoverHost.Hwnd == IntPtr.Zero || !IsWindow(_hoverHost.Hwnd)) return;
            RECT wr;
            if (!GetWindowRect(_hoverHost.Hwnd, out wr)) return;
            _tip.ShowFor(_tipText, new Rectangle(wr.Left, wr.Top, wr.Right - wr.Left, wr.Bottom - wr.Top));
        }

        void HideTip()
        {
            _tip.HideTip();
        }

        // ---- 绘制 ----

        static FontFamily PickFamily(string first, string second)
        {
            try { return new FontFamily(first); } catch { }
            try { return new FontFamily(second); } catch { }
            return new FontFamily(GenericFontFamilies.SansSerif);
        }

        void DisposeFonts()
        {
            foreach (FontSet fs in _fonts.Values)
            {
                if (fs.Icon != null) fs.Icon.Dispose();
                if (fs.Bolt != null) fs.Bolt.Dispose();
                if (fs.Text != null) fs.Text.Dispose();
            }
            _fonts.Clear();
        }

        void EnsureFonts(int dpi, float s)
        {
            FontSet fs;
            if (_fonts.TryGetValue(dpi, out fs)) return;
            if (_iconFamily == null) _iconFamily = PickFamily("Segoe Fluent Icons", "Segoe MDL2 Assets");
            if (_textFamily == null) _textFamily = PickFamily("Segoe UI Semibold", "Segoe UI");
            fs = new FontSet();
            fs.Icon = new Font(_iconFamily, 16f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            fs.Bolt = new Font(_iconFamily, 14f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            fs.Text = new Font(_textFamily, 13.5f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            _fonts[dpi] = fs;
        }

        Font PieceFont(int dpi, Piece p)
        {
            FontSet fs;
            if (!_fonts.TryGetValue(dpi, out fs)) return null;
            if (p.Glyph == null) return fs.Text;
            return p.SizePx >= 15f ? fs.Icon : fs.Bolt;
        }

        static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            float d = radius * 2f;
            if (d <= 0 || r.Width <= 0 || r.Height <= 0)
            {
                p.AddRectangle(r);
                return p;
            }
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        void Repaint(BarHost h)
        {
            if (h.Hwnd == IntPtr.Zero || h.Taskbar == IntPtr.Zero) return;

            RECT bar;
            if (!GetClientRect(h.Taskbar, out bar)) return;
            int barW = bar.Right - bar.Left;
            int barH = bar.Bottom - bar.Top;
            if (barW <= 0 || barH <= 0) return;

            bool vertical = barH > barW;
            int cross = vertical ? barW : barH;
            float s = h.Dpi / 96f;
            List<Piece> pieces = BuildPieces(h);
            EnsureFonts(h.Dpi, s);
            int W;
            using (Bitmap measure = new Bitmap(1, 1, PixelFormat.Format32bppPArgb))
            using (Graphics mg = Graphics.FromImage(measure))
            using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic))
            {
                sf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
                foreach (Piece p in pieces)
                {
                    if (p.Divider)
                    {
                        p.Width = 1f * s;
                        p.Height = 0;
                        continue;
                    }
                    bool glyph = p.Glyph != null;
                    SizeF sz = mg.MeasureString(glyph ? p.Glyph : p.Text, PieceFont(h.Dpi, p), 1000, sf);
                    p.Width = sz.Width;
                    p.Height = sz.Height;
                }
                float total = 16f * s;
                foreach (Piece p in pieces) total += p.GapBefore + p.Width + p.GapAfter;
                W = (int)Math.Ceiling(total);
            }
            if (W <= 0) return;

            using (Bitmap bmp = new Bitmap(W, cross, PixelFormat.Format32bppPArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    // 几乎全透明（alpha=1）的底：整条区域都能接收鼠标，同时不遮住任务栏背景
                    g.Clear(Color.FromArgb(1, 0, 0, 0));

                    if (h.Hover)
                    {
                        RectangleF hr = new RectangleF(4f * s, 4f * s, W - 8f * s, cross - 8f * s);
                        using (GraphicsPath path = RoundRect(hr, 4f * s))
                        using (SolidBrush br = new SolidBrush(h.Light ? Color.FromArgb(24, 0, 0, 0) : Color.FromArgb(28, 255, 255, 255)))
                            g.FillPath(br, path);
                    }

                    using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic))
                    {
                        sf.FormatFlags |= StringFormatFlags.NoWrap;
                        float x = 8f * s;
                        foreach (Piece p in pieces)
                        {
                            x += p.GapBefore;
                            if (p.Divider)
                            {
                                float dh = 15f * s;
                                using (Pen pen = new Pen(Color.FromArgb(p.Alpha, p.Color), 1f * s))
                                    g.DrawLine(pen, x + p.Width / 2f, (cross - dh) / 2f, x + p.Width / 2f, (cross + dh) / 2f);
                            }
                            else
                            {
                                bool glyph = p.Glyph != null;
                                using (SolidBrush br = new SolidBrush(Color.FromArgb(p.Alpha, p.Color)))
                                {
                                    float y = (cross - p.Height) / 2f;
                                    g.DrawString(glyph ? p.Glyph : p.Text, PieceFont(h.Dpi, p), br, x, y, sf);
                                }
                            }
                            x += p.Width + p.GapAfter;
                        }
                    }
                }

                if (vertical)
                {
                    bmp.RotateFlip(RotateFlipType.Rotate90FlipNone);
                    PushBitmap(h, bmp, cross, W);
                    h.W = cross;
                    h.H = W;
                }
                else
                {
                    PushBitmap(h, bmp, W, cross);
                    h.W = W;
                    h.H = cross;
                }
                h.Vertical = vertical;
            }
        }

        void PushBitmap(BarHost h, Bitmap bmp, int W, int H)
        {
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                IntPtr screen = GetDC(IntPtr.Zero);
                IntPtr mem = CreateCompatibleDC(screen);
                try
                {
                    BITMAPINFO bi = new BITMAPINFO();
                    bi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
                    bi.bmiHeader.biWidth = W;
                    bi.bmiHeader.biHeight = -H; // top-down
                    bi.bmiHeader.biPlanes = 1;
                    bi.bmiHeader.biBitCount = 32;
                    bi.bmiHeader.biCompression = 0;
                    IntPtr bits;
                    IntPtr hbmp = CreateDIBSection(mem, ref bi, 0, out bits, IntPtr.Zero, 0);
                    if (hbmp == IntPtr.Zero) return;
                    try
                    {
                        int row = W * 4;
                        for (int y = 0; y < H; y++)
                            CopyMemory(new IntPtr(bits.ToInt64() + (long)y * row),
                                new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride), row);
                        IntPtr old = SelectObject(mem, hbmp);
                        POINT src = new POINT();
                        SIZE size = new SIZE();
                        size.CX = W; size.CY = H;
                        BLENDFUNCTION bf = new BLENDFUNCTION();
                        bf.BlendOp = 0;              // AC_SRC_OVER
                        bf.BlendFlags = 0;
                        bf.SourceConstantAlpha = 255;
                        bf.AlphaFormat = 1;          // AC_SRC_ALPHA
                        UpdateLayeredWindow(h.Hwnd, screen, IntPtr.Zero, ref size, mem, ref src, 0, ref bf, ULW_ALPHA);
                        SelectObject(mem, old);
                    }
                    finally
                    {
                        DeleteObject(hbmp);
                    }
                }
                finally
                {
                    DeleteDC(mem);
                    ReleaseDC(IntPtr.Zero, screen);
                }
            }
            finally
            {
                bmp.UnlockBits(bd);
            }
        }
    }
}
