# DJI Osmo Mimo Desktop（Pocket 3 USB 原生桌面控台）

面向 **DJI Osmo Pocket 3**（实测固件 `01.07.05.01`）的 Windows 原生桌面控制工作台，结合了 **安卓端 DJI Mimo 的操作体验** 与 **OBS 的 USB UVC/UAC 采集输出能力**。

## 架构

- **`native/PocketBridge.exe`**（C# / DirectShow COM + WASAPI）：零依赖原生硬件桥接守护进程，负责：
  - 60Hz 平滑插值控制实体三轴云台与数码变焦（`IAMCameraControl`：`Pan [-35,215]`、`Tilt [-90,90]`、`Roll [-30,30]`、`Zoom [100,400]`）
  - 枚举视频规格（横屏/竖屏 `720p` / `1080p` / `4K`，`MJPG` 与 `H264`，最高 `4K 60fps H264`）
  - 枚举并实时采集 `麦克风 (OsmoPocket3)` WASAPI 立体声峰值电平、音量与静音状态
  - 探测 UVC `CameraControl` / `VideoProcAmp` / `Extension Unit` 硬件能力矩阵
- **`app/media/`**（PyAV + OpenCV + NumPy + FFmpeg）：
  - 低延迟视频采集（自动丢旧帧保证实时性）
  - 实时软件调色与 **D-Log M / HLG 还原**、自定义 **3D `.cube` LUT**（弥补 Pocket 3 UVC 固件不开放 `IAMVideoProcAmp` 的限制）
  - 专业监看辅助：斑马纹、IRE 伪色彩、峰值对焦、RGB/亮度直方图、亮度波形图、构图参考线（九宫格/黄金分割/十字/安全框/竖屏 9:16 裁切框）
  - 本地 AI 人脸自动构图（驱动 Pocket 3 实体云台居中/三分构图）
  - 本地 H.264/AAC MP4/MKV 录制、PNG/JPG 截图与 **OBS Virtual Camera 虚拟摄像头输出**
- **`app/ui/`**（PySide6 / Qt 6 原生深色工作台）：
  - 虚拟摇杆 + 画面按住拖拽控云台 + 滚轮变焦 + 双击回中
  - 预设机位（保存/覆盖/重命名/删除 + 平滑过渡）
  - 可折叠侧栏与置顶悬浮小窗（PiP）

## 启动方式

双击 **`启动 Osmo Mimo.bat`**，或在终端运行：

```powershell
cd "F:\project\DJI Osmo Mimo"
.\.venv\Scripts\python.exe -m app.main
```

## 快捷键

- `W/A/S/D` 或方向键：控制云台俯仰/平移
- `Q / E`：控制云台滚转
- `R / F`：变焦放大/缩小
- `C`：一键回中
- `Space`：开始 / 停止本地录像
- `P`：拍摄截图
- `G`：切换构图参考线
- `M`：麦克风静音
