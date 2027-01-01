# DJI Pocket For Desktop

**简体中文** | [English](README.en.md)

原生 **Windows WinUI 3 (.NET 8)** 桌面控台，用于监看与控制 **DJI Osmo Pocket 系列相机**（融合 DJI Mimo 交互体验与 OBS 专业监看 / 录制 / 虚拟摄像头能力）。

- **作者**：Kura
- **仓库**：https://github.com/Stevg7/DJI-Pocket-For-Desktop
- **协议**：[MIT License](LICENSE)
- **更新日志**：[CHANGELOG.md](CHANGELOG.md)

## 下载安装
- **最新版本下载页（Releases）**：https://github.com/Stevg7/DJI-Pocket-For-Desktop/releases/latest
- **`v1.4.3` 安装包直链（x64 MSI，自包含无需预装运行库）**：[DJI-Pocket-For-Desktop-1.4.3-x64.msi](https://github.com/Stevg7/DJI-Pocket-For-Desktop/releases/download/v1.4.3/DJI-Pocket-For-Desktop-1.4.3-x64.msi)

> 下载后双击 `.msi` 按向导安装即可。当前安装包使用自签名代码签名证书（`CN=Kura`），首次安装若出现 Windows SmartScreen 提示属正常现象。

## 支持机型
| 机型 | 连接方式 | 状态 |
| --- | --- | --- |
| **Osmo Pocket 3** | USB Webcam (`VID_2CA3&PID_0023`) / Wi-Fi (BLE + DUML) | 实机已验证（固件 `01.07.05.01`） |
| **Osmo Pocket 4** | USB Webcam (`VID_2CA3` + 名称规则) | 规则已适配（待实机校验 PID） |
| **Osmo Pocket 4 Pro** | USB Webcam (`VID_2CA3` + 名称规则) | 规则已适配（待实机校验 PID） |
| **Osmo Pocket 2** | 全能手柄 HDMI 输出 → HDMI-USB 采集卡 | 采集卡模式已适配 |
| **通用 UVC / HDMI 采集卡** | 任意 DirectShow UVC 设备 | 已支持 |

## 运行要求
- Windows 10 (19041+) / Windows 11 (`x64`)
- 安装包（MSI）已内置 .NET 8 与 Windows App Runtime 1.8，无需预装运行库
- **可选组件**：本地 MP4/MKV 录制与 Wi-Fi H.264 实时图传需要 `ffmpeg.exe`（可置于程序目录、`PATH` 或通过 WinGet 安装）；虚拟摄像头需要 [OBS Studio](https://obsproject.com/)

## 主要功能
- **Wi-Fi 无线直连（Pocket 3）**：BLE 一键唤醒热点并安全获取凭据（密码仅存内存）、DUML 控制云台与变焦、Pro 模式机内参数双向同步（曝光/ISO/快门/EV/白平衡/色彩/对焦/产品展示/编码/声道）、拍摄模式与规格切换、机内 ActiveTrack 框选跟随与点选对焦。
- **机内相册与回放**：浏览微 SD 卡视频/照片缩略图、流畅代理 `.LRF` / 原片在线预览、照片缩放查看、断点续传下载与二次确认删除。
- **三轴云台与数码变焦**：60Hz 临界阻尼液压平滑控制、默认折叠的虚拟摇杆、画布拖拽（支持水平/垂直反向与指示器开关）、滑块双击即时回正、预设机位。
- **实时调色与监看**：内置 D-Log M / HLG 还原、自定义 `.cube` 3D LUT（三线性插值）、曝光/对比度/饱和度/Gamma/色温/色调/锐化、构图参考线、斑马纹、伪色彩（IRE）、峰值对焦、直方图、波形图与四角独立定位 HUD。
- **物体与人脸追踪**：`OpenCvSharp4` CSRT / KCF 任意目标框选追踪、Windows 原生 `FaceDetector` 人脸追踪，以及机内 ActiveTrack 协同模式。
- **输出与音频**：WASAPI 实时双声道电平表与系统输入音量控制、FFmpeg H.264/AAC 本地录制（MP4/MKV）、倒计时截图、纯 C# 共享内存直写 OBS Virtual Camera。
- **多语言热切换**：支持 **跟随系统 / Auto**、**简体中文**、**繁體中文**、**English**、**日本語**，设置页实时生效无需重启。
- **设置、诊断与关于**：机型适配与设备选择、UVC/UAC 能力自检矩阵、诊断摘要复制与诊断包导出、Wi-Fi 连接日志与原始 DUML 调试、内置更新日志查看器。

## 目录结构
- `OsmoMimo.sln` — 解决方案入口（`x64`）
- `src/OsmoMimo.Core/` — 核心无 UI 类库（`Hardware` / `Media` / `Models` / `Localization`）
- `src/OsmoMimo.WinUI/` — 原生 WinUI 3 桌面界面（Unpackaged，`WindowsAppRuntime 1.8`）
- `config/settings.json` — 持久化配置与机位预设
- `legacy-python/` — 早期 Python / PySide6 源码与环境备份

## 构建与启动
```powershell
$env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet"
$env:PATH = "$env:USERPROFILE\.dotnet;$env:PATH"
dotnet build OsmoMimo.sln -c Release -p:Platform=x64
```
或直接双击桌面快捷方式 / `DJI Pocket For Desktop.lnk` / `启动 DJI Pocket For Desktop.bat`。

## 常用快捷键
`WASD / 方向键` 云台 · `Q/E` 滚转 · `R/F` 变焦 · `C` 回中 · `Space` 录像 · `P` 截图 · `G` 参考线 · `M` 静音 · `Esc` 取消框选/追踪/倒计时
