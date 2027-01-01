# 更新日志 (Changelog)

本项目遵循 [语义化版本](https://semver.org/lang/zh-CN/) 规范（`主版本.次版本.修订号`），记录每次新增功能、体验优化与问题修复。

---

## [1.4.4] - 2027-01-01

### 新增 (Added)
- **FFmpeg 统一探测与缺失告警横幅**（`FfmpegLocator`、`MainWindow.xaml`、`MainWindow.Wifi.cs`、`MainWindow.Media.cs`）：自动探测程序目录、`PATH` 与 WinGet 目录下的 `ffmpeg.exe`；缺失时在侧栏弹出 `FfmpegMissingBanner` 警告提示。
- **DUML 指令拒绝应答提示与状态回滚**（`Pocket3WifiService.CommandReplied`、`Pocket3WifiCommands.FormatDumlError`、`MainWindow.Wifi.cs`）：跟踪发出指令的非零应答，弹出可读错误原因并自动回滚乐观 UI 状态；检测到 USB + Wi-Fi 双连接时将 `WifiModeBanner` 升级为警告级别并重新弹出提醒。
- **零依赖核心单元测试**（`tests/OsmoMimo.Core.Tests`）：覆盖 DUML 编解码与 CRC-16/传输头校验、Pocket 3 属性与快门字段解码、模式感知回退规格、`Pocket3MediaManifest` 分片重组、真实 SPS 解析、`CubeLut` 越界与插值、双边沿峰值对焦、`CameraProfiles` 与四语言表一致性。

### 优化 (Changed)
- **后台独立渲染管线**：将调色、录屏推流、追踪检测、示波器与 BGRA 转换迁至后台 `FramePipelineLoop` 线程，UI 线程仅执行缓冲区上屏（`UpdateFrameBgra`），并按需延迟启用麦克风监听。
- **完整四语言本地化**：`Loc.Tables.cs` 补齐 Wi-Fi 向导、模式/Pro/跟随/云台卡片、相册弹窗及提示横幅等全部 484 个键（`zh-CN` / `zh-TW` / `en-US` / `ja-JP` 零缺漏），支持热切换。
- **安装包脚本与文档同步**：`installer/build_msi.ps1` 自动读取 `OsmoMimo.WinUI.csproj` `<Version>`；`installer/Package.wxs` 将 `perMachine` 快捷方式 KeyPath 改为 `HKLM`；更新中英文 `README`。
- **BLE、相册与日志优化**：凭据到达立即返回、Wi-Fi 连通后释放 BLE 保活；缩略图缓存上限 120 条并处理 HTTP 416 / `HEAD Content-Length`；`last_crash.log` 1MB 轮转、Wi-Fi 日志保留最新 30 份。

### 修复 (Fixed)
- **修复单弹窗冲突崩溃**：新增 `DialogHelper.ShowSafeAsync`，避免退出确认或连续弹窗触发 `COMException (0x80000019)`。
- **修复本地录屏静音/尺寸丢帧与设置重置覆盖**：尺寸不匹配自动缩放，带音频启动失败自动无音频重试；设置改为 400ms 防抖保存且重置后退出不再覆盖；窗口失焦、退出弹窗及打开相册时清理运动输入。
- **修复 Wi-Fi 协议与媒体解析缺陷**：增强连接取消锁、入站超时断链、退出相册发 4× `LV START` 恢复预览、UDP 对端过滤与 `pktSeq` 连续性校验；`TryParseSpsDimensions` 失败返回 `false`；`DumlCodec.FindReply` 与 `DumlTransportHeader.TryDecode` 严格校验 CRC-16、MSB、长度与 XOR。
- **修复 `ColorPipeline` / `ScopesEngine` / `PocketHardwareService`**：`CubeLut` 校验 `LUT_3D_SIZE`（2..129）并实现并行三线性插值与资源释放；Sobel 改为 `CV_16S` 检测双边沿；补充 `PropVariantClear`、`Marshal.Release`、超时异常、24/32 位整型 PCM 与音频设备断开通知，清零全部 `CS8625` 警告。
- **修复 `AppSettings` 配置路径与损坏备份**：收紧向上查找至 `OsmoMimo.sln`，JSON 损坏时自动备份 `.bak`。

---

## [1.4.3] - 2026-12-29

### 新增 (Added)
- **机内相册真实 SD 卡删除（`00/28`，实机验证通过）**（`Pocket3AlbumWindow`、`Pocket3WifiCommands.MediaDeleteRequest`、`Pocket3WifiService.DeleteMediaAsync`）：
  - 在下载按钮旁新增危险样式「删除」按钮与简洁的 `ContentDialog` 二次确认（展示文件名、大小与不可恢复警告，默认焦点「取消」）。
  - 接入抓包核对的 18B `00/28` 指令（`01 <handle:u32-LE> <counter:u32-LE> 00 01 00 00 00 01 01 00 00`），实机 82ms 返回 `0000` 并自动刷新列表；严禁超时自动重发，防止文件编号复用误删。
- **Wi-Fi 数码变焦（`02/B8`，实机验证通过）**（`Pocket3WifiCommands.SetZoomAbsolute`、`MainWindow.xaml`、`MainWindow.Wifi.cs`、`MainWindow.Media.cs`）：
  - `云台工作模式` 升级为 `云台模式与变焦`，新增变焦滑条与 `− / 1× / 2× / +` 快捷按钮，并支持在监看画面上**直接滚动鼠标滚轮**以 `0.2×` 步进变焦。
  - 从 `cam_lens_state[10..15]` 动态读取当前倍率与上限（慢动作 `1.0×` / 拍照 `2.0×` / 2.7K `3.0×` / 1080p `4.0×`），顶部 `PoseReadout` 同步显示 `Z:x.xx×`。
- **机内相册占用提示框**（`MainWindow.xaml`、`MainWindow.Wifi.cs`）：打开机内相册期间，在主监看画面上显示磨砂遮罩提示框（「正在使用机内相册」+「切回相册 / 关闭相册并恢复」按钮），并锁定底栏 `回中 / 自拍 / 框选 / 定时 / 拍照 / 录像` 防止误触。
- **HUD 四角独立定位**（`VideoCanvasControl`、`MonitorSettings`、`MainWindow.Media.cs`）：将原本堆叠在左上角的单一 HUD 升级为 **左上 / 右上 / 左下 / 右下** 四个独立悬浮胶囊（右角自动右对齐，空角自动隐藏）；「HUD 参数显示位置」支持每项独立选择 `隐藏 / 左上 / 右上 / 左下 / 右下` 并持久化至 `AppSettings.Monitor.HudPos*`。
- **拍摄模式动态设置面板**（`MainWindow.xaml`、`MainWindow.Wifi.cs`）：按当前模式自动切换专属子面板——**视频 / 低光**为可直接切换的视频规格下拉框；**慢动作**增加 `4× (120fps) / 8× (240fps)` 倍率切换；**拍照**开放画幅 `16:9 / 1:1`（`02/12`）与格式 `JPEG / JPEG+RAW`（`02/16`）；**全景**开放类型 `180° / 3×3`（`02/6E`，实机 `pl=00`）；**轨迹延时**开放方向 `左→右 / 右→左 / 自定义`（`02/8E 0x0037`）并实时同步航点数量与预览态；其余未核对写入字节的项保持只读同步。
- **机内拍照倒计时可点击切换（`02/4A`）**：底栏「机内定时」恢复可点击，循环切换 `关 → 3s → 5s → 7s → 关` 并随 `cam_photo_param[7]` 双向同步（打开相册期间锁定）。
- **Pro 模式双端参数同步增强**：新增 `00/99 shutter_param` 订阅及连接时对 `02/8E` 的 `ISO 上限 (0x000F)`、`声道 (0x0020)`、`产品展示 (0x003B)` 单次 GET 查询（不轮询）；在 `_suppressWifiUiEvents` 保护下回填 `EV / ISO / ISO 上限 / 色温 / AWB / 声道 / 产品展示`。

### 优化 (Changed)
- **Wi-Fi 连接与断开实时反馈**（`MainWindow.Wifi.cs`）：点击「连接控制 / 图传」立即显示按钮内联转圈「正在连接…」、右上徽标亮青「连接中…」、画面中央磨砂加载框及状态栏提示；点击「断开」显示「断开中…」。
- **视频规格下拉切换即刻生效**：移除 `应用规格` 按钮，拉宽分辨率与帧率下拉框；视频/慢动作/低光模式下隐藏下方多余的状态回读框。
- **机内相册下载按钮按类型区分文案**：选中视频显示「下载视频」，选中照片显示「下载照片」，未选中时显示「下载到本地」。
- **移除电量闪电 emoji**：HUD 与诊断状态中的电量改为纯文本（如 `BAT:93%` / `BAT:93% 充电`）。
- **微调「曝光与白平衡」间距**：在 `Pro 模式` 提示文字与下方 `曝光与白平衡` 小标题之间增加顶部间距。

### 修复 (Fixed)
- **相册照片预览改为无滚动条拖动 + 指针居中滚轮缩放**（`Pocket3AlbumWindow`）：将导致 4K 照片以 1:1 溢出并出现滚动条的 `ScrollViewer` 替换为裁剪容器 + `CompositeTransform`，默认 `100%` 完整适应窗口，滚轮以鼠标指针为中心缩放（`1×–6×`），左键拖拽平移并限制边界，双击切换 `1× ↔ 2.5×`。
- **产品展示模式按拍摄模式联动禁用**：实机日志确认 `02/8E 0x003B` 仅在视频模式（`0x01`）生效（全景等模式返回 `pl=DF`）；切到非视频模式时自动将「产品展示」置灰禁用、清除高亮并提示「产品展示模式仅在视频模式下可用」。
- **放宽云台跟随模式位判定**：`04/05` 遥测第 6 字节由精确匹配 `== 0x40` 改为 `(gm & 0x40) != 0`，兼容运动及切模式时的 `0x60` 瞬态。

---

## [1.4.2] - 2026-12-29

### 新增 (Added)
- **机内相册照片缩放与平移**（`Pocket3AlbumWindow`）：为照片预览包裹原生 `ScrollViewer` 缩放视图，支持滚轮缩放（`1×–5×`）、双击切换 `1× / 2×`、拖拽平移查看细节，以及右下角悬浮 `− / 100% / + / 复位` 控制条（切换文件时自动复位）。
- **画面 HUD 细分显示开关**（`MonitorSettings`、`MainWindow.Media.cs`）：新增并持久化 7 项独立 HUD 开关——图传分辨率/帧率、拍摄模式/规格、曝光/ISO/色温/色彩/AF、云台角度、电量、SD 剩余与跟随状态，并将原 `机内参数` 中的只读参数回读并入画面 HUD。
- **侧边栏全模块折叠收纳**：全部 6 个分页（`云台` / `画面` / `追踪` / `输出` / `Wi-Fi` / `设置`）的功能卡片统一升级为 `Expander`，并在 `AppSettings.ExpandedCards` 中持久化展开/收起状态。
- **机内能力表订阅（`camcap_*`）与动态规格联动**：在 `00/99` 属性订阅中加入 `camcap_video_format`、`camcap_countdown`、`camcap_slowmotion_ratio`、`camcap_zoom`（首见记录原始报文便于核对）；侧栏与顶部工具栏的分辨率 × 帧率下拉框按能力表或模式安全兜底联动（普通视频模式不再错列不存在的 `4K 240fps`）。
- **云台工作模式实时监听**：`Pocket3WifiService` 新增 `04/05` 遥测第 6 字节变更日志；`云台锁定` / `云台跟随` 改为互斥 `ToggleButton`，按下即亮起并随相机实际模式自动同步。

### 优化 (Changed)
- **机内相册界面整理**（`Pocket3AlbumWindow`）：
  - 窗口标题改为「机内相册」。
  - 隐藏 WinUI 3 内置播放器误译的「强制转换为设备」（Cast to Device）按钮。
  - 将「优先流畅代理 (.LRF)」移至右上角工具栏并垂直居中对齐；将「全部 / 视频 / 照片」筛选按钮移至左侧缩略图列表顶部。
  - 移除顶部状态栏括号中的 `page.DiagnosticSummary` 调试文本，改为写入底层 Wi-Fi 日志。
- **Wi-Fi 连接与参数层级全面重构**：
  - `WifiModeBanner` 横幅支持手动关闭（本次连接期间不再重复提示，下次连接重新弹出）。
  - 重构 `拍摄模式与相册` 卡片（去掉 `（DUML）` 后缀），以分隔线与小标题分为「拍摄模式」「当前模式参数」「机内相册」三层；模式选中态改用柔和浅青底 + 描边（`FluentSoftToggleStyle`），相册按钮改为常规样式避免视觉争抢；子参数区按当前模式仅显示相关内容并移除原始 `云台smart=0100`。
  - 重构 `机内参数`（去掉 `（DUML）` 后缀）：删除重复的 `开始录像 (机内)` / `拍照 (机内)` 按钮与参数回读框；将 `H.264 / HEVC`（`视频编码`）和 `产品展示`（与 `AF-S / AF-C` 三项互斥）迁入 `Pro 模式`；使用小标题与分隔线划分为「曝光与白平衡」「色彩模式」「对焦模式」「视频编码」「声音（声道）」五组，并为全部选择按钮补齐选中高亮态。
  - 精简 `机内跟随` 卡片：删除 `查状态` 按钮（改为 `框选目标` / `停止跟随` 两列对称布局），移除侧栏「单击点选对焦 / 单击区域对焦」按钮并改为连接 Wi-Fi 后默认开启（单击对焦 `02/30`，拖拽框选仍触发跟随）。
  - 合并卡片：`快捷操作与画面拖动` 合并入 `虚拟摇杆`；`Wi-Fi 调试与日志` 与详细状态栏 `WifiStatusText` 合并入 `设置 → 设备与诊断`（合并重复的日志目录入口）。
  - 移除顶部工具栏右上角 `PerfLabel`（`fps · ms`）重复徽章，性能数据统一在「设置 → 设备与诊断」内展示。
  - 调整 `峰值对焦` 行布局为 `峰值对焦 | 开关 | 颜色下拉框`，统一垂直居中对齐。
  - 清理左下角状态栏中的坐标、字节数、指令码与密码长度等底层参数文字。

### 修复 (Fixed)
- **修复 Wi-Fi 拍照双重倒计时**：Wi-Fi 模式下按底部白色拍照钮（`P`）直接触发机内拍照（`02/01`），不再叠加软件端 `SnapshotTimerSec` 倒计时；底栏 `PillTimer` 在 Wi-Fi 模式下只读同步显示机内回读的 `PhotoCountdownSec`（右键白钮本地截图仍使用软件倒计时）。

---

## [1.4.1] - 2026-12-29

### 新增 (Added)
- **无线硬件自检与缺失提示**（`Pocket3BleService.CheckWirelessAdaptersAsync`）：进入 `Wi-Fi` 分页时被动检测电脑 Wi-Fi 网卡、蓝牙适配器及射频开关状态（不触发系统权限弹窗）。对于无 Wi-Fi 模块的电脑弹出红色错误横幅（建议改用 USB-C 或加装 USB Wi-Fi 网卡）并禁用热点加入与控制连接按钮；对于 Wi-Fi/蓝牙关闭或无蓝牙模块显示黄色提示及「重新检测」按钮。

### 优化 (Changed)
- **Wi-Fi 三步引导式连接向导**：重构 `Wi-Fi` 分页连接卡片，明确拆分为 **① 蓝牙唤醒热点（扫描并唤醒热点） → ② 连接相机热点（加入相机热点 / 复制密码） → ③ 开始控制与图传（连接控制 / 图传）** 三个顺序步骤，并将 IP / PIN 收进默认折叠的「高级连接参数」面板。高亮绿色按钮随当前进度自动流转（未唤醒 → ①；已获取密码 → ②；已连上 `OsmoPocket*` 热点 → ③），并在步骤 ③ 下方明确注明该按钮不会自动连接 Wi-Fi 热点，避免首次使用误点。
- **Wi-Fi 调试功能移入「设置」页**：将「复制日志」「日志目录」「重开图传」以及「连接日志与原始 DUML 调试」折叠面板整体迁移至 `设置 → Wi-Fi 调试与日志` 卡片，保持 `Wi-Fi` 分页清爽简洁（仅保留精简的实时状态框）。

### 文档 (Docs)
- 更新 [docs/POCKET3_DUML_COMMANDS.md](docs/POCKET3_DUML_COMMANDS.md) 中的三步连接向导说明、无线网卡检测与调试面板迁移位置。

---

## [1.4.0] - 2026-12-25

### 新增 (Added)
- **Pocket 3 Wi-Fi (BLE + DUML) 机内直连与控制**：
  - 新增 Windows 原生 BLE 配对、唤醒 Pocket 3 Wi-Fi 热点及内存内获取 SSID/密码能力（`Pocket3BleService`，密码不写入日志或配置）。
  - 新增单线程序列化 UDP/9004 DUML 传输层、心跳保活、`00/99` 参数订阅回读总线与原始 DUML 调试发送器（`Pocket3WifiService`、`Pocket3WifiCommands`）。
  - 支持 Wi-Fi 机内参数调节：录像/拍照、曝光模式（AUTO / M）、ISO / ISO 上限、快门、EV、白平衡 / 色温、色彩（Normal / HLG / D-Log M）、AF-S / AF-C、编码（H.264 / HEVC）、Pro 模式、产品展示模式、声道（单声道 / 立体声），以及云台摇杆速度控制、回中、自拍翻转与锁定/跟随（`04/4C`）。
  - 支持 **机内 ActiveTrack 智能/人脸跟随**（`02/A6`：实机验证 `byte[1]=0x00/0x02` 为智能/物体跟随、`0x01` 为人脸跟随，叠加 `02/89` 实时跟踪框与模式标签）及单击点选对焦（`02/30`）/ 区域对焦（`02/32`）。
- **Wi-Fi H.264 实时图传**：
  - 接入 `ffmpeg` 实时解码并显示滚动分辨率与码率（Mbps）；针对 BT.709→BT.601 色彩矩阵启用 `accurate_rnd+full_chroma_int+bicubic` 优化色准与锐度。
  - 新增 H.264 SPS 尺寸解析与无闪切热重启机制，修复竖屏 `720×1280` 与横屏 `1280×720` 切换时的画面拉伸问题，并同步刷新参考线与跟踪框绘制区域。
- **拍摄模式切换与子参数解码**（待实机逐项确认）：
  - 在「画面」分页顶部新增 **拍摄模式与相册（DUML）** 卡片：实时读取并高亮当前模式（视频 / 拍照 / 慢动作 / 低光 / 延时 / 移动延时 / 轨迹延时 / 全景），接入 `02/E1` 模式切换与 `02/18` 视频分辨率/帧率（含慢动作 4×/8×）写入，并在 HUD 中同步显示模式名称。
  - 补齐 `00/99` 子参数解码：拍照画幅/格式/倒计时与剩余张数、延时输出/间隔/时长、移动延时倍率、轨迹延时方向/航点数/预览状态、全景类型/格式以及 `cam_smart_gimbal_mode` 原始值。
- **机内相册与回放窗口**（`Pocket3AlbumWindow`、`Pocket3MediaManifest`、`Pocket3HttpMediaClient`，待实机首测）：
  - 在单线程 UDP/9004 泵内串行执行回放进入（兼容 `02/0C` 与 Pocket 3 专用 `01/01` 序列，以 `02/80` bit30 确认）及 `00/26 → 00/27` `CompositePack` 媒体清单拉取与分页（仅开放只读浏览、预览与下载，不含删除）。
  - 对接机内 HTTP `/v2?storage={0|1}&path=...` 服务：自动探测存储 ID、懒加载 `.scr` JPEG 缩略图、筛选全部/视频/照片、`MediaPlayerElement` 直串播放 `.LRF` 流畅代理或 `.MP4` 原片、照片 JPEG 预览，并支持 `Range` 断点续传下载原片到本地 `录像目录\Pocket3_Album`。

### 优化 (Changed)
- **精简界面命令字符并新增 DUML 速查文档**：移除 `Wi-Fi` 页面及提示栏中的原始命令编码（如 `02/18`、`02/A6`、`02/30`、`02/32`、`04/4C`、`0x00`/`0x01`/`0x02` 等），底层日志仍保留完整报文；新增 [docs/POCKET3_DUML_COMMANDS.md](docs/POCKET3_DUML_COMMANDS.md) 供对照查询。
- **Wi-Fi 底部拍摄按钮与顶部规格联动**：
  - Wi-Fi 单连模式下，底部白色/红色圆钮（快捷键 `P` / `Space`）改为直接触发 **机内 SD 卡拍照（`02/01`）/ 录像（`02/02`）**，红钮与顶部 `● SD REC` 角标实时同步 `02/80` 状态与录像时长；右键白/红按钮仍可随时触发**电脑本地截图/录屏**。
  - Wi-Fi 单连模式下，解锁顶部工具栏分辨率/帧率/编码下拉框，直接映射为机内 SD 卡录像规格（`02/18` 分辨率/帧率与 `02/AB` H.264/HEVC，并与 `00/99` 实时回读双向同步）。
- **机内参数 Pro 模式分级锁定**：
  - 连接 Wi-Fi 时自动执行一次 `02/8E GET 0x0000` 查询真实 Pro 状态（仅查询一次，不轮询）。
  - 将 `H.264 / HEVC` 与 `产品展示模式` 置于 Pro 开关上方（连接即可调）；将曝光模式、ISO/上限、快门/EV、色温/AWB、色彩（Normal / HLG / D-Log M）、AF-S / AF-C 与声道（单声道 / 立体声）收进 `WifiProPanel`，**需开启 `Pro 模式` 才解锁使用**。
- **Wi-Fi 专属分页聚合**：新增独立 `Wi-Fi` 标签页（`SelectorBar`，`E701` 图标），将原分散在各页的「Wi-Fi 机内直连（BLE + DUML）」「拍摄模式与相册」「机内参数」「机内跟随与点选对焦」「云台工作模式」全部聚合到同一页面，并将连接日志与原始 DUML 调试收进可折叠面板；右侧边栏宽度微调至 `448px` 以容纳 6 个标签。
- **修复**：将 `机内参数` 中被裁切的 `Pro 模式` / `产品展示` 同行开关拆分为两行独立布局，解决文字截断问题。
- **Wi-Fi 与 USB 协议功能分类与动态禁用**：
  - 全界面新增青色 `Wi-Fi`、琥珀色 `USB / UVC` 与灰色 `通用` 语义标签，并将原混放在「画面」页中的云台锁定移至「云台」页、机内跟随与点选对焦移至「追踪」页、能力自检与重新扫描合并至「设置 → USB / UVC」卡片。
  - 新增 `UpdateProtocolControlStates()` 与侧栏顶部 `Wi-Fi (DUML) 连接模式` 提示条：仅连 Wi-Fi 时自动禁用分辨率/帧率/编码下拉、USB 协同模式、绝对角度/滚转归零/变焦/速度滑条、预设机位、电脑端追踪与协同卡片及 UVC 能力自检；未连 Wi-Fi 时自动禁用 Wi-Fi 专属控制项。
  - 在「输出」页 Wi-Fi 单连模式下补充音频来源与机内 SD 卡录像位置提示；同步 `BtnWifiBoxSelect` 与底栏「框选」状态；切换语言后保留顶栏 `● Wi-Fi` 徽章。
- **无标题栏悬浮小窗**（`PipMonitorWindow`）：隐藏白色系统标题栏（保留 Windows 11 原生圆角、阴影与缩放边框），支持画面任意位置拖拽移动、悬停平滑淡入右上角关闭按钮与底部胶囊控制栏（不可见时不拦截拖拽点击），新增无画面时 `等待画面…` 占位提示及横竖屏切换自动贴合比例。

### 修复 (Fixed)
- 修复 `Pocket3WifiService` 中 `tcp.BeginConnect` 取消时触发的 `UnobservedTask SocketException (995)` 崩溃记录。
- 修复 Wi-Fi 单连模式下滚轮误触 `StepZoom` 调用断开的 USB 接口问题，以及悬浮小窗回中按钮未路由至 Wi-Fi `04/4C FE08` 的问题。
- 修复 `Pocket3AlbumWindow` 初始化阶段 `MediaFailed` 回调的空引用警告。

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
