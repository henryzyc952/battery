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
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length > 0 && string.Equals(args[0], "--dump", StringComparison.OrdinalIgnoreCase))
            {
                string target = Path.Combine(Settings.DataDir, "dump.txt");
                File.WriteAllLines(target, BatteryReader.Dump().ToArray(), Encoding.UTF8);
                return;
            }

            bool createdNew;
            using (Mutex mutex = new Mutex(true, @"Local\BatteryTray.SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    return; // 已经有一个实例在跑
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                bool openPanel = false;
                foreach (string a in args)
                    if (string.Equals(a, "--show", StringComparison.OrdinalIgnoreCase)) openPanel = true;
                Application.Run(new TrayContext(openPanel));
            }
        }
    }
}
