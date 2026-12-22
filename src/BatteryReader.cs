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
}
