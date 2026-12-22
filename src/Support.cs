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
    static class Memory
    {
        static DateTime _lastTrim = DateTime.MinValue;

        public static void Trim()
        {
            try
            {
                DateTime now = DateTime.UtcNow;
                using (Process p = Process.GetCurrentProcess())
                {
                    // 蓝牙监听可能每十几秒就触发一次扫描：工作集正常时最多 5 分钟回收一次，
                    // 打开过面板/菜单等导致工作集偏高时尽快回收（回收后工作集回落，后续恢复 5 分钟节流）。
                    bool high = p.WorkingSet64 > 16L * 1024 * 1024;
                    double minMinutes = high ? 0.1 : 5.0;
                    if (_lastTrim != DateTime.MinValue && (now - _lastTrim).TotalMinutes < minMinutes) return;
                    _lastTrim = now;
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    Native.EmptyWorkingSet(p.Handle);
                }
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------
    // 开机自启动 (HKCU Run)
    // ------------------------------------------------------------------

    static class AutoStart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "BatteryTray";

        static string ExpectedCommand()
        {
            return "\"" + Application.ExecutablePath + "\"";
        }

        public static bool IsEnabled()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, false))
                {
                    if (k == null) return false;
                    string v = k.GetValue(ValueName) as string;
                    if (string.IsNullOrEmpty(v)) return false;
                    // 程序被移动/重命名后旧路径仍留在注册表里，按未启用处理，点击菜单可写入新路径
                    return string.Equals(v.Trim(), ExpectedCommand(), StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { return false; }
        }

        public static void SetEnabled(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (k == null) return;
                    if (on)
                        k.SetValue(ValueName, ExpectedCommand());
                    else
                        k.DeleteValue(ValueName, false);
                }
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------
    // 托盘图标（运行时绘制，不依赖外部 ico 文件）
    // ------------------------------------------------------------------

    static class TrayIcon
    {
        public static Icon Build(List<DeviceBattery> devices)
        {
            int min = -1;
            foreach (DeviceBattery d in devices)
            {
                if (d.Offline || !d.Percent.HasValue) continue;
                if (min < 0 || d.Percent.Value < min) min = d.Percent.Value;
            }

            Size size = SystemInformation.SmallIconSize;
            int w = Math.Max(16, size.Width);
            int h = Math.Max(16, size.Height);

            using (Bitmap bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);

                    Color color;
                    if (min < 0) color = Color.FromArgb(150, 150, 150);
                    else if (min <= 20) color = Color.FromArgb(226, 62, 62);
                    else if (min <= 50) color = Color.FromArgb(232, 149, 24);
                    else color = Color.FromArgb(52, 176, 92);

                    float pad = w / 16f;
                    RectangleF body = new RectangleF(pad * 0.8f, pad * 4.2f, pad * 11.6f, pad * 7.6f);
                    RectangleF nub = new RectangleF(body.Right + pad * 0.35f, pad * 6.4f, pad * 1.5f, pad * 3.2f);

                    using (Pen pen = new Pen(color, Math.Max(1f, pad * 1.1f)))
                        g.DrawRectangle(pen, body.X, body.Y, body.Width, body.Height);
                    using (SolidBrush b = new SolidBrush(color))
                        g.FillRectangle(b, nub);

                    if (min >= 0)
                    {
                        float innerW = body.Width - pad * 2.2f;
                        float fillW = innerW * Math.Max(4, min) / 100f;
                        RectangleF fill = new RectangleF(body.X + pad * 1.1f, body.Y + pad * 1.1f,
                            fillW, body.Height - pad * 2.2f);
                        using (SolidBrush b = new SolidBrush(color))
                            g.FillRectangle(b, fill);
                    }
                    else
                    {
                        // 未知电量：画一条斜线
                        using (Pen pen = new Pen(color, Math.Max(1f, pad * 0.9f)))
                            g.DrawLine(pen, body.Left + pad, body.Bottom - pad, body.Right - pad, body.Top + pad);
                    }
                }

                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (Icon tmp = Icon.FromHandle(hIcon))
                        return (Icon)tmp.Clone();
                }
                finally
                {
                    Native.DestroyIcon(hIcon);
                }
            }
        }
    }
}
