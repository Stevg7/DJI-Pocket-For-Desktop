# 更新日志 (Changelog)

本项目遵循 [语义化版本](https://semver.org/lang/zh-CN/) 规范（`主版本.次版本.修订号`），记录每次新增功能、体验优化与问题修复。

---

### 文档 (Docs)
- 在 [README.md](README.md) 与 [README.en.md](README.en.md) 中新增 GitHub Releases 与 `v1.3.0` `.msi` 安装包下载路径。

---

## [1.3.0] - 2026-12-22

### 新增 (Added)
- **Windows `.msi` 安装包打包方案**（`installer/Package.wxs`、`installer/build_msi.ps1`）：基于 WiX Toolset v5 构建 x64 独立 `.msi` 安装程序（包含 .NET 8 运行时与 Windows App Runtime 1.8 自包含文件、开始菜单与桌面快捷方式、图标与卸载支持）。
- **安装包代码签名与视觉品牌化**：
  - 新增 `installer/new_dev_cert.ps1` 创建 `CN=Kura, O=DJI Pocket For Desktop` 代码签名证书（SHA-256 / RSA-3072），并在构建时使用 `signtool.exe` + DigiCert RFC 3161 时间戳为 `OsmoMimo.exe`、`OsmoMimo.dll`、`OsmoMimo.Core.dll` 及 `.msi` 安装包签名（导出公钥 `.cer` 供本地信任）。
  - 为安装向导添加基于项目 Logo 与 Osmo Teal 主题色生成的 `installer/banner.bmp`（顶部横幅）与 `installer/dialog.bmp`（欢迎页/完成页）。
- **安装版配置目录自适应**：`AppSettings.ResolveConfigFile()` 在安装于 `Program Files` 等只读目录时，自动回退到 `%LocalAppData%\DJI Pocket For Desktop\config\settings.json`，确保配置、诊断包与崩溃日志可正常写入（开发/仓库模式仍保持使用根目录 `config/settings.json`）。

### 优化 (Changed)
- **分辨率下拉框完整显示方向**：由 `(横)` / `(竖)` 调整为完整表述 `(横屏)` / `(竖屏)`（对应语言同步使用完整表述），并将顶部 `ResBtn` 最小宽度由 `172` 放宽至 `198`。

---

## [1.2.2] - 2026-12-22

### 优化 (Changed)
- 将未连接占位提示与底部状态提示中的 `Webcam 模式` / `「Webcam / 摄像头」` 统一改为 `网络摄像头`（繁中改为 `網路攝影機`，日文改为 `ウェブカメラ`）。
- 放宽 **画面 → 色彩还原与 3D LUT** 中 `加载 .cube` 按钮宽度（`MinWidth="112"`、`Padding="14,5"`）并去掉末尾省略号，完整显示按钮文字（四语言同步）。

---

## [1.2.1] - 2026-12-22

### 优化与精简 (Changed / Removed)
- 精简界面文案与布局（四语言同步）：
  - **设置 → 目标机型**：移除 `Osmo Pocket 3` 后的 `（实机已验证）` 与 `Osmo Pocket 2` 后的 `（HDMI 采集卡）` 后缀。
  - **设置 → 设备与诊断 / 常规设置 / 关于**：移除 `能力自检`、`重新扫描设备`、`配置与日志目录`、`重置全部设置` 的副标题说明；移除 `开机自动启动（占位）` 整行及分割线；移除关于卡片中的 **更新日志** 按钮（点击 **关于** 弹窗中的版本号仍可查看）。
  - **输出页**：精简卡片标题为 `音频监看`、`本地视频录制`、`虚拟摄像头输出`（移除括号内技术后缀）。
  - **追踪页**：移除 `电脑端物体追踪` 标题下方的操作说明文字。
  - **云台页**：精简变焦滑块标题为 `变焦 Zoom`（移除 `（上限 4.0×）` 后缀）。

### 文档 (Docs)
- 新增英文版自述文件 [README.en.md](README.en.md)，并在中英文 README 顶部加入互相切换链接。

---

## [1.2.0] - 2026-12-22

### 变更 (Changed)
- **项目正式更名为 `DJI Pocket For Desktop`**：同步更新主窗口标题栏、设置页、悬浮小窗、退出确认弹窗、默认录像/截图目录名（新建配置时生效，已有 `settings.json` 不变）、程序集产品名、桌面/根目录快捷方式与启动脚本、`README.md`。
- **关于弹窗接入正式仓库与协议**：
  - GitHub 仓库：`https://github.com/Stevg7/DJI-Pocket-For-Desktop`（可点击跳转）。
  - 开源协议：选用 **MIT License**，新增根目录 [LICENSE](LICENSE) 并支持在关于弹窗内点击查看（与 `OpenCvSharp4` Apache-2.0、`WindowsAppSDK` MIT 及外部调用 `ffmpeg.exe` 完全兼容）。

### 移除 (Removed)
- 移除 **关于** 弹窗中的 **软件更新 / 检查更新（占位）** 行及四语言词表中对应的占位键值（当前版本暂不规划在线更新功能）。

---

## [1.1.0] - 2026-12-22

### 新增 (Added)
- **多机型适配架构**（[CameraProfiles.cs](src/OsmoMimo.Core/Models/CameraProfiles.cs)）：
  - 新增统一机型注册与自动识别规则，支持 **Osmo Pocket 4 Pro**、**Osmo Pocket 4**、**Osmo Pocket 3（实机已验证）**、**Osmo Pocket 2（HDMI 采集卡模式）**、**其他 DJI Osmo UVC 设备** 以及 **通用 UVC / HDMI 采集卡**。
  - **设置 → 机型适配与视频设备**：新增目标机型手动覆盖下拉框、视频输入设备选择下拉框（支持多相机 / 采集卡切换）及刷新按钮，并按机型显示适配说明（含 Pocket 2 需通过全能手柄 HDMI 输出接入采集卡的指引）。
  - 顶栏机型徽章动态显示当前识别/选择的机型与连接方式（例如 `Pocket 3 · USB`、`Pocket 4 Pro · USB`、`Pocket 2 · HDMI`）。
  - 截图与本地录像文件名前缀改为随当前机型动态生成（如 `Pocket4Pro_`、`Pocket4_`、`Pocket3_`、`Pocket2_`、`Osmo_`）。
  - 变焦上限按机型策略与硬件 `IAMCameraControl` 最大值动态协同：Pocket 3 保持已实机验证的 `4K 2× / 2.7K 3× / 1080P 4×`；Pocket 4 / 4 Pro 直接遵循固件暴露的硬件变焦上限。
  - 能力自检弹窗与诊断摘要同步输出当前识别机型、校验状态（实机已验证 / 按名称规则识别待校验 PID / 需 HDMI 采集卡 / 通用采集卡）。
- **多语言热切换支持（i18n）**（[Loc.cs](src/OsmoMimo.Core/Localization/Loc.cs)、[Loc.Tables.cs](src/OsmoMimo.Core/Localization/Loc.Tables.cs)）：
  - 支持 **跟随系统 (Auto)**、**简体中文 (`zh-CN`)**、**繁體中文 (`zh-TW`)**、**English (`en-US`)**、**日本語 (`ja-JP`)**。
  - **设置 → 常规设置 → 界面语言**：无需重启应用，实时切换标题栏、工具栏、底部 Dock、全部 5 个控台分栏、滑块标题与提示、下拉选项、预设按钮（仅翻译默认名称，保留自定义名称）、悬浮小窗、能力自检与关于弹窗。
  - 语言选择持久化写入 `config/settings.json`。
- **更新日志与版本管理**：
  - 新增项目根目录 [CHANGELOG.md](CHANGELOG.md)，并在 `设置 → 关于` 卡片新增 **更新日志** 入口（点击 **关于** 弹窗中的版本号亦可直接打开 [ChangelogDialog](src/OsmoMimo.WinUI/Windows/ChangelogDialog.cs)）。
  - 统一应用元数据至 `AppInfo`（作者：`Kura`，版本：`1.1.0`），同步写入 `.csproj` 程序集版本。

### 优化与变更 (Changed)
- 音频设备自动选择扩展至所有 DJI / Osmo / Mic 系列名称，不再写死 `OsmoPocket3`。
- 热插拔重连检查兼容所有已识别的 DJI 设备以及用户在设置中手动指定的采集卡设备。
- 右侧控台宽度由 `408` 微调至 `424` 并收紧分栏内边距，确保英文与日文界面下 5 个顶部标签单行排布不换行、不裁切。
- 修正 `AboutDialog` 右上角关闭按钮的无障碍名称（`AutomationProperties.Name`），提升 UIA / 读屏软件兼容性。
- 优化多语言切换时下拉框更新方式为原地修改 `ComboBoxItem.Content`（并保持 `LanguageCombo` 容器不变），修复切换语言触发 `Items.Clear()` 导致的 WinUI 3 `COMException (0x80070490)` 崩溃。
- 将 `AppUserModelID` 由 `OsmoMimo.Pocket3.Desktop` 调整为 `OsmoMimo.Desktop`。

### 已知说明 (Notes)
- **Osmo Pocket 4 / 4 Pro**：当前按 `VID_2CA3` 与机型名称规则自动匹配，精确 USB PID 待实机接入后补充校验；未写入未经证实的 PID。
- **Osmo Pocket 2**：官方固件无原生 USB UVC 摄像头模式，需配合全能手柄 HDMI 输出与 HDMI-USB 采集卡使用；接入后调色、示波器、录制与虚拟相机功能正常可用，无云台接口时三轴滑块自动禁用。

---

## [1.0.0] - 2026-12-22

### 新增 (Added)
- 右侧控台在 **输出** 旁新增 **设置** 分栏（`SelSettings`），整合 **能力自检**、**重新扫描设备**、**配置与日志目录**、**开机自动启动（占位）**、**重置全部设置（带二次确认）** 与 **关于** 卡片。
- 新增深色 Fluent 2 居中 **关于** 弹窗（[AboutDialog.cs](src/OsmoMimo.WinUI/Windows/AboutDialog.cs)）：居中 Logo、标题、版本号、作者 `Kura`、GitHub / 开源协议 / 软件更新占位项，以及真实的 **复制摘要** 与 **导出诊断包** 功能（含 `last_crash.log` 附带导出）。
- 支持 `Escape` 键与右上角 `×` 按钮关闭关于弹窗。

### 修复 (Fixed)
- 修复 `AboutDialog` 布局辅助函数参数类型错误（`UIElement` → `FrameworkElement`）。
- 移出顶栏原 **能力自检** 按钮至 **设置** 页，简化顶栏布局。

---

## [0.9.0] - 2026-12-22

### 新增与架构重构 (Added / Changed)
- **整体从 Python (PySide6) 迁移至原生 WinUI 3 (.NET 8) 架构**，旧版本完整保留在 `legacy-python/`。
- **Windows 11 Fluent 2 视觉重构**：Mica 背景、Osmo Teal 强调色、原生 `SelectorBar` / `Expander` / `ToggleSwitch` / `InfoBar`、`Segoe UI Variable Text, Microsoft YaHei UI` 字体。
- **全进程内硬件控制**（`PocketHardwareService`）：DirectShow（`IAMCameraControl` / `IAMStreamConfig` / `IKsTopologyInfo` / `IKsControl`）与 WASAPI 音频采集，60Hz 临界阻尼云台平滑运动线程与独立 MTA COM 线程队列。
- **原生 WinRT 采集管线**（`MediaCaptureService`）：硬件解码 H.264/MJPG，NV12 → BGR24，阶梯式重连（`0.55 / 0.90 / 1.40 / 2.00s`），无重特效时保留 1920px 清晰预览路径。
- **纯 C# OBS 虚拟摄像头共享内存写入器**（`ObsVirtualCamService`）：与 `pyvirtualcam` 96 字节头逐字节对齐。
- **实时调色、3D `.cube` LUT、专业监看辅助（斑马纹 / 伪色彩 / 峰值对焦 / 直方图 / 波形图）与 FFmpeg 本地录制**。
- **物体追踪（CSRT / KCF）+ Windows 原生人脸检测**，以及机内 ActiveTrack 协同模式。
- 放大自定义标题栏最小化 / 最大化 / 关闭按钮（`52/52/56×42`）并加入关闭二次确认弹窗。
- 更新桌面快捷方式、根目录快捷方式及启动脚本指向 `OsmoMimo.exe`。

### 修复 (Fixed)
- 修复跨套间（STA/MTA）调用 COM 接口导致的 `CoreMessagingXP.dll` / `E_NOINTERFACE` 崩溃。
- 修复 `MediaFrameReader` 输出格式不兼容及 `IMemoryBufferByteAccess` 强转异常。
- 修复 XAML 解析阶段 `ToggleSwitch.IsOn` 触发空引用的启动崩溃。
- 修复 175% DPI 缩放下字体与预览发糊问题（启用 `PerMonitorV2` 与 DPI 缩放窗口尺寸）。
- 修复顶部下拉菜单遮挡标题栏及滚轮误改参数问题（改用 `DropDownButton` + `MenuFlyout`，右侧 `ComboBox` 禁用滚轮）。
- 修复 **能力自检** 弹窗多行报告仅显示第一行的问题（改为 `ScrollViewer` + 可选 `TextBlock` + 复制报告）。
- 修复 **音频监看** 电平条恒为 0 的问题（主动启用共享模式 `IAudioClient` + `IAudioCaptureClient` 实时计算左右声道峰值）。
- 修复 **OBS 虚拟相机** 打开后导致 OBS 除零崩溃的问题（`QueueHeader` 改为 `Pack=8` 并补齐 `0x24` 处 4 字节填充、`FrameHeaderSize=32`、单调递增索引）。
- 滑块双击回正改为直接跳回默认值（移除线性插值动画），并提高鼠标滚轮变焦步进至 `±0.30×`/格。

---

## [0.1.0] - 2026-12-21

### 新增 (Added)
- 初始 Python / PySide6 桌面原型：实现 Pocket 3 USB Webcam 实时预览、平滑虚拟摇杆、分辨率分类筛选、双击滑块回正、可折叠摇杆、倒计时拍照、分辨率切换加载/重连、按分辨率动态变焦上限、屏幕拖动反向与指示器开关、专业参数性能优化、自定义应用图标及快捷方式。
