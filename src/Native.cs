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
}
