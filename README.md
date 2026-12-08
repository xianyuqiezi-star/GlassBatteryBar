<div align="center">

<img src="Assets/logo.svg" alt="GlassBatteryBar logo" width="92" />

# GlassBatteryBar

**Apple Liquid Glass 液态玻璃风格 · Windows 无线键鼠实时电量悬浮胶囊**

[![Version](https://img.shields.io/badge/version-1.2.0-38BDF8?style=flat-square&labelColor=0F172A)](https://github.com/xianyuqiezi-star/GlassBatteryBar/releases)
[![Download EXE](https://img.shields.io/badge/下载正式版-GlassBatteryBar.exe-22C55E?style=flat-square&labelColor=0F172A)](https://github.com/xianyuqiezi-star/GlassBatteryBar/releases/latest)
[![.NET 10 WPF](https://img.shields.io/badge/.NET-10.0%20WPF-512BD4?style=flat-square&logo=dotnet&logoColor=white&labelColor=0F172A)](#源码编译)
[![支持系统](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20x64-0EA5E9?style=flat-square&labelColor=0F172A)](#直接下载使用)
[![MIT 协议](https://img.shields.io/badge/license-MIT-22C55E?style=flat-square&labelColor=0F172A)](LICENSE)

[直接下载使用](#直接下载使用) · [核心特性](#核心特性) · [支持设备列表](#支持设备列表) · [交互与快捷控制](#交互与快捷控制) · [键盘魔改固件刷写流程](#键盘魔改固件刷写流程monsgeek-fun60-pro) · [源码编译](#源码编译)

</div>

<br />

**`GlassBatteryBar`** 是一款专为 Windows 10 / 11 打造的轻量级**无线键盘与无线鼠标实时电量桌面悬浮条**。界面采用 **Apple Liquid Glass（实时光学边缘折射 + 鼠标镜面高光跟随 + 背景明暗自适应）** 渲染引擎，并通过 USB HID 底层协议直接向 2.4G / 8K 接收器读取电量、切换鼠标 DPI 与调节键盘 RGB 灯效——**彻底告别臃肿占内存的官方公版网页/桌面驱动**。

## 直接下载使用

前往 **[GitHub Releases 页面](https://github.com/xianyuqiezi-star/GlassBatteryBar/releases/latest)** 直接下载编译好的 **`GlassBatteryBar.exe`**（或单文件免安装压缩包），双击即可运行，无需打开官方驱动后台。

## 核心特性

| 特性模块 | 技术亮点 |
| :--- | :--- |
| **Apple Liquid Glass 液态玻璃渲染** | 实时采集胶囊下方桌面画面进行物理边缘折射（Rim Refraction）与鼠标高光镜面反射，自动感知深浅色壁纸并无缝切换文字对比度（支持自动 / 浅色 / 深色三档）。 |
| **1ms 接收器本地零耗电轮询** | 通过 `0xF7` 指令直接读取 2.4G 接收器本地 SRAM 缓存并配合 `EP2 (0x88)` 异步硬件中断监听（原生兼容 `05 88 CA` 魔改硬件充电包），**不向键鼠发送额外射频唤醒包**，CPU 占用近乎 `0%`，绝不额外消耗无线续航。 |
| **无线充电稳压 & 秒级响应（`BatteryStabilizer`）** | 针对 8K 高回报率鼠标传感器压降回弹、5V 磁吸充电底座电压跳变及 4000–8000mAh 大容量键盘恒压充电曲线专门设计双读校验与防抖算法：鼠标放底座约 2 秒触发、拿起 `0.12s` 无感秒退；键盘支持原厂固件在线电压跳变直入充电及魔改固件 `<0.1s` 硬件引脚直报。 |
| **屏幕边缘磁吸折叠 & 紧凑胶囊** | 支持自由拖拽、**完整双设备模式（268px）**、**紧凑悬浮模式（68px）** 以及 **左右屏幕边缘磁吸停靠**（鼠标移开自动滑入屏幕边缘隐藏，鼠标靠近丝滑展开）。 |
| **免驱直调鼠标 DPI 与键盘灯效** | 内置液态玻璃右键菜单，无需启动原厂驱动即可一键切换 **鼠标多档 DPI**（带对应颜色指示灯）与 **键盘 12 种 RGB 灯效模式 / 7 种主题配色 / 亮度与速度记忆**。 |

## 支持设备列表

原生支持基于 **Yichip / 荣圆（`VID: 0x3151`）** 2.4G / 8K 无线接收器协议的键鼠设备，包括但不限于：

- **无线鼠标**：黑爵 **AJAZZ AJ179 PRO**（含 8K 磁吸充电底座 `PID: 0x402D`）及同方案 2.4G 无线鼠标
- **无线键盘**：**MonsGeek（魔极客，如 FUN60 PRO）** / **VGN** 等同方案三模无线机械键盘（2.4G 接收器 `PID: 0x5026`、`0x5038`、`0x503A`、`0x503D`、`0x502B`、`0x5006`）

## 交互与快捷控制

- **左键按住拖拽**：任意移动桌面位置；拖至屏幕左/右边缘 `18px` 内自动吸附为侧边折叠抽屉。
- **右键点击胶囊 / 托盘图标**：呼出 **Liquid Glass 液态玻璃控制菜单**：
  - 切换 **标准双设备胶囊 / 紧凑单胶囊模式**
  - 一键切换 **鼠标 DPI 档位**
  - 实时切换 **键盘 12 种灯效**（常亮、呼吸、霓虹循环、彩虹波浪、按键涟漪、繁星闪烁、流光溢彩、单点亮、正弦波、漫天飘雪、极光流星、关闭灯光）与 **7 种预设色彩**
  - 开启/关闭 **开机自启动**、**始终置顶**、**外观主题（自动 / 浅色 / 深色）**
- **Alt+Tab 隐身**：自动从 `Alt + Tab` 切换列表中隐藏，不干扰日常窗口切换，支持单实例唤醒。

## 键盘魔改固件刷写流程（MonsGeek FUN60 PRO）

> [!CAUTION]
> **严格适用范围**：仅限 **MonsGeek FUN60 PRO**（`dev_id = 2305`、原厂固件 **`v305`**、主控 **AT32F405**、有线 `PID: 0x502F`、2.4G 接收器 `PID: 0x5026`）。**切勿刷入其他型号键盘或 2.4G 接收器！**

### 为什么需要魔改 & 补丁改了什么

原厂 2.4G 固件的 `battery_level_monitor` 写死了插线 `10` 拍（~6 秒）与拔线 `20 + 10` 拍（~25 秒）防抖，且不会通过 `0xF7` 或 `EP2` 主动上报充电引脚状态。通过反汇编确认：
- 主控 `AT32F405` 已直连充电检测引脚 **`PC13`（5V VBUS）** 与 **`PA3`（充电 IC `CHRG`）**，原厂任务每 ~10ms 刷新至 SRAM `0x20000138`；
- 原厂 `PID: 0x5026` 2.4G 接收器会直接透传键盘发出的 `EP2 (Report ID 0x05)` 异步事件，因此**只需刷键盘，完全不动接收器**。

本仓库 [`firmware/fun60pro-2305/`](firmware/fun60pro-2305/) 提供纯 Python 3（零第三方依赖）的开源拉取、离线打补丁、磁轴配置备份/还原与安全刷写脚本，补丁本身极其精简：
1. 在空闲 Flash `0x08020A00` 写入 144 字节 Thumb-2 Hook，仅重定向 `main()` 中 1 条 `BL` 指令（`0x08014D22`）；
2. 插电 / 充满 / 拔线瞬间（`<0.1s`）经 `EP2` 推送 `05 88 CA <电量> <flags>`（`0x03`=充电中、`0x01`=插电已满、`0x00`=已拔线），插电期间每 4 秒心跳一次，**拔线后发 1 个退出包即彻底静默，无线零额外耗电**；
3. 将 `battery_level_monitor` 三处防抖阈值（`10 / 20 / 10`）缩短为 `3 / 2 / 3`，显著减轻拔线后的电量滞后；
4. `build_patch.py` 内置原厂 `v305` SHA-256 与补丁镜像双校验，`ry_flash.py` 强制校验 `dev_id == 2305` 与 `AT32F405 8KMKB` 头，防止版本不符或误刷其他设备。

### 刷前必读风险提示

- **配置清空与备份**：进入 Bootloader（`0x7F`）会清空板载用户配置区（`0x08033800–0x080377FF`，含磁轴触发/RT/灯效等），但**保留出厂霍尔校准与换轴类型区**（`0x08032000–0x080337FF`）。请务必先执行下方**第 2 步**备份；若你配置了复杂改键或宏，建议同时在官方驱动中手动导出一次。
- **刷写期间切勿断电 / 拔线**：整个刷写过程约 **5–10 秒**，请使用稳定的数据线直连主板 USB 口。
- **回滚与救砖边界**：常规刷写仅覆盖应用区（`0x08005000` 起），不触碰 Bootloader（`0x08000000–0x08004FFF`），可随时用生成的原厂包刷回；极端异常若导致上电死机无法枚举 USB，需拆壳短接主控 `BOOT0` 到 `3.3V` 进芯片 ROM DFU（`2e3c:df11`）救砖。

### 完整刷写步骤（Windows + Python 3）

#### 1. 切到有线模式并关闭占用 HID 的后台程序
1. 用**可传输数据的 USB-C 线**将 FUN60 PRO 直连电脑；
2. 将 **Caps Lock 键帽下方的模式开关拨到中间（USB 有线档）**，或按 `Fn + U` 切换至有线模式；
3. **彻底退出**官方驱动后台（`iot_manager_rs` / `common_hid_rs` / 网页驱动页面）以及 `GlassBatteryBar.exe`，避免抢占 HID 句柄。

#### 2. 检测有线键盘并核对型号与版本
```powershell
cd firmware/fun60pro-2305
python ry_flash.py --detect
```
确认输出包含：
```text
NORMAL KEYBOARD (3151:502F): dev_id=2305 ver=v305
```
> 若未检测到 `3151:502F`，请确认已切到有线模式且使用的是数据线；若 `dev_id` 不是 `2305` 或版本不是 `v305`，**请立即停止**。

#### 3. 备份当前磁轴参数与板载配置
```powershell
python kbd_config_tool.py --backup fun60pro_backup.json
```
核对终端输出的 4 套 Profile 磁轴参数（触发/抬起/RT/底死区）、自定义轴体（`0xFC`）及灯效摘要确认无误。

#### 4. 拉取原厂固件并离线生成魔改镜像
> 本仓库不分发闭源原厂 `.bin` 文件，由脚本直接从官方接口拉取并在本地打补丁。
```powershell
python fetch.py
python build_patch.py
```
成功后会在 `firmware/fun60pro-2305/build/` 下生成两份通过 SHA-256 与 24-bit 校验和自检的镜像：
- `build/app_stock_2305_v305.bin`（原厂回滚包，建议妥善留存）
- `build/app_patched_2305_v305_ep2chg.bin`（魔改固件，`1771` 分片，`sum24=0x98CEF8`）

#### 5. 刷入魔改固件（约 5–10 秒，切勿拔线）
```powershell
python ry_flash.py --flash build/app_patched_2305_v305_ep2chg.bin
```
脚本会自动发送 `ISP_PREPARE` + `ENTER_BOOTLOADER` 切入 `3151:502A`，按 64 字节分片写入 1771 块并校验 24-bit Checksum（返回状态 `0x55`），随后键盘自动重启并在终端打印：
```text
SUCCESS! Keyboard rebooted in ...s: dev_id=2305 ver=v305
```

#### 6. 还原磁轴与板载配置
```powershell
python kbd_config_tool.py --restore fun60pro_backup.json
```
完成后会写回 4 套 Profile 的磁轴参数、灯效、回报率、防误触与自定义轴体设置，并切回原先激活的 Profile。

#### 7. 切回 2.4G 模式并启动 GlassBatteryBar
拔掉电脑 USB 线，将开关拨回 **2.4G 无线模式**，重新启动最新版 `GlassBatteryBar.exe`。此时直接插拔墙充 / 充电宝，悬浮条的键盘充电闪电图标即可做到插电秒亮、拔电秒灭（含满电 100% 插电识别）。

### 随时一键回退原厂固件

如需还原为纯原厂固件（或在刷写异常停留在 Bootloader `3151:502A` 时恢复），有线连接并关闭驱动与 `GlassBatteryBar` 后执行：
```powershell
cd firmware/fun60pro-2305
python ry_flash.py --flash build/app_stock_2305_v305.bin
python kbd_config_tool.py --restore fun60pro_backup.json
```

> RY5088 USB HID-DFU 刷写线缆协议参考自开源项目 [`dot-agi/ry5088-flasher`](https://github.com/dot-agi/ry5088-flasher)。

## 源码编译

项目基于 **.NET 10 (`net10.0-windows` / WPF)** 构建，零第三方 NuGet 依赖：

```powershell
# 开发调试运行
dotnet run

# 编译发布独立免运行库单文件 .exe (win-x64)
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true
```

## 目录结构

```text
GlassBatteryBar/
├── App.xaml / App.xaml.cs               # 单实例互斥锁、托盘唤醒与异常日志守护
├── MainWindow.xaml / MainWindow.xaml.cs # 液态玻璃胶囊主窗口、边缘吸附动画与状态渲染
├── LiquidGlassMenuWindow.cs             # 自绘液态玻璃右键交互菜单（DPI / 灯效 / 设置）
├── Assets/                              # 应用图标与矢量徽标
├── firmware/
│   └── fun60pro-2305/                   # FUN60 PRO (2305 v305) EP2 硬件充电魔改固件工具链
│       ├── fetch.py                     # 官方原厂固件拉取与解包脚本
│       ├── build_patch.py               # 离线 Thumb-2 Hook 补丁构建与 SHA-256 校验脚本
│       ├── ry_flash.py                  # RY5088 (AT32F405) USB HID-DFU 安全刷写与回滚脚本
│       └── kbd_config_tool.py           # 磁轴参数 / 灯效 / 板载配置备份与还原脚本
└── Services/
    ├── HidBatteryReader.cs              # 2.4G HID 电量轮询、磁吸充电稳压滤波、DPI 与灯效协议
    ├── LiquidGlassBackdrop.cs           # 实时背景捕获与边缘光学折射渲染器
    ├── NativeMethods.cs                 # Win32 / DWM / Per-Monitor DPI V2 底层互操作
    └── SettingsService.cs               # 本地 %APPDATA% 配置持久化与注册表开机自启管理
```

## 开源协议

基于 [MIT License](./LICENSE) 开源。
