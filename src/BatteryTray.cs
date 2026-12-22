// BatteryTray - 任务栏外设电量监视器
// 编译: build.ps1 (使用系统自带 .NET Framework 的 csc.exe)
// 目标框架: .NET Framework 4.x (C# 5 语法，兼容 Framework 自带的 csc)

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

    // ------------------------------------------------------------------
    // 数据模型
    // ------------------------------------------------------------------

    sealed class DeviceBattery
    {
        public string Name = "";
        public string Kind = "其他";      // 键盘 / 鼠标 / 耳机 / 手柄 / 其他
        public string Key = "";           // 稳定标识（MAC/ContainerId/实例），用于缓存与状态
        public string Detail = "";        // VID/PID 或 蓝牙地址，用于区分同名设备
        public int? Percent;              // null = 该设备不上报电量
        public bool ReportsPower;         // 是否上报电量
        public bool Offline;              // 当前未连接，显示的是上次读到的电量
        public bool? Charging;            // 仅部分厂商协议能读到
    }

    sealed class Settings
    {
        public int IntervalHours = 6;
        public bool TaskbarWidget = true;

        public static string DataDir
        {
            get
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "BatteryTray");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public static string SettingsFile
        {
            get { return Path.Combine(DataDir, "settings.ini"); }
        }

        public static string LogFile
        {
            get { return Path.Combine(DataDir, "battery.log"); }
        }

        // 日志超过 200 KB 时轮转为 battery.log.old，保留上一次历史便于排查
        public static void RotateLog()
        {
            try
            {
                FileInfo fi = new FileInfo(LogFile);
                if (!fi.Exists || fi.Length <= 200 * 1024) return;
                string old = LogFile + ".old";
                if (File.Exists(old)) File.Delete(old);
                File.Move(LogFile, old);
            }
            catch { }
        }

        public static Settings Load()
        {
            Settings s = new Settings();
            try
            {
                if (File.Exists(SettingsFile))
                {
                    foreach (string raw in File.ReadAllLines(SettingsFile))
                    {
                        string line = raw.Trim();
                        if (line.Length == 0 || line.StartsWith("#")) continue;
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        string key = line.Substring(0, eq).Trim();
                        string val = line.Substring(eq + 1).Trim();
                        if (string.Equals(key, "IntervalHours", StringComparison.OrdinalIgnoreCase))
                        {
                            int h;
                            if (int.TryParse(val, out h) && h >= 1 && h <= 168) s.IntervalHours = h;
                        }
                        else if (string.Equals(key, "TaskbarWidget", StringComparison.OrdinalIgnoreCase))
                        {
                            s.TaskbarWidget = !(val == "0" || string.Equals(val, "false", StringComparison.OrdinalIgnoreCase));
                        }
                    }
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                File.WriteAllText(SettingsFile,
                    "# BatteryTray 配置\r\nIntervalHours=" + IntervalHours +
                    "\r\nTaskbarWidget=" + (TaskbarWidget ? "1" : "0") + "\r\n",
                    Encoding.UTF8);
            }
            catch { }
        }
    }

    // 记录每台外设最后一次读到的电量，用来在设备暂时断开/休眠时灰显「上次 xx%」
    sealed class DeviceCache
    {
        sealed class Entry
        {
            public string Key, Name, Kind;
            public int Percent;
            public DateTime LastSeen;
        }

        const int KeepDays = 7;
        readonly Dictionary<string, Entry> _map = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        static string FilePath
        {
            get { return Path.Combine(Settings.DataDir, "state.tsv"); }
        }

        public static DeviceCache Load()
        {
            DeviceCache c = new DeviceCache();
            try
            {
                if (!File.Exists(FilePath)) return c;
                foreach (string raw in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    string[] p = raw.Split('\t');
                    if (p.Length < 5) continue;
                    Entry e = new Entry();
                    e.Key = p[0];
                    e.Name = p[1];
                    e.Kind = p[2];
                    int pct;
                    long sec;
                    if (!int.TryParse(p[3], out pct)) continue;
                    if (!long.TryParse(p[4], out sec)) continue;
                    if (pct < 1 || pct > 100) continue;
                    e.Percent = pct;
                    e.LastSeen = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(sec).ToLocalTime();
                    c._map[e.Key] = e;
                }
            }
            catch { }
            return c;
        }

        public void Save()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                foreach (Entry e in _map.Values)
                {
                    sb.Append(e.Key.Replace('\t', ' ')).Append('\t')
                      .Append(e.Name.Replace('\t', ' ')).Append('\t')
                      .Append(e.Kind.Replace('\t', ' ')).Append('\t')
                      .Append(e.Percent).Append('\t')
                      .Append((long)e.LastSeen.ToUniversalTime().Subtract(new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds)
                      .Append("\r\n");
                }
                File.WriteAllText(FilePath, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        public static string CacheKey(DeviceBattery d)
        {
            if (!string.IsNullOrEmpty(d.Key)) return d.Key;
            if (!string.IsNullOrEmpty(d.Detail)) return d.Detail;
            return d.Name ?? "";
        }

        // 返回 true 表示名称/类型/电量发生了需要立即落盘的变化
        public bool Update(List<DeviceBattery> live, DateTime now)
        {
            bool changed = false;
            foreach (DeviceBattery d in live)
            {
                if (d.Offline) continue;
                string key = CacheKey(d);
                if (string.IsNullOrEmpty(key)) continue;
                // 兼容旧版本以 Detail 为 key 的缓存：设备在线时移除旧 key
                if (!string.IsNullOrEmpty(d.Detail) &&
                    !string.Equals(d.Detail, key, StringComparison.OrdinalIgnoreCase) &&
                    _map.Remove(d.Detail))
                    changed = true;
                if (!d.Percent.HasValue) continue;

                Entry e;
                if (!_map.TryGetValue(key, out e))
                {
                    e = new Entry();
                    e.Key = key;
                    _map[key] = e;
                    changed = true;
                }
                if (!string.Equals(e.Name, d.Name, StringComparison.Ordinal) ||
                    !string.Equals(e.Kind, d.Kind, StringComparison.Ordinal) ||
                    e.Percent != d.Percent.Value)
                    changed = true;
                e.Name = d.Name;
                e.Kind = d.Kind;
                e.Percent = d.Percent.Value;
                e.LastSeen = now;
            }
            List<string> expired = new List<string>();
            foreach (Entry e in _map.Values)
                if ((now - e.LastSeen).TotalDays > KeepDays) expired.Add(e.Key);
            if (expired.Count > 0) changed = true;
            foreach (string k in expired) _map.Remove(k);
            return changed;
        }

        public bool TryGetPercent(string key, out int percent)
        {
            percent = 0;
            if (string.IsNullOrEmpty(key)) return false;
            Entry e;
            if (!_map.TryGetValue(key, out e)) return false;
            percent = e.Percent;
            return true;
        }

        public List<DeviceBattery> Offline(List<DeviceBattery> live, DateTime now)
        {
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DeviceBattery d in live)
            {
                string key = CacheKey(d);
                if (!string.IsNullOrEmpty(key)) seen.Add(key);
            }

            List<Entry> list = new List<Entry>();
            foreach (Entry e in _map.Values)
            {
                if (seen.Contains(e.Key)) continue;
                if ((now - e.LastSeen).TotalDays > KeepDays) continue;
                list.Add(e);
            }
            list.Sort(delegate(Entry a, Entry b) { return b.LastSeen.CompareTo(a.LastSeen); });

            List<DeviceBattery> result = new List<DeviceBattery>();
            foreach (Entry e in list)
            {
                DeviceBattery d = new DeviceBattery();
                d.Name = e.Name;
                d.Kind = e.Kind;
                d.Key = e.Key;
                d.Percent = e.Percent;
                d.Offline = true;
                d.ReportsPower = true;
                d.Detail = "离线 · " + e.LastSeen.ToString("MM-dd HH:mm");
                result.Add(d);
            }
            return result;
        }
    }

    // ------------------------------------------------------------------
    // SetupAPI / Win32
    // ------------------------------------------------------------------

    static class Native
    {
        public const uint DIGCF_PRESENT = 0x00000002;
        public const uint DIGCF_ALLCLASSES = 0x00000004;

        public const uint SPDRP_DEVICEDESC = 0x00000000;
        public const uint SPDRP_CLASS = 0x00000009;
        public const uint SPDRP_FRIENDLYNAME = 0x0000000C;

        // DEVPKEY_Bluetooth_Battery  {104EA319-6EE2-4701-BD47-8DDBF425BBE5}, 2
        public static Guid BluetoothBatteryFmtId = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5");
        public const uint BluetoothBatteryPid = 2;

        // DEVPKEY_Device_ContainerId {8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C}, 2
        public static Guid ContainerIdFmtId = new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C");
        public const uint ContainerIdPid = 2;

        // DEVPKEY_Device_BusReportedDeviceDesc {540B947E-8B40-45BC-A8A2-6A0B894CBDA2}, 4
        // USB 复合设备（接收器）的型号字符串，例如 "M8SE 2.4G"
        public static Guid BusReportedDescFmtId = new Guid("540B947E-8B40-45BC-A8A2-6A0B894CBDA2");
        public const uint BusReportedDescPid = 4;

        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DEVPROPKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SetupDiGetClassDevs(IntPtr classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetupDiGetDeviceInstanceId(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, StringBuilder deviceInstanceId, uint deviceInstanceIdSize, out uint requiredSize);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetupDiGetDeviceRegistryProperty(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, uint property, out uint propertyRegDataType, byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetupDiGetDeviceProperty(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, ref DEVPROPKEY propertyKey, out uint propertyType, byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        public static extern uint CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        public static extern uint CM_Get_DevNode_PropertyW(uint devInst, ref DEVPROPKEY propertyKey,
            out uint propertyType, byte[] propertyBuffer, ref uint propertyBufferSize, uint flags);

        [DllImport("psapi.dll")]
        public static extern bool EmptyWorkingSet(IntPtr hProcess);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern IntPtr WindowFromPoint(POINT p);

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT p);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr hIcon);

        public static string GetInstanceId(IntPtr set, ref SP_DEVINFO_DATA did)
        {
            StringBuilder sb = new StringBuilder(512);
            uint required;
            if (SetupDiGetDeviceInstanceId(set, ref did, sb, (uint)sb.Capacity, out required))
                return sb.ToString();
            return null;
        }

        public static string GetRegString(IntPtr set, ref SP_DEVINFO_DATA did, uint prop)
        {
            byte[] buf = new byte[1024];
            uint type, required;
            if (!SetupDiGetDeviceRegistryProperty(set, ref did, prop, out type, buf, (uint)buf.Length, out required))
                return null;
            if (required < 2) return null;
            int len = (int)Math.Min(required, (uint)buf.Length);
            return Encoding.Unicode.GetString(buf, 0, len).TrimEnd('\0');
        }

        public static string GetStringProp(IntPtr set, ref SP_DEVINFO_DATA did, Guid fmtid, uint pid)
        {
            DEVPROPKEY key = new DEVPROPKEY();
            key.fmtid = fmtid;
            key.pid = pid;
            byte[] buf = new byte[1024];
            uint type, required;
            if (!SetupDiGetDeviceProperty(set, ref did, ref key, out type, buf, (uint)buf.Length, out required, 0))
                return null;
            if (type != 0x00000012 || required < 2) return null; // DEVPROP_TYPE_STRING
            int len = (int)Math.Min(required, (uint)buf.Length);
            return Encoding.Unicode.GetString(buf, 0, len).TrimEnd('\0');
        }

        public static Guid? GetGuidProp(IntPtr set, ref SP_DEVINFO_DATA did, Guid fmtid, uint pid)
        {
            DEVPROPKEY key = new DEVPROPKEY();
            key.fmtid = fmtid;
            key.pid = pid;
            byte[] buf = new byte[64];
            uint type, required;
            if (!SetupDiGetDeviceProperty(set, ref did, ref key, out type, buf, (uint)buf.Length, out required, 0))
                return null;
            if (type != 0x0000000D || required < 16) return null; // DEVPROP_TYPE_GUID
            byte[] g = new byte[16];
            Array.Copy(buf, g, 16);
            return new Guid(g);
        }

        // 轻量读取单个设备节点的蓝牙电量属性，不枚举设备也不触发 GATT 通信
        public static int? ReadBluetoothBattery(string instanceId)
        {
            try
            {
                uint devInst;
                if (CM_Locate_DevNodeW(out devInst, instanceId, 0) != 0) return null;
                DEVPROPKEY key = new DEVPROPKEY();
                key.fmtid = BluetoothBatteryFmtId;
                key.pid = BluetoothBatteryPid;
                byte[] buf = new byte[16];
                uint type;
                uint size = (uint)buf.Length;
                if (CM_Get_DevNode_PropertyW(devInst, ref key, out type, buf, ref size, 0) != 0) return null;
                switch (type)
                {
                    case 0x02: return (int)(sbyte)buf[0];
                    case 0x03: return (int)buf[0];
                    case 0x04: return (int)BitConverter.ToInt16(buf, 0);
                    case 0x05: return (int)BitConverter.ToUInt16(buf, 0);
                    case 0x06: return BitConverter.ToInt32(buf, 0);
                    case 0x07: return (int)BitConverter.ToUInt32(buf, 0);
                    case 0x12:
                        {
                            string s = Encoding.Unicode.GetString(buf, 0, (int)Math.Min(size, (uint)buf.Length)).TrimEnd('\0');
                            int v;
                            if (int.TryParse(s, out v)) return v;
                            return null;
                        }
                    default: return null;
                }
            }
            catch { return null; }
        }

        public static int? GetIntProp(IntPtr set, ref SP_DEVINFO_DATA did, Guid fmtid, uint pid)
        {
            DEVPROPKEY key = new DEVPROPKEY();
            key.fmtid = fmtid;
            key.pid = pid;
            byte[] buf = new byte[128];
            uint type, required;
            if (!SetupDiGetDeviceProperty(set, ref did, ref key, out type, buf, (uint)buf.Length, out required, 0))
                return null;
            switch (type)
            {
                case 0x02: return (int)(sbyte)buf[0];              // SBYTE
                case 0x03: return (int)buf[0];                     // BYTE
                case 0x04: return (int)BitConverter.ToInt16(buf, 0);  // INT16
                case 0x05: return (int)BitConverter.ToUInt16(buf, 0); // UINT16
                case 0x06: return BitConverter.ToInt32(buf, 0);    // INT32
                case 0x07: return (int)BitConverter.ToUInt32(buf, 0); // UINT32
                case 0x12:                                          // STRING
                    {
                        string s = Encoding.Unicode.GetString(buf, 0, (int)Math.Min(required, (uint)buf.Length)).TrimEnd('\0');
                        int v;
                        if (int.TryParse(s, out v)) return v;
                        return null;
                    }
                default: return null;
            }
        }
    }

    // ------------------------------------------------------------------
    // 2.4G 接收器厂商电量协议（富芮坤/Freqchip 方案，VID_A8A5:2255）
    // 控制集合 FF01:0010，Report ID 0 + 64 字节查询 55 30 A5 0B 2E 01 01 01，
    // 应答 AA 30 A5 0B 0A 01 01 01 <电量> <充电标志>。只读，不写任何配置。
    // 参考: WXH666-bit/DeskPerch docs/LANGTU-M8.md, late-autumn-gif/mousedock
    // ------------------------------------------------------------------

    static class HidBattery
    {
        public sealed class Result
        {
            public string Container;
            public int Percent;
            public bool? Charging;
        }

        const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
        const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;
        const uint FILE_FLAG_OVERLAPPED = 0x40000000;
        const uint DIGCF_PRESENT = 0x2, DIGCF_DEVICEINTERFACE = 0x10;
        const int ERROR_IO_PENDING = 997;

        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVICE_INTERFACE_DATA
        {
            public uint cbSize;
            public Guid InterfaceClassGuid;
            public uint Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct OVERLAPPED
        {
            public IntPtr Internal;
            public IntPtr InternalHigh;
            public uint Offset;
            public uint OffsetHigh;
            public IntPtr hEvent;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr e, IntPtr p, uint f);
        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiEnumDeviceInterfaces(IntPtr s, IntPtr d, ref Guid g, uint i, ref SP_DEVICE_INTERFACE_DATA did);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr s, ref SP_DEVICE_INTERFACE_DATA did, IntPtr detail, uint size, out uint req, IntPtr devInfo);
        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiDestroyDeviceInfoList(IntPtr s);
        [DllImport("hid.dll")]
        static extern void HidD_GetHidGuid(out Guid g);
        [DllImport("hid.dll", SetLastError = true)]
        static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr data);
        [DllImport("hid.dll")]
        static extern bool HidD_FreePreparsedData(IntPtr d);
        [DllImport("hid.dll")]
        static extern int HidP_GetCaps(IntPtr d, IntPtr caps);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFileW(string n, uint a, uint sh, IntPtr sec, uint disp, uint fl, IntPtr t);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool WriteFile(SafeFileHandle h, byte[] b, uint n, out uint w, ref OVERLAPPED ov);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadFile(SafeFileHandle h, byte[] b, uint n, out uint r, ref OVERLAPPED ov);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetOverlappedResult(SafeFileHandle h, ref OVERLAPPED ov, out uint t, bool wait);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CancelIoEx(SafeFileHandle h, ref OVERLAPPED ov);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateEventW(IntPtr sa, bool manual, bool init, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ResetEvent(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr h);

        public static List<Result> QueryAll()
        {
            List<Result> results = new List<Result>();
            Guid hidGuid;
            HidD_GetHidGuid(out hidGuid);
            IntPtr set = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (set == IntPtr.Zero || set == new IntPtr(-1)) return results;

            try
            {
                SP_DEVICE_INTERFACE_DATA did = new SP_DEVICE_INTERFACE_DATA();
                did.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));
                uint idx = 0;
                while (SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, idx++, ref did))
                {
                    uint req;
                    SetupDiGetDeviceInterfaceDetail(set, ref did, IntPtr.Zero, 0, out req, IntPtr.Zero);
                    if (req == 0) continue;

                    IntPtr buf = Marshal.AllocHGlobal((int)req);
                    IntPtr diPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(Native.SP_DEVINFO_DATA)));
                    try
                    {
                        Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                        Marshal.WriteInt32(diPtr, Marshal.SizeOf(typeof(Native.SP_DEVINFO_DATA)));
                        uint req2;
                        if (!SetupDiGetDeviceInterfaceDetail(set, ref did, buf, req, out req2, diPtr)) continue;

                        string path = Marshal.PtrToStringUni(new IntPtr(buf.ToInt64() + 4));
                        if (string.IsNullOrEmpty(path)) continue;
                        // 只处理已知协议的富芮坤/Freqchip 2.4G 接收器
                        if (path.IndexOf("vid_a8a5", StringComparison.OrdinalIgnoreCase) < 0 ||
                            path.IndexOf("pid_2255", StringComparison.OrdinalIgnoreCase) < 0) continue;

                        Native.SP_DEVINFO_DATA di = (Native.SP_DEVINFO_DATA)Marshal.PtrToStructure(diPtr, typeof(Native.SP_DEVINFO_DATA));
                        Guid? container = Native.GetGuidProp(set, ref di, Native.ContainerIdFmtId, Native.ContainerIdPid);

                        Result r = QueryOne(path,
                            container.HasValue && container.Value != Guid.Empty ? container.Value.ToString() : null);
                        if (r != null) results.Add(r);
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buf);
                        Marshal.FreeHGlobal(diPtr);
                    }
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }
            return results;
        }

        static Result QueryOne(string path, string container)
        {
            using (SafeFileHandle h = CreateFileW(path, GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero))
            {
                if (h.IsInvalid) return null;

                ushort usagePage, usage, inLen, outLen;
                IntPtr pp;
                if (!HidD_GetPreparsedData(h, out pp)) return null;
                try
                {
                    IntPtr caps = Marshal.AllocHGlobal(256);
                    try
                    {
                        if (HidP_GetCaps(pp, caps) != 0x00110000) return null; // HIDP_STATUS_SUCCESS
                        usage = (ushort)Marshal.ReadInt16(caps, 0);
                        usagePage = (ushort)Marshal.ReadInt16(caps, 2);
                        inLen = (ushort)Marshal.ReadInt16(caps, 4);
                        outLen = (ushort)Marshal.ReadInt16(caps, 6);
                    }
                    finally { Marshal.FreeHGlobal(caps); }
                }
                finally { HidD_FreePreparsedData(pp); }

                if (usagePage != 0xFF01 || usage != 0x0010 || inLen < 65 || outLen < 65) return null;

                IntPtr ev = CreateEventW(IntPtr.Zero, true, false, null);
                try
                {
                    // 两种社区公开的查询帧都试：先本机已验证的 8 字节版，再 6 字节版
                    byte[][] variants = new byte[][]
                    {
                        new byte[] { 0x55, 0x30, 0xA5, 0x0B, 0x2E, 0x01, 0x01, 0x01 },
                        new byte[] { 0x55, 0x30, 0xA5, 0x2E, 0x2E }
                    };

                    // 每次尝试 1.2 秒窗口：鼠标休眠时首帧可能只负责唤醒，下一帧才会应答电量
                    foreach (byte[] cmd in variants)
                    {
                        byte[] q = new byte[outLen];
                        q[0] = 0x00; // Report ID
                        Array.Copy(cmd, 0, q, 1, cmd.Length);
                        for (int attempt = 0; attempt < 2; attempt++)
                        {
                            if (!WriteReport(h, ev, q)) return null;

                            DateTime deadline = DateTime.UtcNow.AddMilliseconds(1200);
                            while (DateTime.UtcNow < deadline)
                            {
                                int remain = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                                if (remain < 30) break;
                                // 只在整段窗口用尽后才取消；中途频繁 CancelIoEx 会让后续读取收不到应答
                                byte[] r = ReadReport(h, ev, inLen, remain);
                                if (r == null) break;
                                if (r.Length < 11) continue;
                                // Report ID 0 + 帧头 AA + 命令回显 30；AA FA / AA ED 等通知帧忽略
                                if (r[0] != 0x00 || r[1] != 0xAA || r[2] != 0x30) continue;
                                int pct = r[9];   // 去 ID 后 byte[8]
                                if (pct < 1 || pct > 100) continue; // 0 = 鼠标休眠 / 关机 / 超出范围
                                Result res = new Result();
                                res.Container = container;
                                res.Percent = pct;
                                res.Charging = r[10] != 0;          // 去 ID 后 byte[9]
                                return res;
                            }
                        }
                    }
                }
                finally
                {
                    CloseHandle(ev);
                }
                return null;
            }
        }

        static bool WriteReport(SafeFileHandle h, IntPtr ev, byte[] data)
        {
            OVERLAPPED ov = new OVERLAPPED();
            ov.hEvent = ev;
            ResetEvent(ev);
            uint written;
            bool ok = WriteFile(h, data, (uint)data.Length, out written, ref ov);
            if (!ok)
            {
                if (Marshal.GetLastWin32Error() != ERROR_IO_PENDING) return false;
                if (WaitForSingleObject(ev, 1000) != 0)
                {
                    OVERLAPPED c = ov;
                    CancelIoEx(h, ref c);
                    WaitForSingleObject(ev, 200); // 等取消真正完成，重叠结构才能出栈
                    return false;
                }
                ok = GetOverlappedResult(h, ref ov, out written, false);
            }
            return ok;
        }

        static byte[] ReadReport(SafeFileHandle h, IntPtr ev, int len, int timeoutMs)
        {
            byte[] buf = new byte[len];
            OVERLAPPED ov = new OVERLAPPED();
            ov.hEvent = ev;
            ResetEvent(ev);
            uint read;
            bool ok = ReadFile(h, buf, (uint)len, out read, ref ov);
            if (!ok && Marshal.GetLastWin32Error() != ERROR_IO_PENDING) return null;
            if (!ok)
            {
                if (WaitForSingleObject(ev, (uint)timeoutMs) != 0)
                {
                    OVERLAPPED c = ov;
                    CancelIoEx(h, ref c);
                    WaitForSingleObject(ev, 200); // 等取消完成，避免内核继续写已出栈的 OVERLAPPED
                    return null;
                }
                if (!GetOverlappedResult(h, ref ov, out read, false)) return null;
            }
            if (read == 0) return null;
            byte[] res = new byte[read];
            Array.Copy(buf, res, read);
            return res;
        }
    }

    // ------------------------------------------------------------------
    // 电量扫描
    // ------------------------------------------------------------------

    static class BatteryReader
    {
        sealed class Group
        {
            public string Key;
            public string Mac;
            public string Container;
            public bool? Charging;
            public readonly List<string> Classes = new List<string>();
            public readonly List<string> Names = new List<string>();
            public int? Battery;
            public bool BatteryFromDeviceLevel;
            public string Instance;
        }

        static readonly object _sigLock = new object();
        static string[] _batteryTargets = new string[0];
        static string _lastBatterySignature = "";

        public static string LastBatterySignature
        {
            get { lock (_sigLock) return _lastBatterySignature; }
        }

        // 每 15 秒左右只读这些节点的 DEVPKEY_Bluetooth_Battery，发现变化再触发完整扫描
        public static string ReadBatterySignature()
        {
            string[] targets;
            lock (_sigLock) targets = _batteryTargets;
            List<string> parts = new List<string>();
            foreach (string inst in targets)
            {
                int? v = Native.ReadBluetoothBattery(inst);
                parts.Add(inst + "=" + (v.HasValue ? v.Value.ToString() : "-"));
            }
            parts.Sort(StringComparer.OrdinalIgnoreCase);
            return string.Join("|", parts.ToArray());
        }

        static string BuildSignature(Dictionary<string, int> map)
        {
            List<string> parts = new List<string>();
            foreach (KeyValuePair<string, int> kv in map)
                parts.Add(kv.Key + "=" + kv.Value);
            parts.Sort(StringComparer.OrdinalIgnoreCase);
            return string.Join("|", parts.ToArray());
        }

        public static List<DeviceBattery> Scan()
        {
            Dictionary<string, Group> groups = new Dictionary<string, Group>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, int> batteryNodes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            IntPtr set = Native.SetupDiGetClassDevs(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                Native.DIGCF_PRESENT | Native.DIGCF_ALLCLASSES);
            if (set == IntPtr.Zero || set == new IntPtr(-1))
                throw new InvalidOperationException("无法枚举设备 (SetupDiGetClassDevs 失败)");

            try
            {
                Native.SP_DEVINFO_DATA did = new Native.SP_DEVINFO_DATA();
                did.cbSize = (uint)Marshal.SizeOf(typeof(Native.SP_DEVINFO_DATA));

                for (uint i = 0; Native.SetupDiEnumDeviceInfo(set, i, ref did); i++)
                {
                    string inst = Native.GetInstanceId(set, ref did);
                    if (string.IsNullOrEmpty(inst)) continue;
                    if (!IsCandidate(inst)) continue;

                    string cls = Native.GetRegString(set, ref did, Native.SPDRP_CLASS);
                    string friendly = Native.GetRegString(set, ref did, Native.SPDRP_FRIENDLYNAME);
                    if (string.IsNullOrEmpty(friendly))
                        friendly = Native.GetRegString(set, ref did, Native.SPDRP_DEVICEDESC);
                    string busDesc = Native.GetStringProp(set, ref did,
                        Native.BusReportedDescFmtId, Native.BusReportedDescPid);

                    int? battery = Native.GetIntProp(set, ref did,
                        Native.BluetoothBatteryFmtId, Native.BluetoothBatteryPid);
                    if (battery.HasValue && battery.Value > 0 && battery.Value <= 100)
                        batteryNodes[inst] = battery.Value;
                    if (battery.HasValue && (battery.Value <= 0 || battery.Value > 100))
                        battery = null; // 0 / 越界视为「未上报」

                    Guid? container = Native.GetGuidProp(set, ref did,
                        Native.ContainerIdFmtId, Native.ContainerIdPid);

                    // 同一个物理外设在系统里会挂多个设备节点（蓝牙主节点 + HID + 音频服务…），
                    // 优先用蓝牙地址归并，其次用容器 ID。
                    string mac;
                    string key;
                    if (TryExtractMac(inst, out mac))
                        key = "MAC:" + mac;
                    else if (container.HasValue && container.Value != Guid.Empty)
                        key = container.Value.ToString();
                    else
                        key = inst;

                    Group g;
                    if (!groups.TryGetValue(key, out g))
                    {
                        g = new Group();
                        g.Key = key;
                        g.Mac = mac;
                        groups[key] = g;
                    }
                    if (!string.IsNullOrEmpty(cls) && !g.Classes.Contains(cls)) g.Classes.Add(cls);
                    // 只有「设备级」节点的名字才可信，服务节点会给出 SerialPort / Avrcp 这类噪音名
                    if (!string.IsNullOrEmpty(friendly) && IsNameSource(inst) && !g.Names.Contains(friendly))
                        g.Names.Add(friendly);
                    // USB 设备固件上报的真实型号（如接收器的 "M8SE 2.4G"），优先于通用系统名
                    if (!string.IsNullOrEmpty(busDesc) && IsNameSource(inst) && !g.Names.Contains(busDesc))
                        g.Names.Add(busDesc);
                    if (g.Instance == null) g.Instance = inst;
                    if (container.HasValue && container.Value != Guid.Empty)
                        g.Container = container.Value.ToString();
                    if (battery.HasValue)
                    {
                        // 优先采用设备级节点（BTHLE\DEV_... 等）的电量，避免服务节点的缓存值覆盖真实读数
                        bool deviceLevel = IsNameSource(inst);
                        if (!g.Battery.HasValue ||
                            (deviceLevel && !g.BatteryFromDeviceLevel) ||
                            (deviceLevel == g.BatteryFromDeviceLevel && battery.Value > g.Battery.Value))
                        {
                            g.Battery = battery.Value;
                            g.BatteryFromDeviceLevel = deviceLevel;
                        }
                    }
                }
            }
            finally
            {
                Native.SetupDiDestroyDeviceInfoList(set);
            }

            // 2.4G 接收器的厂商电量协议（只针对已确认的富芮坤 A8A5:2255 方案）
            try
            {
                foreach (HidBattery.Result r in HidBattery.QueryAll())
                {
                    foreach (Group g in groups.Values)
                    {
                        if (g.Container == null || r.Container == null) continue;
                        if (!string.Equals(g.Container, r.Container, StringComparison.OrdinalIgnoreCase)) continue;
                        // 厂商协议读到的电量与充电标志优先于 Windows 通用电量属性；
                        // 即使 Windows 电量更高，也必须同步硬件充电标志，避免丢失充电状态。
                        g.Battery = r.Percent;
                        g.BatteryFromDeviceLevel = true;
                        g.Charging = r.Charging;
                    }
                }
            }
            catch { }

            List<DeviceBattery> result = new List<DeviceBattery>();
            foreach (Group g in groups.Values)
            {
                string kind = ClassifyKind(g);
                bool hasBattery = g.Battery.HasValue;

                // 只保留：能上报电量的设备，或键盘/鼠标/耳机这类真实外设
                if (!hasBattery && kind == "其他") continue;
                if (g.Names.Count == 0 && !hasBattery) continue;

                string name = PickName(g.Names);
                if (string.IsNullOrEmpty(name))
                {
                    if (kind == "键盘") name = "USB 键盘";
                    else if (kind == "鼠标") name = "USB 鼠标";
                    else if (kind == "键鼠") name = "2.4G 无线鼠标";
                    else name = kind;
                }

                DeviceBattery d = new DeviceBattery();
                d.Name = name;
                d.Kind = kind;
                d.Key = g.Key;
                d.Percent = g.Battery;
                d.ReportsPower = hasBattery;
                d.Charging = g.Charging;
                d.Detail = !string.IsNullOrEmpty(g.Mac)
                    ? "蓝牙 " + FormatMac(g.Mac)
                    : ExtractDetail(g.Instance);
                result.Add(d);
            }

            result.Sort(delegate(DeviceBattery a, DeviceBattery b)
            {
                int ka = KindOrder(a.Kind), kb = KindOrder(b.Kind);
                if (ka != kb) return ka.CompareTo(kb);
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            lock (_sigLock)
            {
                _batteryTargets = new List<string>(batteryNodes.Keys).ToArray();
                _lastBatterySignature = BuildSignature(batteryNodes);
            }

            return result;
        }

        static int KindOrder(string kind)
        {
            if (kind == "键盘") return 0;
            if (kind == "鼠标") return 1;
            if (kind == "键鼠") return 2;
            if (kind == "耳机") return 3;
            if (kind == "手柄") return 4;
            return 5;
        }

        // 只看真实外设的硬件节点，排除 ACPI / ROOT / 软件设备（笔记本自带触控板、PS/2 键盘等）
        static bool IsCandidate(string inst)
        {
            if (inst.StartsWith("ACPI\\", StringComparison.OrdinalIgnoreCase)) return false;
            if (inst.StartsWith("ROOT\\", StringComparison.OrdinalIgnoreCase)) return false;
            if (inst.StartsWith("SW\\", StringComparison.OrdinalIgnoreCase)) return false;
            if (inst.StartsWith("BTHENUM\\DEV_", StringComparison.OrdinalIgnoreCase)) return true;
            if (inst.StartsWith("BTHENUM\\{", StringComparison.OrdinalIgnoreCase)) return true;
            if (inst.StartsWith("BTHLE\\DEV_", StringComparison.OrdinalIgnoreCase)) return true;
            if (inst.StartsWith("BTHLEDEVICE\\", StringComparison.OrdinalIgnoreCase)) return true;
            if (inst.StartsWith("BTHHFENUM\\", StringComparison.OrdinalIgnoreCase)) return true;
            if (inst.StartsWith("HID\\VID_", StringComparison.OrdinalIgnoreCase)) return true;
            if (inst.StartsWith("HID\\{00001812", StringComparison.OrdinalIgnoreCase)) return true;
            if (inst.StartsWith("USB\\VID_", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static bool IsNameSource(string inst)
        {
            return inst.StartsWith("BTHENUM\\DEV_", StringComparison.OrdinalIgnoreCase)
                || inst.StartsWith("BTHLE\\DEV_", StringComparison.OrdinalIgnoreCase)
                || inst.StartsWith("USB\\VID_", StringComparison.OrdinalIgnoreCase)
                || inst.StartsWith("HID\\VID_", StringComparison.OrdinalIgnoreCase);
        }

        static bool TryExtractMac(string inst, out string mac)
        {
            mac = null;
            if (string.IsNullOrEmpty(inst)) return false;
            string[] tokens = inst.Split(new char[] { '\\', '_', '&' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string tok in tokens)
            {
                if (tok.Length != 12) continue;
                bool hex = true;
                foreach (char c in tok)
                {
                    if (!Uri.IsHexDigit(c)) { hex = false; break; }
                }
                if (hex) { mac = tok.ToUpperInvariant(); return true; }
            }
            return false;
        }

        public static List<string> Dump()
        {
            List<string> lines = new List<string>();
            IntPtr set = Native.SetupDiGetClassDevs(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                Native.DIGCF_PRESENT | Native.DIGCF_ALLCLASSES);
            if (set == IntPtr.Zero || set == new IntPtr(-1))
            {
                lines.Add("SetupDiGetClassDevs failed");
                return lines;
            }
            try
            {
                Native.SP_DEVINFO_DATA did = new Native.SP_DEVINFO_DATA();
                did.cbSize = (uint)Marshal.SizeOf(typeof(Native.SP_DEVINFO_DATA));
                for (uint i = 0; Native.SetupDiEnumDeviceInfo(set, i, ref did); i++)
                {
                    string inst = Native.GetInstanceId(set, ref did);
                    if (string.IsNullOrEmpty(inst)) continue;
                    string cls = Native.GetRegString(set, ref did, Native.SPDRP_CLASS);
                    string friendly = Native.GetRegString(set, ref did, Native.SPDRP_FRIENDLYNAME);
                    string desc = Native.GetRegString(set, ref did, Native.SPDRP_DEVICEDESC);
                    int? battery = Native.GetIntProp(set, ref did, Native.BluetoothBatteryFmtId, Native.BluetoothBatteryPid);
                    Guid? container = Native.GetGuidProp(set, ref did, Native.ContainerIdFmtId, Native.ContainerIdPid);
                    string mac;
                    TryExtractMac(inst, out mac);
                    lines.Add(string.Format(
                        "cand={0} class={1} battery={2} mac={3} container={4} nameSrc={5}\r\n    inst={6}\r\n    friendly={7} | desc={8}",
                        IsCandidate(inst),
                        cls ?? "-",
                        battery.HasValue ? battery.Value.ToString() : "-",
                        mac ?? "-",
                        container.HasValue ? container.Value.ToString() : "-",
                        IsNameSource(inst),
                        inst, friendly ?? "-", desc ?? "-"));
                }
            }
            finally
            {
                Native.SetupDiDestroyDeviceInfoList(set);
            }
            return lines;
        }

        static string ClassifyKind(Group g)
        {
            bool keyboard = false, mouse = false, audio = false, gamepad = false;
            foreach (string c in g.Classes)
            {
                if (string.Equals(c, "Keyboard", StringComparison.OrdinalIgnoreCase)) keyboard = true;
                else if (string.Equals(c, "Mouse", StringComparison.OrdinalIgnoreCase)) mouse = true;
                else if (string.Equals(c, "MEDIA", StringComparison.OrdinalIgnoreCase)) audio = true;
                else if (string.Equals(c, "AudioEndpoint", StringComparison.OrdinalIgnoreCase)) audio = true;
            }
            foreach (string n in g.Names)
            {
                if (n.IndexOf("键盘", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Keyboard", StringComparison.OrdinalIgnoreCase) >= 0) keyboard = true;
                if (n.IndexOf("鼠标", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Mouse", StringComparison.OrdinalIgnoreCase) >= 0) mouse = true;
                if (n.IndexOf("耳机", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Headphone", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Headset", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("AirPod", StringComparison.OrdinalIgnoreCase) >= 0) audio = true;
                if (n.IndexOf("手柄", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Gamepad", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Controller", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("DualSense", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("DualShock", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Xbox", StringComparison.OrdinalIgnoreCase) >= 0) gamepad = true;
            }
            if (keyboard && mouse) return "键鼠";
            if (keyboard) return "键盘";
            if (mouse) return "鼠标";
            if (audio) return "耳机";
            if (gamepad) return "手柄";
            return "其他";
        }

        static readonly string[] GenericWords = new string[]
        {
            "Microsoft", "蓝牙", "Bluetooth", "通用", "Generic", "枚举", "Enumerator",
            "RFCOMM", "服务", "Service", "设备信息", "Device Information", "属性",
            "Attribute", "HID", "符合", "Composite", "复合", "USB 输入设备",
            "USB Input Device", "音频", "Audio", "音量", "Hands-Free", "Avrcp",
            "A2DP", "GATT", "LE 通用", "外围设备", "Peripheral", "虚拟", "Virtual",
            "System", "系统", "Camera", "摄像头"
        };

        static bool IsGeneric(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            foreach (string w in GenericWords)
                if (name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        static string PickName(List<string> names)
        {
            string best = null;
            int bestScore = int.MaxValue;
            foreach (string n in names)
            {
                if (string.IsNullOrEmpty(n)) continue;
                int score = (IsGeneric(n) ? 1000 : 0) + Math.Min(n.Length, 200);
                if (score < bestScore) { bestScore = score; best = n; }
            }
            if (best != null && IsGeneric(best)) return null; // 全是通用名，交给 Kind 兜底
            return best;
        }

        static string ExtractDetail(string inst)
        {
            if (string.IsNullOrEmpty(inst)) return "";
            // BTHENUM\DEV_4142EFE46081\... -> 蓝牙地址
            int dev = inst.IndexOf("DEV_", StringComparison.OrdinalIgnoreCase);
            if (dev >= 0)
            {
                string tail = inst.Substring(dev + 4);
                int cut = tail.IndexOf('\\');
                if (cut > 0) tail = tail.Substring(0, cut);
                if (tail.Length >= 12)
                    return "蓝牙 " + FormatMac(tail.Substring(tail.Length - 12));
            }
            int vid = inst.IndexOf("VID_", StringComparison.OrdinalIgnoreCase);
            int pid = inst.IndexOf("PID_", StringComparison.OrdinalIgnoreCase);
            if (vid >= 0 && pid > vid)
            {
                string v = inst.Substring(vid + 4, 4);
                string p = inst.Substring(pid + 4, 4);
                return "USB " + v + ":" + p;
            }
            return "";
        }

        static string FormatMac(string hex)
        {
            if (hex.Length != 12) return hex;
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < 12; i += 2)
            {
                if (sb.Length > 0) sb.Append(':');
                sb.Append(hex.Substring(i, 2));
            }
            return sb.ToString().ToUpperInvariant();
        }
    }

    // ------------------------------------------------------------------
    // 用于把后台扫描结果切回 UI 线程
    // ------------------------------------------------------------------

    sealed class UiInvoker : Control
    {
        public event EventHandler DeviceChanged;

        public UiInvoker()
        {
            IntPtr h = this.Handle; // 强制创建句柄
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0219) // WM_DEVICECHANGE：设备插拔 / 配对变化
            {
                EventHandler h = DeviceChanged;
                if (h != null) h(this, EventArgs.Empty);
            }
            base.WndProc(ref m);
        }
    }

    // 轻量蓝牙电量变化监听：每 15 秒只读已发现节点的 DEVPKEY_Bluetooth_Battery（纯设备属性，不走 GATT），
    // 发现 Windows 收到了新的电量就触发一次完整刷新，避免要等 6 小时才发现掉到 5% 或正在充电。
    sealed class BatteryWatcher : IDisposable
    {
        readonly System.Threading.Timer _timer;
        readonly object _lock = new object();
        string _baseline;
        int _busy;
        public event EventHandler Changed;

        public BatteryWatcher()
        {
            _timer = new System.Threading.Timer(Tick, null, 15000, 15000);
        }

        public void SetBaseline(string signature)
        {
            if (signature == null) return;
            lock (_lock) _baseline = signature;
        }

        void Tick(object state)
        {
            if (Interlocked.Exchange(ref _busy, 1) != 0) return;
            try
            {
                string sig = BatteryReader.ReadBatterySignature();
                bool changed = false;
                lock (_lock)
                {
                    if (_baseline == null) _baseline = sig;
                    else if (sig != _baseline)
                    {
                        _baseline = sig;
                        changed = true;
                    }
                }
                if (changed)
                {
                    EventHandler h = Changed;
                    if (h != null) h(this, EventArgs.Empty);
                }
            }
            catch { }
            finally { Interlocked.Exchange(ref _busy, 0); }
        }

        public void Dispose()
        {
            _timer.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // 任务栏内嵌电量条：在系统托盘左侧贴一个不可激活的透明子窗口（Shell_TrayWnd 的子窗口），
    // 直接显示 图标 + 百分比，与系统托盘图标处在同一行。
    // 布局与交互参考 Igor-Chernykh/Wireless_Device-Battery-Monitor 的 widget.cpp。
    // ------------------------------------------------------------------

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

        IntPtr _hwnd = IntPtr.Zero, _taskbar = IntPtr.Zero, _notify = IntPtr.Zero;
        IntPtr _feeds = IntPtr.Zero, _comp = IntPtr.Zero, _rebar = IntPtr.Zero;
        bool _feedsChecked, _compChecked, _rebarChecked;
        IntPtr _inst;
        readonly System.Windows.Forms.Timer _timer;
        readonly System.Windows.Forms.Timer _tipTimer;
        readonly TipForm _tip;
        List<DeviceBattery> _devices = new List<DeviceBattery>();
        bool _enabled;
        bool _hover;
        bool _light;
        bool _dirty = true;
        int _dpi = 96;
        int _w, _h;
        int _lastLeft = -1, _lastW = -1, _lastH = -1;
        IntPtr _lastTaskbar = IntPtr.Zero;
        string _tipText = "外设电量";
        int _tick;
        FontFamily _iconFamily, _textFamily;
        Font _fontIcon, _fontBolt, _fontText;
        int _fontDpi = -1;

        public event EventHandler Click;
        public event EventHandler RightClick;

        public TaskbarWidget(bool enabled)
        {
            _enabled = enabled;
            _active = this;
            _inst = GetModuleHandleW(null);
            _light = ReadLightTheme();
            _dpi = DpiForTaskbar();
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
                if (_hover && _hwnd != IntPtr.Zero) ShowTip();
            };
            Ensure();
        }

        public void SetEnabled(bool enabled)
        {
            if (_enabled == enabled) return;
            _enabled = enabled;
            if (!enabled)
            {
                Destroy();
            }
            else
            {
                _dirty = true;
                Ensure();
            }
        }

        public void SetDevices(List<DeviceBattery> devices)
        {
            _devices = devices != null ? new List<DeviceBattery>(devices) : new List<DeviceBattery>();
            _tipText = BuildTipText();
            HideTip();
            // 鼠标仍悬停在电量条上时，数据刷新后自动重新显示最新提示，无需移动鼠标
            if (_hover && _hwnd != IntPtr.Zero)
            {
                _tipTimer.Stop();
                _tipTimer.Start();
            }
            _dirty = true;
            if (_hwnd != IntPtr.Zero)
            {
                Repaint();
                _dirty = false;
                UpdatePosition();
            }
        }

        public void Dispose()
        {
            _timer.Stop();
            _timer.Dispose();
            Destroy(); // 先停提示定时器并隐藏提示框，再释放 TipForm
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

            // 复用已缓存的窗口句柄，仅在 Explorer 重启或窗口失效时重新查找
            if (_taskbar == IntPtr.Zero || !IsWindow(_taskbar))
            {
                IntPtr tb = FindWindowW("Shell_TrayWnd", null);
                if (tb == IntPtr.Zero)
                {
                    if (_hwnd != IntPtr.Zero) Destroy();
                    return;
                }
                if (_hwnd != IntPtr.Zero) Destroy();
                _taskbar = tb;
                _notify = IntPtr.Zero;
                _feeds = IntPtr.Zero;
                _comp = IntPtr.Zero;
                _rebar = IntPtr.Zero;
                _feedsChecked = false;
                _compChecked = false;
                _rebarChecked = false;
                Create();
            }
            if (_taskbar == IntPtr.Zero) return;

            if (_notify == IntPtr.Zero || !IsWindow(_notify))
                _notify = FindWindowExW(_taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
            if (_notify == IntPtr.Zero)
            {
                if (_hwnd != IntPtr.Zero) Destroy();
                return;
            }

            if (_hwnd == IntPtr.Zero || !IsWindow(_hwnd)) Create();
            if (_hwnd == IntPtr.Zero) return;

            // 主题和 DPI 查询有注册表/系统调用开销，每 5 秒检查一次即可
            if (_tick == 1 || (_tick % 5) == 0)
            {
                bool light = ReadLightTheme();
                int dpi = DpiForTaskbar();
                if (light != _light || dpi != _dpi)
                {
                    _light = light;
                    _dpi = dpi;
                    _dirty = true;
                }
            }
            if (_dirty)
            {
                Repaint();
                _dirty = false;
            }
            UpdatePosition();
        }

        int DpiForTaskbar()
        {
            try
            {
                IntPtr tb = _taskbar != IntPtr.Zero ? _taskbar : FindWindowW("Shell_TrayWnd", null);
                if (tb != IntPtr.Zero)
                {
                    uint d = GetDpiForWindow(tb);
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

        void Create()
        {
            if (_taskbar == IntPtr.Zero) return;

            if (!_registered)
            {
                WNDCLASSEXW wc = new WNDCLASSEXW();
                wc.cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEXW));
                _wndProc = new WndProcDelegate(StaticWndProc);
                wc.lpfnWndProc = _wndProc;
                wc.hInstance = _inst;
                wc.hCursor = LoadCursorW(IntPtr.Zero, new IntPtr(32512)); // IDC_ARROW
                wc.lpszClassName = ClassName;
                if (RegisterClassExW(ref wc) == 0 && Marshal.GetLastWin32Error() != ERROR_CLASS_ALREADY_EXISTS)
                    return;
                _registered = true;
            }

            _hwnd = CreateWindowExW(WS_EX_LAYERED | WS_EX_NOACTIVATE, ClassName, "",
                WS_CHILD | WS_CLIPSIBLINGS | WS_VISIBLE, 0, 0, 1, 1, _taskbar, IntPtr.Zero, _inst, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) return;

            _lastLeft = -1; _lastW = -1; _lastH = -1; _lastTaskbar = IntPtr.Zero;
            _dirty = true;
        }

        void Destroy()
        {
            _tipTimer.Stop();
            HideTip();
            if (_hwnd != IntPtr.Zero)
            {
                IntPtr h = _hwnd;
                _hwnd = IntPtr.Zero;
                DestroyWindow(h);
            }
            _taskbar = IntPtr.Zero;
            _notify = IntPtr.Zero;
            _lastLeft = -1; _lastW = -1; _lastH = -1; _lastTaskbar = IntPtr.Zero;
            _hover = false;
        }

        void UpdatePosition()
        {
            if (_hwnd == IntPtr.Zero || _notify == IntPtr.Zero || _w <= 0 || _h <= 0) return;

            RECT tr, br;
            if (!GetWindowRect(_notify, out tr)) return;
            if (!GetWindowRect(_taskbar, out br)) return;

            bool rtl = (GetWindowLongW(_taskbar, GWL_EXSTYLE) & WS_EX_LAYOUTRTL) != 0;
            int edge = rtl ? tr.Right : tr.Left;

            // Windows 10 的「资讯和兴趣」紧挨托盘左侧；不存在时只查一次并缓存结果
            if (!rtl)
            {
                if (!_feedsChecked || (_feeds != IntPtr.Zero && !IsWindow(_feeds)))
                {
                    _feeds = FindWindowExW(_taskbar, IntPtr.Zero, "ShellFeedsTaskbarViewWindow", null);
                    _feedsChecked = true;
                }
                if (_feeds != IntPtr.Zero && IsWindowVisible(_feeds))
                {
                    RECT fr;
                    if (GetWindowRect(_feeds, out fr) && fr.Left < edge && fr.Right > fr.Left) edge = fr.Left;
                }
            }

            POINT p = new POINT();
            p.X = edge;
            p.Y = br.Top;
            ScreenToClient(_taskbar, ref p);

            float s = _dpi / 96f;
            int left = p.X - _w - (int)Math.Round(2f * s);

            // Windows 10：任务按钮在 ReBarWindow32 里，收窄它以免按钮滑到电量条下面
            if (!_compChecked || (_comp != IntPtr.Zero && !IsWindow(_comp)))
            {
                _comp = FindWindowExW(_taskbar, IntPtr.Zero, "Windows.UI.Composition.DesktopWindowContentBridge", null);
                _compChecked = true;
            }
            if (_comp == IntPtr.Zero)
            {
                if (!_rebarChecked || (_rebar != IntPtr.Zero && !IsWindow(_rebar)))
                {
                    _rebar = FindWindowExW(_taskbar, IntPtr.Zero, "ReBarWindow32", null);
                    _rebarChecked = true;
                }
                if (_rebar != IntPtr.Zero)
                {
                    RECT rr;
                    if (GetWindowRect(_rebar, out rr))
                    {
                        POINT tl = new POINT();
                        tl.X = rtl ? rr.Right : rr.Left;
                        tl.Y = rr.Top;
                        ScreenToClient(_taskbar, ref tl);
                        if (tl.X + (rr.Right - rr.Left) > left && left > tl.X)
                            SetWindowPos(_rebar, IntPtr.Zero, tl.X, tl.Y, left - tl.X, rr.Bottom - rr.Top, SWP_NOACTIVATE);
                    }
                }
            }

            bool covered = GetWindow(_hwnd, GW_HWNDPREV) != IntPtr.Zero;
            bool changed = left != _lastLeft || _w != _lastW || _h != _lastH || _taskbar != _lastTaskbar;
            if (covered || changed)
            {
                SetWindowPos(_hwnd, IntPtr.Zero, left, 0, _w, _h, SWP_NOACTIVATE | SWP_SHOWWINDOW);
                _lastLeft = left; _lastW = _w; _lastH = _h; _lastTaskbar = _taskbar;
            }
        }

        // ---- 窗口消息 ----

        static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp)
        {
            TaskbarWidget w = _active;
            if (w != null) return w.WndProc(hwnd, msg, wp, lp);
            return DefWindowProcW(hwnd, msg, wp, lp);
        }

        IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp)
        {
            if (msg == WM_MOUSEMOVE)
            {
                if (!_hover)
                {
                    _hover = true;
                    TRACKMOUSEEVENT tme = new TRACKMOUSEEVENT();
                    tme.cbSize = (uint)Marshal.SizeOf(typeof(TRACKMOUSEEVENT));
                    tme.dwFlags = TME_LEAVE;
                    tme.hwndTrack = hwnd;
                    TrackMouseEvent(ref tme);
                    Repaint();
                    _tipTimer.Stop();
                    _tipTimer.Start();
                }
                return IntPtr.Zero;
            }
            if (msg == WM_MOUSELEAVE)
            {
                _hover = false;
                _tipTimer.Stop();
                HideTip();
                Repaint();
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

        List<Piece> BuildPieces(float s)
        {
            Color fg = _light ? Color.FromArgb(28, 28, 28) : Color.FromArgb(245, 245, 245);
            Color good = _light ? Color.FromArgb(22, 138, 76) : Color.FromArgb(82, 198, 118);
            Color low = _light ? Color.FromArgb(196, 36, 48) : Color.FromArgb(255, 96, 96);
            Color charge = _light ? Color.FromArgb(0, 108, 205) : Color.FromArgb(96, 200, 255);
            Color sep = _light ? Color.FromArgb(0, 0, 0) : Color.FromArgb(255, 255, 255);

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
            if (_hwnd == IntPtr.Zero || !IsWindow(_hwnd)) return;
            RECT wr;
            if (!GetWindowRect(_hwnd, out wr)) return;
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
            if (_fontIcon != null) { _fontIcon.Dispose(); _fontIcon = null; }
            if (_fontBolt != null) { _fontBolt.Dispose(); _fontBolt = null; }
            if (_fontText != null) { _fontText.Dispose(); _fontText = null; }
            _fontDpi = -1;
        }

        void EnsureFonts(float s)
        {
            if (_iconFamily == null) _iconFamily = PickFamily("Segoe Fluent Icons", "Segoe MDL2 Assets");
            if (_textFamily == null) _textFamily = PickFamily("Segoe UI Semibold", "Segoe UI");
            int dpi = (int)Math.Round(s * 96f);
            if (_fontText != null && _fontDpi == dpi) return;
            DisposeFonts();
            _fontDpi = dpi;
            _fontIcon = new Font(_iconFamily, 16f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            _fontBolt = new Font(_iconFamily, 14f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            _fontText = new Font(_textFamily, 13.5f * s, FontStyle.Regular, GraphicsUnit.Pixel);
        }

        Font PieceFont(Piece p)
        {
            if (p.Glyph == null) return _fontText;
            return p.SizePx >= 15f ? _fontIcon : _fontBolt;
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

        void Repaint()
        {
            if (_hwnd == IntPtr.Zero || _taskbar == IntPtr.Zero) return;

            RECT bar;
            if (!GetClientRect(_taskbar, out bar)) return;
            int H = bar.Bottom - bar.Top;
            if (H <= 0) return;
            float s = _dpi / 96f;

            List<Piece> pieces = BuildPieces(s);
            EnsureFonts(s);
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
                    SizeF sz = mg.MeasureString(glyph ? p.Glyph : p.Text, PieceFont(p), 1000, sf);
                    p.Width = sz.Width;
                    p.Height = sz.Height;
                }
                float total = 16f * s;
                foreach (Piece p in pieces) total += p.GapBefore + p.Width + p.GapAfter;
                W = (int)Math.Ceiling(total);
            }
            if (W <= 0) return;

            using (Bitmap bmp = new Bitmap(W, H, PixelFormat.Format32bppPArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    // 几乎全透明（alpha=1）的底：整条区域都能接收鼠标，同时不遮住任务栏背景
                    g.Clear(Color.FromArgb(1, 0, 0, 0));

                    if (_hover)
                    {
                        RectangleF hr = new RectangleF(4f * s, 4f * s, W - 8f * s, H - 8f * s);
                        using (GraphicsPath path = RoundRect(hr, 4f * s))
                        using (SolidBrush br = new SolidBrush(_light ? Color.FromArgb(24, 0, 0, 0) : Color.FromArgb(28, 255, 255, 255)))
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
                                    g.DrawLine(pen, x + p.Width / 2f, (H - dh) / 2f, x + p.Width / 2f, (H + dh) / 2f);
                            }
                            else
                            {
                                bool glyph = p.Glyph != null;
                                using (SolidBrush br = new SolidBrush(Color.FromArgb(p.Alpha, p.Color)))
                                {
                                    float y = (H - p.Height) / 2f;
                                    g.DrawString(glyph ? p.Glyph : p.Text, PieceFont(p), br, x, y, sf);
                                }
                            }
                            x += p.Width + p.GapAfter;
                        }
                    }
                }
                PushBitmap(bmp, W, H);
            }
            _w = W;
            _h = H;
        }

        void PushBitmap(Bitmap bmp, int W, int H)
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
                        UpdateLayeredWindow(_hwnd, screen, IntPtr.Zero, ref size, mem, ref src, 0, ref bf, ULW_ALPHA);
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

            int x = anchor.Right - _tipW;
            if (x < wa.Left + 4) x = wa.Left + 4;
            if (x + _tipW > wa.Right - 4) x = wa.Right - 4 - _tipW;
            int y = anchor.Top - _tipH - (int)(6 * _scale);
            if (y < wa.Top + 4) y = wa.Top + 4;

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

    // 右键菜单的统一样式参数：白色圆角卡片、宽松行高、细分隔线、左侧图标/蓝色勾选。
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
            float s = DpiScale();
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

    // ------------------------------------------------------------------
    // 托盘图标 + 菜单
    // ------------------------------------------------------------------

    sealed class TrayContext : ApplicationContext
    {
        readonly Settings _settings;
        readonly NotifyIcon _tray;
        readonly System.Windows.Forms.Timer _timer;
        readonly UiInvoker _invoker;
        readonly PopupForm _popup;
        readonly ToolStripMenuItem _intervalMenu;
        readonly ToolStripMenuItem _autoStartItem;
        readonly ToolStripMenuItem _taskbarItem;
        readonly ContextMenuStrip _menu;
        readonly TaskbarWidget _widget;

        sealed class ChargeState
        {
            public int Percent;
            public DateTime LastIncrease;
            public int Rises;      // 连续小幅上升的次数
            public bool Inferred;
        }

        sealed class StabilityState
        {
            public int Stable;
            public int Pending;
            public int PendingCount;
            public DateTime PendingSince;
            public DateTime LastSeen;
        }

        const int ChargeHoldMinutes = 10;
        const int ChargeRiseWindowMinutes = 15; // 两次上升间隔太久就不算连续
        const int ChargeMinRises = 2;           // 至少连续两次上升才推断充电
        const int ChargeMaxStep = 2;            // 单次跳变超过 2% 视为读数抖动
        const int StableMaxStep = 2;            // 蓝牙读数单次变化超过 2% 视为可疑跳变
        const int StableConfirmScans = 2;       // 大跳变需连续两次相同读数才采纳
        const int StablePendingMinutes = 5;     // 待确认读数超过 5 分钟则重新计数
        const int StableExpireDays = 7;

        List<DeviceBattery> _devices = new List<DeviceBattery>();
        DateTime _lastScan = DateTime.MinValue;
        DateTime _lastCacheSave = DateTime.MinValue;
        string _lastError;
        bool _scanning;
        bool _refreshPending;
        readonly HashSet<string> _lowWarned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> _critWarned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, ChargeState> _charge = new Dictionary<string, ChargeState>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, StabilityState> _stable = new Dictionary<string, StabilityState>(StringComparer.OrdinalIgnoreCase);
        readonly bool _openOnStart;
        bool _opened;
        readonly DeviceCache _cache;
        readonly System.Windows.Forms.Timer _hotplugTimer;
        readonly System.Windows.Forms.Timer _menuGuard;
        readonly System.Windows.Forms.Timer _verifyTimer;
        readonly BatteryWatcher _watcher;
        readonly System.Windows.Forms.Timer _chargeTimer;
        bool _menuOwnsForeground;

        public TrayContext(bool openOnStart = false)
        {
            _openOnStart = openOnStart;
            _settings = Settings.Load();
            _cache = DeviceCache.Load();
            _invoker = new UiInvoker();
            Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;

            _hotplugTimer = new System.Windows.Forms.Timer();
            _hotplugTimer.Interval = 1500;
            _hotplugTimer.Tick += delegate { _hotplugTimer.Stop(); RefreshNow(); };
            _invoker.DeviceChanged += delegate
            {
                _hotplugTimer.Stop();
                _hotplugTimer.Start();
            };

            _popup = new PopupForm();
            _popup.RefreshRequested += delegate { RefreshNow(); };
            _popup.ExitRequested += delegate { ExitApp(); };

            DockerMenuRenderer renderer = new DockerMenuRenderer();

            ContextMenuStrip menu = new TrayMenu();
            _menu = menu;
            menu.Renderer = renderer;
            menu.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular);
            menu.BackColor = Color.White;
            menu.ForeColor = MenuStyle.TextColor;
            menu.ShowImageMargin = false;
            menu.ShowCheckMargin = false;
            menu.DropShadowEnabled = true;

            ToolStripMenuItem open = new ToolStripMenuItem("查看外设电量");
            open.Name = "battery";
            open.Click += delegate { ShowPopup(); };

            ToolStripMenuItem refresh = new ToolStripMenuItem("立即刷新");
            refresh.Name = "refresh";
            refresh.Click += delegate { RefreshNow(); };

            _intervalMenu = new ToolStripMenuItem("检查间隔");
            _intervalMenu.Name = "clock";
            TraySubMenu intervalDrop = new TraySubMenu();
            intervalDrop.OwnerItem = _intervalMenu;
            intervalDrop.Renderer = renderer;
            intervalDrop.Font = menu.Font;
            intervalDrop.BackColor = Color.White;
            intervalDrop.ForeColor = MenuStyle.TextColor;
            intervalDrop.ShowImageMargin = false;
            intervalDrop.ShowCheckMargin = false;
            intervalDrop.DropShadowEnabled = true;
            _intervalMenu.DropDown = intervalDrop;
            int[] options = new int[] { 1, 3, 6, 12, 24 };
            foreach (int h in options)
            {
                ToolStripMenuItem it = new ToolStripMenuItem(h + " 小时");
                it.Name = "check";
                it.Tag = h;
                it.Click += delegate(object s, EventArgs e)
                {
                    ToolStripMenuItem mi = (ToolStripMenuItem)s;
                    _settings.IntervalHours = (int)mi.Tag;
                    _settings.Save();
                    ApplyInterval();
                    RefreshNow();
                };
                _intervalMenu.DropDownItems.Add(it);
            }

            _autoStartItem = new ToolStripMenuItem("开机自启动");
            _autoStartItem.Name = "power";
            _autoStartItem.Click += delegate { ToggleAutoStart(); };

            _taskbarItem = new ToolStripMenuItem("在任务栏显示电量");
            _taskbarItem.Name = "taskbar";
            _taskbarItem.Click += delegate { ToggleTaskbarWidget(); };

            ToolStripMenuItem log = new ToolStripMenuItem("打开日志");
            log.Name = "doc";
            log.Click += delegate
            {
                try { Process.Start("notepad.exe", Settings.LogFile); } catch { }
            };

            ToolStripMenuItem exit = new ToolStripMenuItem("退出");
            exit.Name = "exit";
            exit.Click += delegate { ExitApp(); };

            menu.Items.Add(open);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(refresh);
            menu.Items.Add(_intervalMenu);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_taskbarItem);
            menu.Items.Add(_autoStartItem);
            menu.Items.Add(log);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(exit);
            menu.Opening += delegate { SyncMenuState(); };

            MenuStyle.LayoutMenu(menu, 200);
            MenuStyle.LayoutMenu(intervalDrop, 116);
            menu.Resize += delegate { MenuStyle.ApplyRoundedRegion(menu); };
            menu.Opened += delegate { MenuStyle.ApplyRoundedRegion(menu); };
            menu.Closed += delegate { Memory.Trim(); };
            intervalDrop.Resize += delegate { MenuStyle.ApplyRoundedRegion(intervalDrop); };
            intervalDrop.Opened += delegate { MenuStyle.ApplyRoundedRegion(intervalDrop); };

            _tray = new NotifyIcon();
            _tray.ContextMenuStrip = menu;
            _tray.Text = "外设电量：正在读取…";
            _tray.Icon = TrayIcon.Build(new List<DeviceBattery>());
            _tray.Visible = true;
            _tray.MouseClick += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) ShowPopup();
            };

            _widget = new TaskbarWidget(_settings.TaskbarWidget);
            _widget.Click += delegate
            {
                if (_menu.Visible) _menu.Close();
                ShowPopup();
            };
            _widget.RightClick += delegate
            {
                try
                {
                    if (_menu.Visible) _menu.Close();
                    _menu.Show(Cursor.Position);
                    // 尽量让菜单成为前台窗口，点击其他程序时由系统失活机制自动收起
                    Native.SetForegroundWindow(_menu.Handle);
                    _menuOwnsForeground = Native.GetForegroundWindow() == _menu.Handle;
                    _menuGuard.Stop();
                    _menuGuard.Start();
                }
                catch { }
            };

            // 兜底：即使菜单没拿到前台（被系统前台锁拦住），也确保点击别处能立即收起
            _menuGuard = new System.Windows.Forms.Timer();
            _menuGuard.Interval = 40;
            _menuGuard.Tick += delegate { CheckMenuGuard(); };

            _timer = new System.Windows.Forms.Timer();
            _timer.Tick += delegate { RefreshNow(); };
            ApplyInterval();

            _verifyTimer = new System.Windows.Forms.Timer();
            _verifyTimer.Interval = 15000;
            _verifyTimer.Tick += delegate
            {
                if (!HasPendingStability())
                {
                    _verifyTimer.Stop();
                    return;
                }
                if (!_scanning) RefreshNow();
            };

            _watcher = new BatteryWatcher();
            _watcher.Changed += delegate
            {
                try { _invoker.BeginInvoke((Action)delegate { RefreshNow(); }); }
                catch (ObjectDisposedException) { }
            };

            _chargeTimer = new System.Windows.Forms.Timer();
            _chargeTimer.Interval = 30000;
            _chargeTimer.Tick += delegate { ExpireInferredCharging(); };

            RefreshNow();
        }

        void CheckMenuGuard()
        {
            if (!_menu.Visible)
            {
                _menuGuard.Stop();
                return;
            }

            // 只有菜单确实拿到了前台，才按「前台是否仍是菜单」判断失活
            if (_menuOwnsForeground)
            {
                IntPtr fg = Native.GetForegroundWindow();
                if (fg != IntPtr.Zero && fg != _menu.Handle)
                {
                    // 菜单或子菜单本身仍在前台则继续等待；变成其他窗口就收起
                    Control fgCtl = Control.FromHandle(fg);
                    if (!(fgCtl is ToolStripDropDown))
                    {
                        _menu.Close();
                        _menuGuard.Stop();
                        return;
                    }
                }
            }

            // 点击任务栏空白等不会切换前台的情况：检测到鼠标按下且落点不在菜单/子菜单内就收起
            short lb = Native.GetAsyncKeyState(0x01);
            short rb = Native.GetAsyncKeyState(0x02);
            if ((lb & 0x8000) == 0 && (rb & 0x8000) == 0) return;

            Native.POINT p;
            if (!Native.GetCursorPos(out p)) return;
            IntPtr hit = Native.WindowFromPoint(p);
            IntPtr root = hit != IntPtr.Zero ? Native.GetAncestor(hit, 2) : IntPtr.Zero; // GA_ROOT
            Control hitCtl = root != IntPtr.Zero ? Control.FromHandle(root) : null;
            if (!(hitCtl is ToolStripDropDown))
            {
                _menu.Close();
                _menuGuard.Stop();
            }
        }

        void ApplyInterval()
        {
            long ms = (long)_settings.IntervalHours * 60L * 60L * 1000L;
            if (ms > int.MaxValue) ms = int.MaxValue;
            _timer.Interval = (int)ms;
            _timer.Stop();
            _timer.Start();
        }

        void SyncMenuState()
        {
            foreach (ToolStripItem it in _intervalMenu.DropDownItems)
            {
                ToolStripMenuItem mi = it as ToolStripMenuItem;
                if (mi != null) mi.Checked = ((int)mi.Tag) == _settings.IntervalHours;
            }
            _autoStartItem.Checked = AutoStart.IsEnabled();
            _taskbarItem.Checked = _settings.TaskbarWidget;
        }

        void ToggleTaskbarWidget()
        {
            _settings.TaskbarWidget = !_settings.TaskbarWidget;
            _settings.Save();
            _widget.SetEnabled(_settings.TaskbarWidget);
            SyncMenuState();
        }

        void ShowPopup()
        {
            _popup.SetData(_devices, _lastScan, _lastError);
            _popup.ShowNearTray();
        }

        void RefreshNow()
        {
            if (_scanning)
            {
                // 扫描期间到达的手动刷新/热插拔/监听请求不丢弃，当前扫描结束后补跑一次
                _refreshPending = true;
                return;
            }
            _scanning = true;

            ThreadPool.QueueUserWorkItem(delegate
            {
                List<DeviceBattery> list = null;
                string error = null;
                try
                {
                    list = BatteryReader.Scan();
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }

                try
                {
                    _invoker.BeginInvoke((Action)delegate
                    {
                        _scanning = false;
                        ApplyScan(list, error);
                        if (_refreshPending)
                        {
                            _refreshPending = false;
                            RefreshNow();
                        }
                    });
                }
                catch (ObjectDisposedException) { }
            });
        }

        void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            // 睡眠唤醒后立刻重新读一次，不用等下一个 6 小时
            if (e.Mode != PowerModes.Resume) return;
            try
            {
                _invoker.BeginInvoke((Action)delegate { RefreshNow(); });
            }
            catch (ObjectDisposedException) { }
        }

        void ApplyScan(List<DeviceBattery> list, string error)
        {
            if (list != null)
            {
                DateTime now = DateTime.Now;
                ApplyStabilityFilter(list, now);
                if (_cache.Update(list, now) || (now - _lastCacheSave).TotalMinutes >= 5)
                {
                    _cache.Save();
                    _lastCacheSave = now;
                }

                List<DeviceBattery> all = new List<DeviceBattery>(list);
                all.AddRange(_cache.Offline(list, now));
                ApplyChargingInference(all, now);
                _devices = all;

                _lastScan = now;
                _lastError = null;
                _watcher.SetBaseline(BatteryReader.LastBatterySignature);
                if (HasInferredCharging())
                {
                    if (!_chargeTimer.Enabled) _chargeTimer.Start();
                }
                else
                {
                    _chargeTimer.Stop();
                }
                if (HasPendingStability())
                {
                    if (!_verifyTimer.Enabled) _verifyTimer.Start();
                }
                else
                {
                    _verifyTimer.Stop();
                }
            }
            else
            {
                _lastError = error ?? "读取失败";
            }

            RefreshViews();

            NotifyLowBattery();
            WriteLog();
            Memory.Trim();

            if (_openOnStart && !_opened)
            {
                _opened = true;
                ShowPopup();
            }
        }

        // 蓝牙电量经常在连接/缓存切换时短时跳变（例如 75% ↔ 84%）：
        // 小幅变化（≤2%）立即采纳；大幅跳变需连续两次读到相同值才更新显示。
        void ApplyStabilityFilter(List<DeviceBattery> live, DateTime now)
        {
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DeviceBattery d in live)
            {
                if (d.Offline || !d.Percent.HasValue) continue;
                if (string.IsNullOrEmpty(d.Detail) ||
                    !d.Detail.StartsWith("蓝牙", StringComparison.OrdinalIgnoreCase)) continue;
                string key = DeviceCache.CacheKey(d);
                if (string.IsNullOrEmpty(key)) continue;
                seen.Add(key);

                int pct = d.Percent.Value;
                StabilityState st;
                if (!_stable.TryGetValue(key, out st))
                {
                    st = new StabilityState();
                    int cached;
                    if (_cache.TryGetPercent(key, out cached) && Math.Abs(cached - pct) > StableMaxStep)
                    {
                        // 复用上次稳定值作为基线，避免启动时刚好读到抖动值就锁住
                        st.Stable = cached;
                        st.Pending = pct;
                        st.PendingCount = 1;
                        st.PendingSince = now;
                        d.Percent = cached;
                    }
                    else
                    {
                        st.Stable = pct;
                    }
                    st.LastSeen = now;
                    _stable[key] = st;
                    continue;
                }

                st.LastSeen = now;
                if (pct == st.Stable)
                {
                    st.PendingCount = 0;
                    st.Pending = 0;
                    st.PendingSince = DateTime.MinValue;
                    continue;
                }
                if (Math.Abs(pct - st.Stable) <= StableMaxStep)
                {
                    st.Stable = pct;
                    st.PendingCount = 0;
                    st.Pending = 0;
                    st.PendingSince = DateTime.MinValue;
                    continue;
                }

                if (st.PendingCount > 0 && st.Pending == pct &&
                    (now - st.PendingSince).TotalMinutes <= StablePendingMinutes)
                {
                    st.PendingCount++;
                }
                else
                {
                    st.Pending = pct;
                    st.PendingCount = 1;
                    st.PendingSince = now;
                }

                if (st.PendingCount >= StableConfirmScans)
                {
                    AppendLog(d.Name + " 电量确认变化（" + st.Stable + "% → " + pct + "%）");
                    st.Stable = pct;
                    st.PendingCount = 0;
                    st.Pending = 0;
                    st.PendingSince = DateTime.MinValue;
                }
                else
                {
                    d.Percent = st.Stable;
                }
            }

            List<string> expired = new List<string>();
            foreach (KeyValuePair<string, StabilityState> kv in _stable)
            {
                // 本次扫描未出现的设备（离线/休眠）清除待确认状态，避免验证定时器空转
                if (!seen.Contains(kv.Key))
                {
                    kv.Value.PendingCount = 0;
                    kv.Value.Pending = 0;
                    kv.Value.PendingSince = DateTime.MinValue;
                }
                if ((now - kv.Value.LastSeen).TotalDays > StableExpireDays) expired.Add(kv.Key);
            }
            foreach (string k in expired) _stable.Remove(k);
        }

        bool HasPendingStability()
        {
            foreach (StabilityState st in _stable.Values)
                if (st.PendingCount > 0) return true;
            return false;
        }

        void RefreshViews()
        {
            Icon old = _tray.Icon;
            _tray.Icon = TrayIcon.Build(_devices);
            if (old != null && !ReferenceEquals(old, _tray.Icon)) old.Dispose();
            _tray.Text = BuildTooltip();
            _widget.SetDevices(_devices);
            if (_popup.Visible) _popup.SetData(_devices, _lastScan, _lastError);
        }

        static string ChargeKey(DeviceBattery d)
        {
            return DeviceCache.CacheKey(d);
        }

        // 蓝牙 HOGP 设备通常只上报电量、不上报充电标志；连续观察到电量上升即推断为正在充电，
        // 电量下降立即取消，长时间不再上升（例如已充满或已拔线）也自动取消。
        // 2.4G 鼠标这类能通过硬件协议直接读到充电标志的设备不经过这里。
        void ApplyChargingInference(List<DeviceBattery> all, DateTime now)
        {
            HashSet<string> live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DeviceBattery d in all)
            {
                if (d.Offline || !d.Percent.HasValue) continue;
                if (d.Charging.HasValue) continue;
                string key = ChargeKey(d);
                live.Add(key);

                ChargeState st;
                if (!_charge.TryGetValue(key, out st))
                {
                    st = new ChargeState();
                    st.Percent = d.Percent.Value;
                    _charge[key] = st;
                    d.Charging = false;
                    continue;
                }
                if (d.Percent.Value > st.Percent)
                {
                    int delta = d.Percent.Value - st.Percent;
                    if (delta > ChargeMaxStep)
                    {
                        // 蓝牙电量经常出现缓存/重连造成的整段跳变（例如 76% → 85%），
                        // 这种跳变不能当成充电，只把它当作新的基线。
                        if (st.Inferred)
                            AppendLog(d.Name + " 电量跳变（" + st.Percent + "% → " + d.Percent.Value + "%），取消充电状态");
                        st.Rises = 0;
                        st.Inferred = false;
                        st.LastIncrease = DateTime.MinValue;
                    }
                    else
                    {
                        // 两次上升间隔太久（例如隔了几个小时才 +1%）不算连续充电
                        if (st.Rises > 0 && (now - st.LastIncrease).TotalMinutes > ChargeRiseWindowMinutes)
                            st.Rises = 0;
                        st.Rises++;
                        st.LastIncrease = now;
                        if (st.Rises >= ChargeMinRises && !st.Inferred)
                        {
                            st.Inferred = true;
                            AppendLog(d.Name + " 电量连续上升（" + st.Percent + "% → " + d.Percent.Value + "%），推断为充电中");
                        }
                    }
                }
                else if (d.Percent.Value < st.Percent)
                {
                    if (st.Inferred)
                        AppendLog(d.Name + " 电量下降（" + st.Percent + "% → " + d.Percent.Value + "%），取消充电状态");
                    st.Inferred = false;
                    st.Rises = 0;
                    st.LastIncrease = DateTime.MinValue;
                }
                st.Percent = d.Percent.Value;
                if (st.Inferred && (now - st.LastIncrease).TotalMinutes > ChargeHoldMinutes)
                {
                    st.Inferred = false;
                    st.Rises = 0;
                }
                d.Charging = st.Inferred;
            }

            // 断开/休眠的设备不保留推断状态，重新连接后从新基线开始
            List<string> stale = new List<string>();
            foreach (string key in _charge.Keys)
                if (!live.Contains(key)) stale.Add(key);
            foreach (string key in stale) _charge.Remove(key);
        }

        bool HasInferredCharging()
        {
            foreach (ChargeState st in _charge.Values)
                if (st.Inferred) return true;
            return false;
        }

        void ExpireInferredCharging()
        {
            if (!HasInferredCharging())
            {
                _chargeTimer.Stop();
                return;
            }

            DateTime now = DateTime.Now;
            bool changed = false;
            foreach (ChargeState st in _charge.Values)
            {
                if (st.Inferred && (now - st.LastIncrease).TotalMinutes > ChargeHoldMinutes)
                {
                    st.Inferred = false;
                    changed = true;
                }
            }
            if (changed)
            {
                foreach (DeviceBattery d in _devices)
                {
                    if (d.Offline || !d.Percent.HasValue) continue;
                    ChargeState st;
                    if (_charge.TryGetValue(ChargeKey(d), out st) && d.Charging == true && !st.Inferred)
                        d.Charging = false;
                }
                RefreshViews();
            }
            if (!HasInferredCharging()) _chargeTimer.Stop();
        }

        void AppendLog(string message)
        {
            try
            {
                Settings.RotateLog();
                File.AppendAllText(Settings.LogFile,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + message + "\r\n",
                    Encoding.UTF8);
            }
            catch { }
        }

        string BuildTooltip()
        {
            if (_lastError != null) return "外设电量：读取失败";
            if (_devices.Count == 0) return "外设电量：未发现外设";

            List<string> parts = new List<string>();
            foreach (DeviceBattery d in _devices)
            {
                if (d.Offline || !d.Percent.HasValue) continue;
                parts.Add(d.Name + " " + d.Percent.Value + "%" + (d.Charging == true ? "(充电)" : ""));
            }
            if (parts.Count == 0) return "外设电量：设备未上报电量";

            string text = string.Join(" · ", parts.ToArray());
            if (text.Length > 63) text = text.Substring(0, 60) + "…";
            return text;
        }

        void NotifyLowBattery()
        {
            foreach (DeviceBattery d in _devices)
            {
                if (d.Offline || !d.Percent.HasValue) continue;
                int p = d.Percent.Value;
                string key = ChargeKey(d) + "|" + d.Name;

                if (p > 20)
                {
                    _lowWarned.Remove(key);
                    _critWarned.Remove(key);
                    continue;
                }
                if (p > 10)
                {
                    // 回到 10% 以上（例如已经插电充到 15%），下次再跌破 10% 时重新提醒
                    _critWarned.Remove(key);
                }

                if (p <= 10)
                {
                    if (_critWarned.Add(key))
                    {
                        _lowWarned.Add(key); // 极低电量提醒已经覆盖普通低电量提醒
                        string msg = d.Name + " 仅剩 " + p + "%，请立即充电！";
                        _tray.ShowBalloonTip(8000, "电量极低", msg, ToolTipIcon.Warning);
                        AppendLog("电量提醒: " + msg);
                    }
                }
                else if (p <= 20)
                {
                    if (_lowWarned.Add(key))
                    {
                        string msg = d.Name + " 剩余 " + p + "%，记得充电。";
                        _tray.ShowBalloonTip(6000, "电量偏低", msg, ToolTipIcon.Info);
                        AppendLog("电量提醒: " + msg);
                    }
                }
            }
        }

        void WriteLog()
        {
            try
            {
                Settings.RotateLog();

                StringBuilder sb = new StringBuilder();
                sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append("  扫描结果: ");
                if (_lastError != null)
                {
                    sb.Append("失败 - ").Append(_lastError);
                }
                else if (_devices.Count == 0)
                {
                    sb.Append("未发现外设");
                }
                else
                {
                    for (int i = 0; i < _devices.Count; i++)
                    {
                        if (i > 0) sb.Append(" | ");
                        DeviceBattery d = _devices[i];
                        sb.Append(d.Name).Append(' ').Append(d.Kind).Append(' ')
                          .Append(d.Percent.HasValue ? d.Percent.Value + "%" : "未上报");
                        if (d.Charging == true) sb.Append("(充电)");
                        if (d.Offline) sb.Append("(离线)");
                    }
                }
                sb.AppendLine();
                File.AppendAllText(Settings.LogFile, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        void ToggleAutoStart()
        {
            AutoStart.SetEnabled(!AutoStart.IsEnabled());
            SyncMenuState();
        }

        void ExitApp()
        {
            try { Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
            _timer.Stop();
            _timer.Dispose();
            _hotplugTimer.Stop();
            _hotplugTimer.Dispose();
            _menuGuard.Stop();
            _menuGuard.Dispose();
            _verifyTimer.Stop();
            _verifyTimer.Dispose();
            _chargeTimer.Stop();
            _chargeTimer.Dispose();
            try { _watcher.Dispose(); } catch { }
            try { if (_menu.Visible) _menu.Close(); _menu.Dispose(); } catch { }
            _widget.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _popup.Dispose();
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_tray != null) _tray.Dispose();
                if (_invoker != null) _invoker.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ------------------------------------------------------------------
    // 内存回收
    // ------------------------------------------------------------------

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

    // ------------------------------------------------------------------
    // 弹出面板
    // ------------------------------------------------------------------

    // 仿 Docker Desktop 风格的圆角按钮：支持填充色、悬停色、边框与按下态。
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
