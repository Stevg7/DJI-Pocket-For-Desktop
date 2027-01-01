# DJI Pocket For Desktop

**English** | [简体中文](README.md)

A native **Windows WinUI 3 (.NET 8)** desktop studio for monitoring and controlling **DJI Osmo Pocket series cameras** — combining DJI Mimo-style gimbal controls with OBS-grade monitoring, recording, and virtual camera output.

- **Author**: Kura
- **Repository**: https://github.com/Stevg7/DJI-Pocket-For-Desktop
- **License**: [MIT License](LICENSE)
- **Changelog**: [CHANGELOG.md](CHANGELOG.md)

## Download & Install
- **Latest Release**: https://github.com/Stevg7/DJI-Pocket-For-Desktop/releases/latest
- **`v1.4.3` Installer (x64 MSI, self-contained)**: [DJI-Pocket-For-Desktop-1.4.3-x64.msi](https://github.com/Stevg7/DJI-Pocket-For-Desktop/releases/download/v1.4.3/DJI-Pocket-For-Desktop-1.4.3-x64.msi)

> Run the `.msi` installer and follow the setup wizard. The current installer is signed with a self-signed code-signing certificate (`CN=Kura`), so Windows SmartScreen may show an "Unknown publisher" prompt on first launch.

## Supported Cameras
| Model | Connection | Status |
| --- | --- | --- |
| **Osmo Pocket 3** | USB Webcam (`VID_2CA3&PID_0023`) / Wi-Fi (BLE + DUML) | Hardware verified (fw `01.07.05.01`) |
| **Osmo Pocket 4** | USB Webcam (`VID_2CA3` + name heuristics) | Profile ready (PID pending hardware check) |
| **Osmo Pocket 4 Pro** | USB Webcam (`VID_2CA3` + name heuristics) | Profile ready (PID pending hardware check) |
| **Osmo Pocket 2** | Do-It-All Handle HDMI out → HDMI-to-USB capture card | Capture card mode ready |
| **Generic UVC / HDMI Capture** | Any DirectShow UVC device | Supported |

> **Note on Osmo Pocket 2**: Pocket 2 does not provide a native USB UVC webcam mode in firmware. Connect it via the Do-It-All Handle HDMI output and an HDMI-to-USB capture card, then select that device in **Settings → Camera Model & Input Device**. Color grading, scopes, recording, and virtual camera work normally; gimbal sliders automatically disable when no `IAMCameraControl` interface is exposed.

## Key Features
- **Wireless Wi-Fi Direct Control (Pocket 3)**: Guided 3-step BLE hotspot wake-up (credentials kept in memory only), DUML gimbal & digital zoom control, two-way Pro camera parameter sync (exposure / ISO / shutter / EV / WB / color / focus / product showcase / codec / audio channel), shooting mode & format switching, camera-side ActiveTrack box select, and tap-to-focus.
- **In-Camera Album & Playback**: Browse microSD video/photo thumbnails, stream `.LRF` proxy or original clips over HTTP, zoomable photo preview, resumable downloads, and confirmed SD card deletion.
- **3-Axis Gimbal & Digital Zoom**: 60Hz critically damped fluid-head motion loop, collapsible virtual joystick, viewport drag control (with H/V invert and drag-indicator toggle), Lightroom-style instant double-click slider reset, and saved gimbal presets.
- **Live Color Grading & Monitoring**: Built-in D-Log M / HLG transforms, trilinear `.cube` 3D LUT support, EV / brightness / contrast / saturation / gamma / temperature / tint / sharpness, composition guides, zebra, false color (IRE), focus peaking, RGB+luma histogram, luma waveform, and independent 4-corner HUD positioning.
- **Object & Face Tracking**: `OpenCvSharp4` CSRT / KCF arbitrary box-select tracking, native Windows `FaceDetector` face tracking, plus camera-side ActiveTrack co-op mode (yields gimbal axes and mirrors live pose).
- **Audio, Recording & Virtual Cam**: WASAPI real-time stereo L/R peak meter and system input gain control (supports direct DJI Mic pairing), FFmpeg H.264/AAC local recording (MP4/MKV), countdown snapshots, and pure C# shared-memory writer for OBS Virtual Camera.
- **Instant Multi-Language UI**: Hot-switch without restart between **Auto (OS Language)**, **简体中文 (`zh-CN`)**, **繁體中文 (`zh-TW`)**, **English (`en-US`)**, and **日本語 (`ja-JP`)**.
- **Settings, Diagnostics & About**: Camera profile & input device switcher, UVC/UAC hardware capability probe, diagnostic summary copy & export bundle, Wi-Fi connection logs & raw DUML probe console, and built-in changelog viewer.

## Requirements
- Windows 10 (19041+) / Windows 11 (`x64`)
- **MSI installer**: Self-contained (bundles .NET 8 and Windows App Runtime 1.8 — no separate runtime install needed)
- **Building from source**: [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) and [Windows App Runtime 1.8](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads) (unpackaged build)
- **Optional dependencies**: `ffmpeg.exe` (placed beside the exe, on `PATH`, or installed via WinGet) for Wi-Fi H.264 live view and local MP4/MKV recording; [OBS Studio](https://obsproject.com/) for Virtual Camera output

## Project Structure
- `OsmoMimo.sln` — Visual Studio / .NET solution (`x64`)
- `src/OsmoMimo.Core/` — Headless core library (`Hardware` / `Media` / `Models` / `Localization`)
- `src/OsmoMimo.WinUI/` — Native WinUI 3 Fluent 2 UI (unpackaged, `WindowsAppRuntime 1.8`)
- `config/settings.json` — Local persisted settings and presets (git-ignored)
- `legacy-python/` — Archived early Python / PySide6 prototype

## Build & Run
```powershell
dotnet build OsmoMimo.sln -c Release -p:Platform=x64
```
If `.NET 8` is installed in the user profile (`%USERPROFILE%\.dotnet`):
```powershell
$env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet"
$env:PATH = "$env:USERPROFILE\.dotnet;$env:PATH"
dotnet build OsmoMimo.sln -c Release -p:Platform=x64
```
Then launch `src\OsmoMimo.WinUI\bin\x64\Release\net8.0-windows10.0.26100.0\win-x64\OsmoMimo.exe`, double-click `DJI Pocket For Desktop.lnk`, or run `启动 DJI Pocket For Desktop.bat`.

## Keyboard Shortcuts
`WASD / Arrow Keys` Gimbal · `Q/E` Roll · `R/F` Zoom · `C` Recenter · `Space` Record · `P` Snapshot · `G` Guides · `M` Mute · `Esc` Cancel box-select / tracking / countdown
