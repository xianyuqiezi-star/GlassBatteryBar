<div align="center">

<img src="Assets/logo.svg" alt="GlassBatteryBar logo" width="92" />

# GlassBatteryBar

**Apple Liquid Glass 液态玻璃风格 · Windows 无线键鼠实时电量悬浮胶囊**

[![Version](https://img.shields.io/badge/version-1.2.0-38BDF8?style=flat-square&labelColor=0F172A)](https://github.com/xianyuqiezi-star/GlassBatteryBar/releases)
[![Download EXE](https://img.shields.io/badge/下载正式版-GlassBatteryBar.exe-22C55E?style=flat-square&labelColor=0F172A)](https://github.com/xianyuqiezi-star/GlassBatteryBar/releases/latest)
[![.NET 10 WPF](https://img.shields.io/badge/.NET-10.0%20WPF-512BD4?style=flat-square&logo=dotnet&logoColor=white&labelColor=0F172A)](#源码编译)
[![支持系统](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20x64-0EA5E9?style=flat-square&labelColor=0F172A)](#直接下载使用)
[![MIT 协议](https://img.shields.io/badge/license-MIT-22C55E?style=flat-square&labelColor=0F172A)](LICENSE)

[直接下载使用](#直接下载使用) · [核心特性](#核心特性) · [支持设备列表](#支持设备列表) · [交互与快捷控制](#交互与快捷控制) · [源码编译](#源码编译)

</div>

<br />

**`GlassBatteryBar`** 是一款专为 Windows 10 / 11 打造的轻量级**无线键盘与无线鼠标实时电量桌面悬浮条**。界面采用 **Apple Liquid Glass（实时光学边缘折射 + 鼠标镜面高光跟随 + 背景明暗自适应）** 渲染引擎，并通过 USB HID 底层协议直接向 2.4G / 8K 接收器读取电量、切换鼠标 DPI 与调节键盘 RGB 灯效——**彻底告别臃肿占内存的官方公版网页/桌面驱动**。

## 直接下载使用

前往 **[GitHub Releases 页面](https://github.com/xianyuqiezi-star/GlassBatteryBar/releases/latest)** 直接下载编译好的 **`GlassBatteryBar.exe`**（或单文件免安装压缩包），双击即可运行，无需打开官方驱动后台。

## 核心特性

| 特性模块 | 技术亮点 |
| :--- | :--- |
| **Apple Liquid Glass 液态玻璃渲染** | 实时采集胶囊下方桌面画面进行物理边缘折射（Rim Refraction）与鼠标高光镜面反射，自动感知深浅色壁纸并无缝切换文字对比度（支持自动 / 浅色 / 深色三档）。 |
| **1ms 接收器本地零耗电轮询** | 通过 `0xF7` 指令直接读取 2.4G 接收器本地 SRAM 缓存并配合 `EP2 (0x88)` 异步硬件中断监听，**不向鼠标发送额外射频唤醒包**，CPU 占用近乎 `0%`，绝不额外消耗鼠标续航。 |
| **磁吸充电底座智能稳压（`BatteryStabilizer`）** | 针对 8K 高回报率传感器压降回弹与 5V 磁吸充电底座电压跳变专门设计滤波算法：放上磁吸底座 1~2 秒精准触发充电动画，**拿起鼠标移动瞬间 `0.12s`（125ms）无感秒退充电状态**。 |
| **屏幕边缘磁吸折叠 & 紧凑胶囊** | 支持自由拖拽、**完整双设备模式（268px）**、**紧凑悬浮模式（68px）** 以及 **左右屏幕边缘磁吸停靠**（鼠标移开自动滑入屏幕边缘隐藏，鼠标靠近丝滑展开）。 |
| **免驱直调鼠标 DPI 与键盘灯效** | 内置液态玻璃右键菜单，无需启动原厂驱动即可一键切换 **鼠标多档 DPI**（带对应颜色指示灯）与 **键盘 12 种 RGB 灯效模式 / 7 种主题配色 / 亮度与速度记忆**。 |

## 支持设备列表

原生支持基于 **Yichip / 荣圆（`VID: 0x3151`）** 2.4G / 8K 无线接收器协议的键鼠设备，包括但不限于：

- **无线鼠标**：黑爵 **AJAZZ AJ179 PRO**（含 8K 磁吸充电底座 `PID: 0x402D`）及同方案 2.4G 无线鼠标
- **无线键盘**：**MonsGeek（魔极客）** / **VGN** 等同方案三模无线机械键盘（`PID: 0x5026`、`0x5038`、`0x503A`、`0x503D`、`0x502B`、`0x5006`）

## 交互与快捷控制

- **左键按住拖拽**：任意移动桌面位置；拖至屏幕左/右边缘 `18px` 内自动吸附为侧边折叠抽屉。
- **右键点击胶囊 / 托盘图标**：呼出 **Liquid Glass 液态玻璃控制菜单**：
  - 切换 **标准双设备胶囊 / 紧凑单胶囊模式**
  - 一键切换 **鼠标 DPI 档位**
  - 实时切换 **键盘 12 种灯效**（常亮、呼吸、霓虹循环、彩虹波浪、按键涟漪、繁星闪烁、流光溢彩、单点亮、正弦波、漫天飘雪、极光流星、关闭灯光）与 **7 种预设色彩**
  - 开启/关闭 **开机自启动**、**始终置顶**、**外观主题（自动 / 浅色 / 深色）**
- **Alt+Tab 隐身**：自动从 `Alt + Tab` 切换列表中隐藏，不干扰日常窗口切换，支持单实例唤醒。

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
└── Services/
    ├── HidBatteryReader.cs              # 2.4G HID 电量轮询、磁吸充电稳压滤波、DPI 与灯效协议
    ├── LiquidGlassBackdrop.cs           # 实时背景捕获与边缘光学折射渲染器
    ├── NativeMethods.cs                 # Win32 / DWM / Per-Monitor DPI V2 底层互操作
    └── SettingsService.cs               # 本地 %APPDATA% 配置持久化与注册表开机自启管理
```

## 开源协议

基于 [MIT License](./LICENSE) 开源。
