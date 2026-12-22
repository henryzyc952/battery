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
}
