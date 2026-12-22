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
            public DateTime RiseStart;  // 本轮连续上升的起点时间
            public int Rises;           // 连续小幅上升的次数
            public bool Inferred;
            public DateTime NoisyUntil; // 该时间之前不推断充电（近期出现大幅波动）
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
        const int ChargeMinRises = 4;           // 至少连续四次上升才推断充电
        const int ChargeMinRiseSpanMinutes = 2; // 连续上升至少跨越 2 分钟，排除短时快速跳变
        const int ChargeMaxStep = 2;            // 单次跳变超过 2% 视为读数抖动
        const int ChargeNoisyMinutes = 30;      // 出现大幅波动后暂停充电推断的时长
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
            menu.Opening += delegate
            {
                SyncMenuState();
                RelayoutMenuForCursor(menu, 200);
            };

            MenuStyle.LayoutMenu(menu, 200);
            MenuStyle.LayoutMenu(intervalDrop, 116);
            menu.Resize += delegate { MenuStyle.ApplyRoundedRegion(menu); };
            menu.Opened += delegate { MenuStyle.ApplyRoundedRegion(menu); };
            menu.Closed += delegate { Memory.Trim(); };
            intervalDrop.Opening += delegate { RelayoutMenuForCursor(intervalDrop, 116); };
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

        // 多显示器缩放比例不同时，菜单在鼠标所在显示器弹出前按该显示器 DPI 重新布局
        void RelayoutMenuForCursor(ToolStripDropDown menu, int minLogicalWidth)
        {
            float s = MenuStyle.DpiScaleAt(Cursor.Position);
            object tag = menu.Tag;
            if (tag is float && Math.Abs((float)tag - s) <= 0.01f) return;
            MenuStyle.LayoutMenu(menu, minLogicalWidth, s);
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

        // 蓝牙 HOGP 设备通常只上报电量、不上报充电标志；连续观察到四次小幅上升才推断为正在充电，
        // 近期出现超过 2% 的大幅波动（如 84% → 73%）时暂停推断 30 分钟，避免把 BLE 读数抖动当成充电；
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
                bool wasNoisy = now < st.NoisyUntil;
                if (d.Percent.Value > st.Percent)
                {
                    int delta = d.Percent.Value - st.Percent;
                    if (delta > ChargeMaxStep)
                    {
                        // 蓝牙电量经常出现缓存/重连造成的整段跳变（例如 76% → 85%），
                        // 这种跳变不能当成充电，并把该设备视为近期读数不稳定。
                        if (st.Inferred)
                            AppendLog(d.Name + " 电量跳变（" + st.Percent + "% → " + d.Percent.Value + "%），取消充电状态");
                        else if (!wasNoisy)
                            AppendLog(d.Name + " 电量大幅波动（" + st.Percent + "% → " + d.Percent.Value + "%），" + ChargeNoisyMinutes + " 分钟内不推断充电");
                        st.NoisyUntil = now.AddMinutes(ChargeNoisyMinutes);
                        st.Rises = 0;
                        st.Inferred = false;
                        st.LastIncrease = DateTime.MinValue;
                        st.RiseStart = DateTime.MinValue;
                    }
                    else if (!wasNoisy)
                    {
                        // 两次上升间隔太久（例如隔了几个小时才 +1%）不算连续充电
                        if (st.Rises > 0 && (now - st.LastIncrease).TotalMinutes > ChargeRiseWindowMinutes)
                        {
                            st.Rises = 0;
                            st.RiseStart = DateTime.MinValue;
                        }
                        if (st.Rises == 0) st.RiseStart = now;
                        st.Rises++;
                        st.LastIncrease = now;
                        if (st.Rises >= ChargeMinRises && !st.Inferred &&
                            (now - st.RiseStart).TotalMinutes >= ChargeMinRiseSpanMinutes)
                        {
                            st.Inferred = true;
                            AppendLog(d.Name + " 电量连续上升（" + st.Percent + "% → " + d.Percent.Value + "%），推断为充电中");
                        }
                    }
                    else
                    {
                        st.Rises = 0;
                        st.LastIncrease = DateTime.MinValue;
                        st.RiseStart = DateTime.MinValue;
                    }
                }
                else if (d.Percent.Value < st.Percent)
                {
                    int drop = st.Percent - d.Percent.Value;
                    if (st.Inferred)
                        AppendLog(d.Name + " 电量下降（" + st.Percent + "% → " + d.Percent.Value + "%），取消充电状态");
                    if (drop > ChargeMaxStep)
                    {
                        if (!wasNoisy && !st.Inferred)
                            AppendLog(d.Name + " 电量大幅波动（" + st.Percent + "% → " + d.Percent.Value + "%），" + ChargeNoisyMinutes + " 分钟内不推断充电");
                        st.NoisyUntil = now.AddMinutes(ChargeNoisyMinutes);
                    }
                    st.Inferred = false;
                    st.Rises = 0;
                    st.LastIncrease = DateTime.MinValue;
                    st.RiseStart = DateTime.MinValue;
                }
                st.Percent = d.Percent.Value;
                if (st.Inferred && (now - st.LastIncrease).TotalMinutes > ChargeHoldMinutes)
                {
                    st.Inferred = false;
                    st.Rises = 0;
                    st.RiseStart = DateTime.MinValue;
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
                    st.Rises = 0;
                    st.LastIncrease = DateTime.MinValue;
                    st.RiseStart = DateTime.MinValue;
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
}
