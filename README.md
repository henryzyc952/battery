# BatteryTray — 任务栏外设电量插件

Windows 任务栏托盘小工具：在任务栏托盘左侧内联显示键盘、耳机、鼠标/手柄的图标与绿色电量百分比
（如 `鼠标 91% | 键盘 31% | 耳机 20%`），同时保留托盘图标与电量面板。
单文件 exe（约 64 KB），只依赖系统自带的 .NET Framework 4.x，无需安装运行时或 SDK。

## 功能

- **任务栏内联电量条**（可关闭）：贴在系统托盘左侧的透明无激活子窗口，逐像素 alpha 绘制，
  设备间用细竖线分隔；>20% 绿色、≤20% 红色、离线/未知灰显；充电中百分比变蓝并显示醒目的闪电图标。
  悬停高亮并显示各设备名称与电量提示，左键打开面板、右键弹出菜单；
  任务栏/Microsoft Explorer 重启、DPI 或深浅主题切换后自动重建与重排。
- **托盘显示**：图标按所有在线设备里的最低电量绘制电池，颜色分档（≤20% 红、≤50% 橙、其余绿）；
  鼠标悬停提示各设备电量；≤20% 弹一次「电量偏低」，≤10% 再弹一次「电量极低」气泡提醒。
- **左键面板**：显示每台设备的名称、类型、电量条、连接信息（蓝牙地址或 USB VID:PID）。
  面板底部有「立即刷新」「退出」；按 Esc 或点别处自动收起。
- **右键菜单**：查看外设电量、立即刷新、检查间隔（1/3/6/12/24 小时，默认 **6 小时**）、
  在任务栏显示电量、开机自启动（写入 `HKCU\...\Run`，默认关闭）、打开日志、退出。
- **自动刷新时机**：定时器到期、手动刷新、设备插拔/配对变化（`WM_DEVICECHANGE`，1.5 秒防抖）、
  睡眠唤醒（`PowerModeChanged.Resume`），以及轻量蓝牙电量监听：每 15 秒只读已发现节点的
  `DEVPKEY_Bluetooth_Battery` 属性（不走 GATT），Windows 收到新电量后立即触发完整刷新，
  不用等 6 小时才发现电量掉到低位或正在充电。
- **离线保留**：读不到电量的设备不清空，保留最后电量并灰显，
  详情显示「离线 · MM-dd HH:mm」；记录保留 7 天（`state.tsv`）。
- **低占用**：单实例互斥；每次扫描在后台线程，扫描完调用 `EmptyWorkingSet` 回收工作集。
  本机实测常驻：工作集约 **15 MB**、私有内存约 **30 MB**（含任务栏电量条的 GDI+ 分层窗口）。

## 支持的数据来源

1. **蓝牙设备**（键盘、耳机等）
   - 读取 Windows 设备属性 `DEVPKEY_Bluetooth_Battery`（`{104EA319-6EE2-4701-BD47-8DDBF425BBE5}` pid=2）。
   - 按蓝牙 MAC 归并同一外设的多个节点，没有 MAC 时按 `ContainerId` 归并。
   - 本机实测：`MpandaKeyboard` 键盘、`AirPod Max` 耳机（Hands-Free AG 节点的 PnP 属性）。
2. **狼途 2.4G 鼠标接收器**（富芮坤 / Freqchip 方案，`VID_A8A5:PID_2255`）
   - 控制集合 `FF01:0010`（Usage Page `0xFF01`，Usage `0x10`，In/Out 各 65 字节）。
   - 只读查询帧（Report ID 0 + 8 字节）：`55 30 A5 0B 2E 01 01 01`；
     应答：`AA 30 A5 0B 0A 01 01 01 <电量> <充电标志>`。
   - 兼容另一种社区公开的 6 字节查询帧 `55 30 A5 2E 2E`，以及 150~300 ms 的慢应答和休眠唤醒。
   - 本机实测该鼠标电量约 95% 时读取成功（约 150 ms 返回）；读不到时静默忽略，不影响其他设备。
   - 名称优先取 Windows 设备属性 `DEVPKEY_Device_BusReportedDeviceDesc`（固件上报型号，
     本机为 `M8SE 2.4G`），不再显示通用的「2.4G 键鼠接收器」。
   - 注意：`A8A5:2255` 被多个品牌共用，不同型号协议可能不同；这里只发送只读查询，不写配置。

### 不支持 / 限制

- 只上报「未上报」的 USB 键盘/鼠标（如部分复合接收器）不会显示电量。
- 不解析 BLE GATT Battery Service（0x180F）、罗技 HID++ 等专用协议；仅厂商协议设备可直接读取充电标志。
  蓝牙设备（如 BLE 键盘）只上报电量时，通过连续观察到的电量上升推断「充电中」（面板/任务栏变蓝 + 闪电），
  电量下降或约 10 分钟不再上升后自动取消，可能与真实插拔状态有几秒到几分钟偏差。
- 离线电量是最后一次在线读数，不代表当前真实电量。

## 使用

先编译（见下方「编译」），再运行：

```powershell
# 直接运行（出现在任务栏托盘）
.\dist\BatteryTray.exe

# 启动并立刻弹出面板（调试/首次查看）
.\dist\BatteryTray.exe --show

# 生成设备原始属性排查文件
.\dist\BatteryTray.exe --dump
```

开机自启动请在托盘右键菜单勾选「开机自启动」。

## 数据文件

| 文件 | 位置 | 说明 |
| --- | --- | --- |
| 日志 | `%APPDATA%\BatteryTray\battery.log` | 每次扫描一行，超过 200 KB 自动重建 |
| 离线缓存 | `%APPDATA%\BatteryTray\state.tsv` | `键 \t 名称 \t 类型 \t 电量 \t 时间戳`，7 天过期 |
| 配置 | `%APPDATA%\BatteryTray\settings.ini` | `IntervalHours=6`、`TaskbarWidget=1` |
| 设备转储 | `%APPDATA%\BatteryTray\dump.txt` | 仅 `--dump` 生成 |

## 编译

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

- 使用 `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`（.NET Framework 自带）。
- 源码为 C# 5 语法：不要使用 `$""`、`?.`、`nameof`、表达式体成员。
- 产物：`dist\BatteryTray.exe`。

## 参考项目

- [Igor-Chernykh/Wireless_Device-Battery-Monitor](https://github.com/Igor-Chernykh/Wireless_Device-Battery-Monitor)：
  多品牌外设电量读取思路；其中富芮坤/同芯片 2.4G 接收器的查询帧与应答解析、离线保留上次电量、
  设备热插拔后刷新，以及任务栏内联 widget 的布局/定位/分层窗口方案被参考/采纳。
- [WXH666-bit/DeskPerch — docs/LANGTU-M8.md](https://github.com/WXH666-bit/DeskPerch/blob/main/docs/LANGTU-M8.md)：
  狼途 M8 网页驱动的 `FF01:0010` 电量查询命令与应答偏移。
- [late-autumn-gif/mousedock](https://github.com/late-autumn-gif/mousedock/blob/main/docs/SUPPORTED-DEVICES.md)：
  同接收器方案的 6 字节查询帧参考。

> 说明：本项目为独立源码仓库，地址：<https://github.com/henryzyc952/battery>。
