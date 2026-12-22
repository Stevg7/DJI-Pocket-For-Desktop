"""Main native Qt 6 studio window for DJI Osmo Mimo Desktop (USB UVC/UAC Edition)."""
from __future__ import annotations

import os
import subprocess
import threading
import time
from datetime import datetime
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple

import cv2
import numpy as np
from PySide6.QtCore import QEvent, Qt, QTimer, Signal
from PySide6.QtGui import QAction, QCloseEvent, QIcon, QKeyEvent, QPixmap
from PySide6.QtWidgets import (
    QCheckBox,
    QComboBox,
    QFileDialog,
    QFrame,
    QGridLayout,
    QHBoxLayout,
    QInputDialog,
    QLabel,
    QLineEdit,
    QMainWindow,
    QMenu,
    QMessageBox,
    QPushButton,
    QScrollArea,
    QSizePolicy,
    QSlider,
    QSplitter,
    QTabWidget,
    QVBoxLayout,
    QWidget,
)

from app.bridge_client import PocketBridgeClient
from app.config import AppSettings, GimbalPreset, load_settings, save_settings
from app.media.capture import CaptureConfig, VideoCaptureWorker
from app.media.color import ColorPipeline
from app.media.recorder import LocalRecorder
from app.media.scopes import (
    apply_monitor_overlays,
    compute_histogram_image,
    compute_waveform_image,
)
from app.media.tracking import ObjectTracker
from app.media.virtual_cam import VirtualCameraOutput
from app.ui.dialogs import CapabilityDialog
from app.ui.pip_window import PipMonitorWindow
from app.ui.theme import APP_QSS
from app.ui.widgets import (
    RoundActionButton,
    ScopeView,
    StereoAudioMeter,
    VideoCanvas,
    VirtualJoystick,
)


def _make_card() -> tuple[QWidget, QVBoxLayout]:
    card = QWidget()
    card.setObjectName("Card")
    card.setAttribute(Qt.WidgetAttribute.WA_StyledBackground, True)
    lay = QVBoxLayout(card)
    lay.setContentsMargins(12, 11, 12, 11)
    lay.setSpacing(8)
    return card, lay


def _section_label(text: str) -> QLabel:
    lb = QLabel(text)
    lb.setObjectName("SectionTitle")
    return lb


class _ResettableSlider(QSlider):
    """QSlider supporting Lightroom Classic-style double-click to reset to default."""

    double_clicked = Signal()

    def __init__(self, orientation: Qt.Orientation, parent: Optional[QWidget] = None) -> None:
        super().__init__(orientation, parent)

    def mouseDoubleClickEvent(self, event) -> None:
        if event.button() == Qt.MouseButton.LeftButton:
            self.double_clicked.emit()
            event.accept()
            return
        super().mouseDoubleClickEvent(event)


class _ResettableLabel(QLabel):
    """QLabel emitting double_clicked so LRC-style label double-click resets slider."""

    double_clicked = Signal()

    def mouseDoubleClickEvent(self, event) -> None:
        if event.button() == Qt.MouseButton.LeftButton:
            self.double_clicked.emit()
            event.accept()
            return
        super().mouseDoubleClickEvent(event)


class _LabeledSlider(QWidget):
    """Compact label + monospace readout badge + horizontal slider with LRC double-click reset."""

    value_changed = Signal(int)
    reset_requested = Signal(int)

    def __init__(
        self,
        title: str,
        minimum: int,
        maximum: int,
        value: int,
        fmt_func=None,
        default_value: Optional[int] = None,
        parent: Optional[QWidget] = None,
    ) -> None:
        super().__init__(parent)
        self._title_text = title
        self._fmt = fmt_func or (lambda v: str(v))
        self._default_value = int(value if default_value is None else default_value)
        self._custom_reset_handler = False

        lay = QVBoxLayout(self)
        lay.setContentsMargins(0, 0, 0, 0)
        lay.setSpacing(4)

        top = QHBoxLayout()
        top.setContentsMargins(0, 0, 0, 0)
        self._title = _ResettableLabel(title)
        self._title.setStyleSheet("color: #C7D0DF; font-size: 11px; font-weight: 600;")
        self._badge = _ResettableLabel(self._fmt(value))
        self._badge.setObjectName("ValueBadge")
        self._badge.setAlignment(Qt.AlignmentFlag.AlignRight | Qt.AlignmentFlag.AlignVCenter)
        self._badge.setMinimumWidth(54)
        top.addWidget(self._title)
        top.addStretch(1)
        top.addWidget(self._badge)
        lay.addLayout(top)

        self.slider = _ResettableSlider(Qt.Orientation.Horizontal)
        self.slider.setRange(minimum, maximum)
        self.slider.setValue(value)
        lay.addWidget(self.slider)

        self.slider.valueChanged.connect(self._on_changed)
        self.slider.double_clicked.connect(self.reset_to_default)
        self._title.double_clicked.connect(self.reset_to_default)
        self._badge.double_clicked.connect(self.reset_to_default)
        self._refresh_tooltip()

    def _refresh_tooltip(self) -> None:
        tip = f"双击滑块、名称或数值恢复默认值（{self._fmt(self._default_value)}）"
        self.setToolTip(tip)
        self._title.setToolTip(tip)
        self._badge.setToolTip(tip)
        self.slider.setToolTip(tip)

    @property
    def default_value(self) -> int:
        return self._default_value

    def set_default_value(self, default_value: int) -> None:
        self._default_value = int(default_value)
        self._refresh_tooltip()

    def use_custom_reset(self) -> None:
        self._custom_reset_handler = True

    def reset_to_default(self) -> None:
        if not self.isEnabled():
            return
        dv = max(self.slider.minimum(), min(self.slider.maximum(), self._default_value))
        if self._custom_reset_handler:
            self.reset_requested.emit(dv)
        else:
            self.slider.setValue(dv)
            self.reset_requested.emit(dv)

    def _on_changed(self, v: int) -> None:
        self._badge.setText(self._fmt(v))
        self.value_changed.emit(v)

    def set_value_silent(self, v: int) -> None:
        v = max(self.slider.minimum(), min(self.slider.maximum(), int(v)))
        self.slider.blockSignals(True)
        self.slider.setValue(v)
        self._badge.setText(self._fmt(v))
        self.slider.blockSignals(False)

    def set_range_silent(self, minimum: int, maximum: int) -> None:
        self.slider.blockSignals(True)
        self.slider.setRange(int(minimum), int(maximum))
        self.slider.blockSignals(False)

    def set_title(self, text: str) -> None:
        self._title_text = text
        self._title.setText(text)
        self._refresh_tooltip()

    def value(self) -> int:
        return self.slider.value()


class MainWindow(QMainWindow):
    """Unified USB desktop workbench for DJI Osmo Pocket 3."""

    def __init__(self) -> None:
        super().__init__()
        self.setWindowTitle("DJI Osmo Mimo Desktop — Pocket 3 USB 控台")
        assets_dir = Path(__file__).resolve().parent / "assets"
        ico_path = assets_dir / "app_icon.ico"
        png_path = assets_dir / "app_icon.png"
        self._app_icon_png = png_path
        if ico_path.exists():
            self.setWindowIcon(QIcon(str(ico_path)))
        elif png_path.exists():
            self.setWindowIcon(QIcon(str(png_path)))
        self.resize(1360, 840)
        self.setMinimumSize(1020, 660)
        self.setStyleSheet(APP_QSS)

        self.settings: AppSettings = load_settings()
        self.settings.tracking.enabled = False
        self.bridge = PocketBridgeClient(self)
        self.capture = VideoCaptureWorker(self)
        self.color = ColorPipeline()
        self.tracker = ObjectTracker()
        self.recorder = LocalRecorder(self)
        self.vcam = VirtualCameraOutput()
        self.pip = PipMonitorWindow(self)

        self._probe_data: Dict[str, Any] = {}
        self._video_devices: List[Dict[str, Any]] = []
        self._audio_devices: List[Dict[str, Any]] = []
        self._format_tree: Dict[tuple[int, int], Dict[int, List[str]]] = {}
        self._current_video_device: Dict[str, Any] = {}
        self._current_audio_name: str = ""
        self._axes_range: Dict[str, tuple[int, int]] = {
            "pan": (-35, 215),
            "tilt": (-90, 90),
            "roll": (-30, 30),
            "zoom": (100, 400),
        }
        self._axes_state: Dict[str, int] = {"pan": 0, "tilt": 0, "roll": 0, "zoom": 100}
        self._last_frame_seq = -1
        self._last_display_frame: Optional[np.ndarray] = None
        self._last_raw_frame: Optional[np.ndarray] = None
        self._frame_stats: Dict[str, Any] = {"fps": 0.0, "width": 0, "height": 0, "codec": "", "decode_ms": 0.0}
        self._overlay_phase = 0
        self._track_tick = 0
        self._scope_tick = 0
        self._last_track_box: Optional[Tuple[int, int, int, int]] = None
        self._last_track_state: str = "idle"
        self._last_track_label: str = ""
        self._last_track_target: Optional[Tuple[float, float]] = None
        self._box_select_mode = False
        self._held_keys: set[int] = set()
        self._joystick_vec: tuple[float, float] = (0.0, 0.0)
        self._canvas_drag_vec: tuple[float, float] = (0.0, 0.0)
        self._last_vel_send_ts: float = 0.0
        self._last_sent_vel: tuple[float, float, float, float] = (0.0, 0.0, 0.0, 0.0)
        self._user_dragging_axis: Dict[str, bool] = {"pan": False, "tilt": False, "roll": False, "zoom": False}
        self._connected = False
        self._camera_tracking_coop = False
        self._status_toast_until = 0.0
        self._countdown_remaining = 0
        self._flash_alpha = 0.0
        self._last_good_cfg: Optional[CaptureConfig] = None
        self._pending_cfg: Optional[CaptureConfig] = None
        self._switching_format = False
        self._fallback_attempted = False

        self._countdown_timer = QTimer(self)
        self._countdown_timer.setInterval(1000)
        self._countdown_timer.timeout.connect(self._on_countdown_tick)

        self._flash_timer = QTimer(self)
        self._flash_timer.setInterval(20)
        self._flash_timer.timeout.connect(self._on_flash_tick)

        self._switch_watchdog = QTimer(self)
        self._switch_watchdog.setSingleShot(True)
        self._switch_watchdog.setInterval(15000)
        self._switch_watchdog.timeout.connect(self._on_switch_timeout)

        self._build_ui()
        self._wire_signals()

        # Frame display timer (~60Hz polling latest decoded frame without queueing lag)
        self._render_timer = QTimer(self)
        self._render_timer.setInterval(16)
        self._render_timer.timeout.connect(self._on_render_tick)

        # Lightweight auto-reconnect poll when Pocket 3 is disconnected (formats=False avoids opening camera)
        self._hotplug_timer = QTimer(self)
        self._hotplug_timer.setInterval(2500)
        self._hotplug_timer.timeout.connect(self._check_hotplug)

        # Start bridge & auto-connect shortly after window renders
        QTimer.singleShot(80, self._bootstrap)

    # ------------------------------------------------------------------ UI Build
    def _build_ui(self) -> None:
        root = QWidget()
        self.setCentralWidget(root)
        root_lay = QVBoxLayout(root)
        root_lay.setContentsMargins(0, 0, 0, 0)
        root_lay.setSpacing(0)

        root_lay.addWidget(self._build_top_bar())

        center_row = QHBoxLayout()
        center_row.setContentsMargins(0, 0, 0, 0)
        center_row.setSpacing(0)

        # Left/Center Viewport Column
        vp_wrap = QWidget()
        vp_wrap.setStyleSheet("background-color: #090B0F;")
        vp_lay = QVBoxLayout(vp_wrap)
        vp_lay.setContentsMargins(10, 10, 10, 8)
        vp_lay.setSpacing(8)

        self.canvas = VideoCanvas()
        self.canvas.set_monitor_settings(self.settings.monitor)
        self.canvas.set_drag_inverted(self.settings.invert_drag_x or self.settings.invert_drag_y)
        self.canvas.set_show_drag_indicator(self.settings.show_drag_indicator)
        vp_lay.addWidget(self.canvas, 1)

        # Optional Scope Strip (Histogram / Waveform)
        self.scope_strip = QWidget()
        scope_l = QHBoxLayout(self.scope_strip)
        scope_l.setContentsMargins(0, 0, 0, 0)
        scope_l.setSpacing(8)
        self.hist_view = ScopeView("RGB + 亮度直方图")
        self.wave_view = ScopeView("亮度波形图 (Waveform)")
        scope_l.addWidget(self.hist_view, 1)
        scope_l.addWidget(self.wave_view, 1)
        self.scope_strip.setVisible(self.settings.monitor.show_histogram or self.settings.monitor.show_waveform)
        self.hist_view.setVisible(self.settings.monitor.show_histogram)
        self.wave_view.setVisible(self.settings.monitor.show_waveform)
        vp_lay.addWidget(self.scope_strip)

        # Floating DJI Mimo Action Pill Dock
        dock_row = QHBoxLayout()
        dock_row.setContentsMargins(0, 0, 0, 0)
        dock_row.addStretch(1)
        dock_row.addWidget(self._build_action_pill())
        dock_row.addStretch(1)
        vp_lay.addLayout(dock_row)

        center_row.addWidget(vp_wrap, 1)

        # Right Studio Inspector Panel
        self.inspector = self._build_inspector()
        center_row.addWidget(self.inspector)

        root_lay.addLayout(center_row, 1)
        root_lay.addWidget(self._build_bottom_bar())

    def _build_top_bar(self) -> QWidget:
        bar = QWidget()
        bar.setObjectName("TopBar")
        bar.setFixedHeight(60)
        lay = QHBoxLayout(bar)
        lay.setContentsMargins(12, 10, 14, 10)
        lay.setSpacing(8)

        brand_wrap = QWidget()
        brand_lay = QHBoxLayout(brand_wrap)
        brand_lay.setContentsMargins(0, 0, 2, 0)
        brand_lay.setSpacing(6)
        if self._app_icon_png.exists():
            logo = QLabel()
            logo.setFixedSize(28, 28)
            logo_pm = QPixmap(str(self._app_icon_png)).scaled(
                28, 28,
                Qt.AspectRatioMode.KeepAspectRatio,
                Qt.TransformationMode.SmoothTransformation,
            )
            logo.setPixmap(logo_pm)
            logo.setAlignment(Qt.AlignmentFlag.AlignCenter)
            brand_lay.addWidget(logo)

        brand = QLabel("Osmo Mimo")
        brand.setObjectName("BrandTitle")
        brand_lay.addWidget(brand)
        lay.addWidget(brand_wrap)

        badge = QLabel("POCKET 3 · USB")
        badge.setObjectName("BrandBadge")
        lay.addWidget(badge)

        self.status_pill = QLabel("● 未连接")
        self.status_pill.setObjectName("StatusPillOff")
        lay.addWidget(self.status_pill)

        lay.addSpacing(4)
        self.res_combo = QComboBox()
        self.res_combo.setMinimumWidth(168)
        self.res_combo.setToolTip("按分辨率分类选择（横屏 / 竖屏）")
        lay.addWidget(self.res_combo)

        self.fps_combo = QComboBox()
        self.fps_combo.setMinimumWidth(78)
        self.fps_combo.setToolTip("选择当前分辨率支持的帧率")
        lay.addWidget(self.fps_combo)

        self.codec_combo = QComboBox()
        self.codec_combo.setMinimumWidth(82)
        self.codec_combo.setToolTip("选择当前分辨率与帧率支持的视频编码")
        lay.addWidget(self.codec_combo)

        self.btn_reconnect = QPushButton("重连")
        self.btn_reconnect.setToolTip("重新扫描并连接 Osmo Pocket 3")
        lay.addWidget(self.btn_reconnect)

        lay.addStretch(1)

        self.rec_top_badge = QLabel("● REC 00:00")
        self.rec_top_badge.setObjectName("RecBadge")
        self.rec_top_badge.setVisible(False)
        lay.addWidget(self.rec_top_badge)

        self.perf_label = QLabel("-- fps · -- ms")
        self.perf_label.setObjectName("ValueBadge")
        lay.addWidget(self.perf_label)

        self.btn_caps = QPushButton("能力自检")
        self.btn_caps.setToolTip("查看当前 Pocket 3 固件开放的 UVC/UAC 硬件控制矩阵")
        lay.addWidget(self.btn_caps)

        self.btn_pip = QPushButton("悬浮小窗")
        self.btn_pip.setCheckable(True)
        lay.addWidget(self.btn_pip)

        self.btn_toggle_panel = QPushButton("侧栏")
        self.btn_toggle_panel.setCheckable(True)
        self.btn_toggle_panel.setChecked(True)
        lay.addWidget(self.btn_toggle_panel)

        return bar

    def _build_action_pill(self) -> QWidget:
        pill = QWidget()
        pill.setObjectName("FloatingActionPill")
        pill.setAttribute(Qt.WidgetAttribute.WA_StyledBackground, True)
        lay = QHBoxLayout(pill)
        lay.setContentsMargins(14, 7, 14, 7)
        lay.setSpacing(6)

        self.pill_recenter = QPushButton("回中")
        self.pill_recenter.setObjectName("PillBtn")
        self.pill_recenter.setToolTip("云台一键回中 (C)")

        self.pill_flip = QPushButton("自拍")
        self.pill_flip.setObjectName("PillBtn")
        self.pill_flip.setToolTip("云台 180° 翻转")

        self.pill_box_track = QPushButton("框选")
        self.pill_box_track.setObjectName("PillBtn")
        self.pill_box_track.setCheckable(True)
        self.pill_box_track.setToolTip("在画面上鼠标拖拽框选任意物体追踪（也可按住 Shift + 左键拖拽）")

        self.pill_track = QPushButton("机内跟随")
        self.pill_track.setObjectName("PillBtn")
        self.pill_track.setCheckable(True)
        self.pill_track.setChecked(False)
        self.pill_track.setToolTip("机内 ActiveTrack 协同模式：让出云台控制权并实时同步机内姿态")

        self.btn_snapshot = RoundActionButton(mode="shutter", checkable=False)
        self.btn_snapshot.setToolTip("拍照/截图（按 P；倒计时中再按取消）")

        self.pill_timer = QPushButton()
        self.pill_timer.setObjectName("PillBtn")
        self.pill_timer.setCheckable(True)
        self.pill_timer.setToolTip("点击切换倒计时拍照：关闭 → 3s → 5s → 10s")
        self._sync_timer_button(int(self.settings.recording.snapshot_timer_sec))

        self.btn_record = RoundActionButton(mode="record", checkable=True)
        self.btn_record.setToolTip("开始/停止本地录像 (Space)")

        self.pill_mute = QPushButton("麦开")
        self.pill_mute.setObjectName("PillBtn")
        self.pill_mute.setCheckable(True)
        self.pill_mute.setToolTip("麦克风静音开关 (M)")

        self.pill_vcam = QPushButton("虚拟相机")
        self.pill_vcam.setObjectName("PillBtn")
        self.pill_vcam.setCheckable(True)
        self.pill_vcam.setToolTip("输出到 OBS Virtual Camera 供会议/直播软件使用")

        self.pill_mirror = QPushButton("镜像")
        self.pill_mirror.setObjectName("PillBtn")
        self.pill_mirror.setCheckable(True)
        self.pill_mirror.setChecked(self.settings.color.mirror_h)

        self.pill_grid = QPushButton("参考线")
        self.pill_grid.setObjectName("PillBtn")
        self.pill_grid.setToolTip("循环切换构图参考线 (G)")

        for w in (
            self.pill_recenter, self.pill_flip, self.pill_box_track, self.pill_track,
            self.pill_timer, self.btn_snapshot, self.btn_record,
            self.pill_mute, self.pill_vcam, self.pill_mirror, self.pill_grid,
        ):
            lay.addWidget(w)

        return pill

    def _build_inspector(self) -> QWidget:
        panel = QWidget()
        panel.setObjectName("InspectorPanel")
        panel.setAttribute(Qt.WidgetAttribute.WA_StyledBackground, True)
        panel.setFixedWidth(382)
        lay = QVBoxLayout(panel)
        lay.setContentsMargins(0, 0, 0, 0)
        lay.setSpacing(0)

        self.tabs = QTabWidget()
        self.tabs.addTab(self._wrap_scroll(self._build_gimbal_tab()), "云台")
        self.tabs.addTab(self._wrap_scroll(self._build_image_tab()), "画面")
        self.tabs.addTab(self._wrap_scroll(self._build_tracking_tab()), "追踪")
        self.tabs.addTab(self._wrap_scroll(self._build_output_tab()), "输出")
        lay.addWidget(self.tabs, 1)
        return panel

    @staticmethod
    def _wrap_scroll(inner: QWidget) -> QScrollArea:
        inner.setObjectName("TabPage")
        inner.setAttribute(Qt.WidgetAttribute.WA_StyledBackground, True)
        sc = QScrollArea()
        sc.setWidgetResizable(True)
        sc.setHorizontalScrollBarPolicy(Qt.ScrollBarPolicy.ScrollBarAlwaysOff)
        sc.setWidget(inner)
        sc.viewport().setObjectName("ScrollViewport")
        return sc

    def _build_gimbal_tab(self) -> QWidget:
        w = QWidget()
        lay = QVBoxLayout(w)
        lay.setContentsMargins(12, 12, 12, 14)
        lay.setSpacing(10)

        self.coop_banner = QLabel("机内 ActiveTrack 协同中 · 已让出云台三轴控制（可正常变焦/调色/录制）")
        self.coop_banner.setWordWrap(True)
        self.coop_banner.setStyleSheet(
            "background-color: rgba(245, 166, 35, 34); border: 1px solid rgba(245, 166, 35, 120); "
            "color: #FFCA62; border-radius: 8px; padding: 7px 10px; font-size: 11px; font-weight: 600;"
        )
        self.coop_banner.setVisible(False)
        lay.addWidget(self.coop_banner)

        # Joystick card (collapsible — collapsed by default to keep pose sliders & presets in view)
        card, cl = _make_card()
        j_hdr = QHBoxLayout()
        j_hdr.addWidget(_section_label("虚拟摇杆 · 拖拽控云台"))
        j_hdr.addStretch(1)
        self.btn_toggle_joystick = QPushButton("收起 ▴" if self.settings.joystick_expanded else "展开 ▾")
        self.btn_toggle_joystick.setCheckable(True)
        self.btn_toggle_joystick.setChecked(bool(self.settings.joystick_expanded))
        self.btn_toggle_joystick.setStyleSheet("padding: 2px 9px; font-size: 11px;")
        j_hdr.addWidget(self.btn_toggle_joystick)
        cl.addLayout(j_hdr)

        self.joystick_wrap = QWidget()
        jrow = QHBoxLayout(self.joystick_wrap)
        jrow.setContentsMargins(0, 2, 0, 2)
        jrow.addStretch(1)
        self.joystick = VirtualJoystick()
        jrow.addWidget(self.joystick)
        jrow.addStretch(1)
        self.joystick_wrap.setVisible(bool(self.settings.joystick_expanded))
        cl.addWidget(self.joystick_wrap)

        self.pose_readout = QLabel("P: 0°   T: 0°   R: 0°   Z: 1.00×")
        self.pose_readout.setAlignment(Qt.AlignmentFlag.AlignCenter)
        self.pose_readout.setStyleSheet(
            "font-family: 'Cascadia Mono', 'Consolas', monospace; font-size: 11px; "
            "color: #38EFC9; background: #131721; border-radius: 6px; padding: 5px;"
        )
        cl.addWidget(self.pose_readout)

        btn_grid = QGridLayout()
        btn_grid.setSpacing(6)
        self.btn_g_recenter = QPushButton("一键回中")
        self.btn_g_recenter.setObjectName("AmberBtn")
        self.btn_g_flip = QPushButton("180° 自拍")
        self.btn_g_roll0 = QPushButton("滚转归零")
        self.btn_g_zoom1 = QPushButton("变焦 1×")
        btn_grid.addWidget(self.btn_g_recenter, 0, 0)
        btn_grid.addWidget(self.btn_g_flip, 0, 1)
        btn_grid.addWidget(self.btn_g_roll0, 1, 0)
        btn_grid.addWidget(self.btn_g_zoom1, 1, 1)
        cl.addLayout(btn_grid)
        lay.addWidget(card)

        # Precision axes sliders
        card2, c2 = _make_card()
        c2.addWidget(_section_label("三轴姿态与数码变焦"))
        self.sl_pan = _LabeledSlider("平移 Pan", -35, 215, 0, lambda v: f"{v}°", default_value=0)
        self.sl_tilt = _LabeledSlider("俯仰 Tilt", -90, 90, 0, lambda v: f"{v}°", default_value=0)
        self.sl_roll = _LabeledSlider("滚转 Roll", -30, 30, 0, lambda v: f"{v}°", default_value=0)
        self.sl_zoom = _LabeledSlider("变焦 Zoom（上限 4.0×）", 100, 400, 100, lambda v: f"{v / 100.0:.2f}×", default_value=100)
        self.sl_speed = _LabeledSlider("操控速度 (摇杆/按键)", 15, 160, int(self.settings.gimbal_speed), lambda v: f"{v}°/s", default_value=65)
        for s in (self.sl_pan, self.sl_tilt, self.sl_roll, self.sl_zoom):
            s.use_custom_reset()
        for s in (self.sl_pan, self.sl_tilt, self.sl_roll, self.sl_zoom, self.sl_speed):
            c2.addWidget(s)

        drag_row = QHBoxLayout()
        drag_row.setContentsMargins(0, 2, 0, 0)
        drag_row.setSpacing(6)
        drag_lbl = QLabel("画面拖动")
        drag_lbl.setStyleSheet("color: #C7D0DF; font-size: 11px; font-weight: 600;")
        self.btn_invert_drag = QPushButton("反向抓图")
        self.btn_invert_drag.setCheckable(True)
        self.btn_invert_drag.setChecked(self.settings.invert_drag_x and self.settings.invert_drag_y)
        self.btn_invert_drag.setStyleSheet("padding: 3px 9px; font-size: 11px;")
        self.btn_invert_drag.setToolTip("开启后类似抓图/地图拖动：往右拖画面时镜头向左转（水平+垂直同时反向）")
        self.chk_invert_x = QCheckBox("水平反向")
        self.chk_invert_x.setChecked(self.settings.invert_drag_x)
        self.chk_invert_y = QCheckBox("垂直反向")
        self.chk_invert_y.setChecked(self.settings.invert_drag_y)
        drag_row.addWidget(drag_lbl)
        drag_row.addStretch(1)
        drag_row.addWidget(self.chk_invert_x)
        drag_row.addWidget(self.chk_invert_y)
        drag_row.addWidget(self.btn_invert_drag)
        c2.addLayout(drag_row)

        self.chk_drag_indicator = QCheckBox("显示拖动指示器")
        self.chk_drag_indicator.setChecked(self.settings.show_drag_indicator)
        c2.addWidget(self.chk_drag_indicator)
        lay.addWidget(card2)

        # Presets card
        card3, c3 = _make_card()
        hdr = QHBoxLayout()
        hdr.addWidget(_section_label("预设机位 (右键管理)"))
        hdr.addStretch(1)
        self.btn_save_preset = QPushButton("+ 保存当前")
        self.btn_save_preset.setStyleSheet("padding: 3px 9px; font-size: 11px;")
        hdr.addWidget(self.btn_save_preset)
        c3.addLayout(hdr)

        self.preset_grid_wrap = QWidget()
        self.preset_grid = QGridLayout(self.preset_grid_wrap)
        self.preset_grid.setContentsMargins(0, 0, 0, 0)
        self.preset_grid.setSpacing(6)
        c3.addWidget(self.preset_grid_wrap)
        self._rebuild_preset_buttons()
        lay.addWidget(card3)

        lay.addStretch(1)
        return w

    def _build_image_tab(self) -> QWidget:
        w = QWidget()
        lay = QVBoxLayout(w)
        lay.setContentsMargins(12, 12, 12, 14)
        lay.setSpacing(10)

        cs = self.settings.color
        ms = self.settings.monitor

        # Color profile & LUT
        card, cl = _make_card()
        cl.addWidget(_section_label("色彩还原与 3D LUT（软件实时）"))
        prof_row = QHBoxLayout()
        prof_row.setSpacing(5)
        self.prof_btns: Dict[str, QPushButton] = {}
        for key, label in (("off", "原片"), ("dlog_m", "D-Log M"), ("hlg", "HLG"), ("lut", "LUT")):
            b = QPushButton(label)
            b.setCheckable(True)
            b.setChecked(cs.profile == key)
            b.clicked.connect(lambda _checked, k=key: self._set_color_profile(k))
            self.prof_btns[key] = b
            prof_row.addWidget(b)
        cl.addLayout(prof_row)

        lut_row = QHBoxLayout()
        self.lut_label = QLabel(Path(cs.lut_path).name if cs.lut_path else "未加载 .cube LUT")
        self.lut_label.setObjectName("MutedText")
        self.lut_label.setToolTip(cs.lut_path)
        self.btn_load_lut = QPushButton("加载 .cube…")
        self.btn_load_lut.setStyleSheet("padding: 4px 10px;")
        lut_row.addWidget(self.lut_label, 1)
        lut_row.addWidget(self.btn_load_lut)
        cl.addLayout(lut_row)

        self.sl_lut_int = _LabeledSlider("还原 / LUT 强度", 0, 100, int(cs.lut_intensity * 100), lambda v: f"{v}%", default_value=100)
        cl.addWidget(self.sl_lut_int)
        lay.addWidget(card)

        # Software Color Grading
        card2, c2 = _make_card()
        hdr = QHBoxLayout()
        hdr.addWidget(_section_label("实时调色（替代缺失的 UVC ProcAmp）"))
        hdr.addStretch(1)
        self.btn_reset_color = QPushButton("重置")
        self.btn_reset_color.setStyleSheet("padding: 3px 9px; font-size: 11px;")
        hdr.addWidget(self.btn_reset_color)
        c2.addLayout(hdr)

        self.sl_ev = _LabeledSlider("曝光补偿 EV", -20, 20, int(round(cs.ev * 10)), lambda v: f"{v / 10.0:+.1f} EV", default_value=0)
        self.sl_bright = _LabeledSlider("亮度", -50, 50, cs.brightness, lambda v: f"{v:+d}", default_value=0)
        self.sl_contrast = _LabeledSlider("对比度", -50, 50, cs.contrast, lambda v: f"{v:+d}", default_value=0)
        self.sl_sat = _LabeledSlider("饱和度", -100, 100, cs.saturation, lambda v: f"{v:+d}", default_value=0)
        self.sl_gamma = _LabeledSlider("Gamma", 50, 200, int(round(cs.gamma * 100)), lambda v: f"{v / 100.0:.2f}", default_value=100)
        self.sl_temp = _LabeledSlider("色温（冷↔暖）", -100, 100, cs.temperature, lambda v: f"{v:+d}", default_value=0)
        self.sl_tint = _LabeledSlider("色调（绿↔品）", -100, 100, cs.tint, lambda v: f"{v:+d}", default_value=0)
        self.sl_sharp = _LabeledSlider("锐化", 0, 100, cs.sharpness, lambda v: f"{v}", default_value=0)
        for s in (self.sl_ev, self.sl_bright, self.sl_contrast, self.sl_sat, self.sl_gamma, self.sl_temp, self.sl_tint, self.sl_sharp):
            c2.addWidget(s)
        lay.addWidget(card2)

        # Monitor Aids
        card3, c3 = _make_card()
        c3.addWidget(_section_label("专业监看辅助"))
        grow = QHBoxLayout()
        grow.addWidget(QLabel("构图参考线"))
        self.grid_combo = QComboBox()
        self.grid_modes = [
            ("none", "关闭"),
            ("thirds", "九宫格 (3×3)"),
            ("golden", "黄金分割"),
            ("crosshair", "中心十字"),
            ("safe", "安全框 (90%/80%)"),
            ("vertical_9_16", "竖屏 9:16 裁切框"),
        ]
        for key, label in self.grid_modes:
            self.grid_combo.addItem(label, key)
        idx = next((i for i, (k, _) in enumerate(self.grid_modes) if k == ms.grid_mode), 0)
        self.grid_combo.setCurrentIndex(idx)
        grow.addWidget(self.grid_combo, 1)
        c3.addLayout(grow)

        self.chk_zebra = QCheckBox("斑马纹（过曝提示）")
        self.chk_zebra.setChecked(ms.zebra_enabled)
        c3.addWidget(self.chk_zebra)
        self.sl_zebra = _LabeledSlider("斑马纹阈值", 70, 100, ms.zebra_threshold, lambda v: f"{v}%", default_value=95)
        c3.addWidget(self.sl_zebra)

        self.chk_false_color = QCheckBox("伪色彩（IRE 曝光热力图）")
        self.chk_false_color.setChecked(ms.false_color)
        c3.addWidget(self.chk_false_color)

        pk_row = QHBoxLayout()
        self.chk_peaking = QCheckBox("峰值对焦")
        self.chk_peaking.setChecked(ms.focus_peaking)
        self.peaking_color_combo = QComboBox()
        for k, lbl in (("red", "红"), ("green", "绿"), ("cyan", "青")):
            self.peaking_color_combo.addItem(lbl, k)
        pk_idx = {"red": 0, "green": 1, "cyan": 2}.get(ms.peaking_color, 0)
        self.peaking_color_combo.setCurrentIndex(pk_idx)
        pk_row.addWidget(self.chk_peaking)
        pk_row.addStretch(1)
        pk_row.addWidget(self.peaking_color_combo)
        c3.addLayout(pk_row)

        sc_row = QHBoxLayout()
        self.chk_hist = QCheckBox("直方图")
        self.chk_hist.setChecked(ms.show_histogram)
        self.chk_wave = QCheckBox("波形图")
        self.chk_wave.setChecked(ms.show_waveform)
        self.chk_hud = QCheckBox("画面 HUD")
        self.chk_hud.setChecked(ms.show_hud)
        sc_row.addWidget(self.chk_hist)
        sc_row.addWidget(self.chk_wave)
        sc_row.addWidget(self.chk_hud)
        c3.addLayout(sc_row)
        lay.addWidget(card3)

        # Transform card
        card4, c4 = _make_card()
        c4.addWidget(_section_label("画面翻转与旋转"))
        trow = QHBoxLayout()
        self.btn_mirror_h = QPushButton("水平镜像")
        self.btn_mirror_h.setCheckable(True)
        self.btn_mirror_h.setChecked(cs.mirror_h)
        self.btn_flip_v = QPushButton("垂直翻转")
        self.btn_flip_v.setCheckable(True)
        self.btn_flip_v.setChecked(cs.flip_v)
        self.btn_rotate = QPushButton(f"旋转 {cs.rotate_deg}°")
        trow.addWidget(self.btn_mirror_h)
        trow.addWidget(self.btn_flip_v)
        trow.addWidget(self.btn_rotate)
        c4.addLayout(trow)
        lay.addWidget(card4)

        lay.addStretch(1)
        return w

    def _build_tracking_tab(self) -> QWidget:
        w = QWidget()
        lay = QVBoxLayout(w)
        lay.setContentsMargins(12, 12, 12, 14)
        lay.setSpacing(10)

        ts = self.settings.tracking

        # Primary: PC-side arbitrary object & face tracking driving physical gimbal
        card, cl = _make_card()
        cl.addWidget(_section_label("电脑端物体追踪（发起即可跟拍）"))
        info = QLabel("在预览画面上鼠标框选任意物体/产品/人，或按住 Shift + 左键拖拽，即可平滑驱动 Pocket 3 实体云台跟踪。Esc 取消。")
        info.setWordWrap(True)
        info.setObjectName("MutedText")
        cl.addWidget(info)

        self.track_status_lbl = QLabel("状态：待命")
        self.track_status_lbl.setStyleSheet(
            "background: #131721; color: #96A1B5; border-radius: 6px; padding: 5px 8px; font-size: 11px; font-weight: 600;"
        )
        cl.addWidget(self.track_status_lbl)

        act_row = QHBoxLayout()
        act_row.setSpacing(6)
        self.btn_box_select = QPushButton("框选目标")
        self.btn_box_select.setObjectName("AccentBtn")
        self.btn_box_select.setCheckable(True)
        self.btn_box_select.setMinimumHeight(34)
        self.btn_track_toggle = QPushButton("锁人脸")
        self.btn_track_toggle.setCheckable(True)
        self.btn_track_toggle.setMinimumHeight(34)
        self.btn_track_stop = QPushButton("停止")
        self.btn_track_stop.setObjectName("DangerBtn")
        self.btn_track_stop.setMinimumHeight(34)
        act_row.addWidget(self.btn_box_select, 2)
        act_row.addWidget(self.btn_track_toggle, 1)
        act_row.addWidget(self.btn_track_stop, 1)
        cl.addLayout(act_row)

        algo_row = QHBoxLayout()
        algo_row.addWidget(QLabel("跟踪算法"))
        self.algo_combo = QComboBox()
        self.algo_combo.addItem("CSRT（高精度 · 推荐）", "csrt")
        self.algo_combo.addItem("KCF（高速 · 低占用）", "kcf")
        self.algo_combo.setCurrentIndex(1 if ts.algorithm == "kcf" else 0)
        algo_row.addWidget(self.algo_combo, 1)
        cl.addLayout(algo_row)

        cl.addWidget(_section_label("构图偏移"))
        frow = QHBoxLayout()
        self.frame_btns: Dict[str, QPushButton] = {}
        for k, lbl in (("left", "左三分"), ("center", "居中"), ("right", "右三分")):
            b = QPushButton(lbl)
            b.setCheckable(True)
            b.setChecked(ts.framing == k)
            b.clicked.connect(lambda _c, key=k: self._set_framing(key))
            self.frame_btns[k] = b
            frow.addWidget(b)
        cl.addLayout(frow)

        self.sl_target_y = _LabeledSlider("纵向目标位置（物体）", 20, 80, int(round(ts.target_y * 100)), lambda v: f"{v}%", default_value=50)
        self.sl_headroom = _LabeledSlider("头顶位置（人脸）", 20, 55, int(round(ts.headroom * 100)), lambda v: f"{v}%", default_value=36)
        self.sl_track_sens = _LabeledSlider("追踪灵敏度", 30, 220, int(round(ts.sensitivity * 100)), lambda v: f"{v / 100.0:.2f}×", default_value=100)
        self.sl_track_dz = _LabeledSlider("稳定死区", 2, 15, int(round(ts.deadzone * 100)), lambda v: f"{v}%", default_value=6)
        for s in (self.sl_target_y, self.sl_headroom, self.sl_track_sens, self.sl_track_dz):
            cl.addWidget(s)

        self.chk_auto_zoom = QCheckBox("自动微调变焦保持目标大小")
        self.chk_auto_zoom.setChecked(ts.auto_zoom)
        cl.addWidget(self.chk_auto_zoom)
        lay.addWidget(card)

        # Alternative: On-Camera ActiveTrack Co-op Mode
        coop_card, coop_l = _make_card()
        coop_l.addWidget(_section_label("机内 ActiveTrack 协同（机身触屏触发）"))
        coop_info = QLabel(
            "若想用机身内置算法：先在 Pocket 3 触屏上双击目标，再开启下方协同模式。"
            "电脑端会自动让出三轴控制并实时同步当前姿态，退出时无缝接续。"
        )
        coop_info.setWordWrap(True)
        coop_info.setObjectName("MutedText")
        coop_l.addWidget(coop_info)

        coop_row = QHBoxLayout()
        self.btn_coop_toggle = QPushButton("开启机内跟随协同")
        self.btn_coop_toggle.setCheckable(True)
        self.btn_coop_toggle.setMinimumHeight(34)
        self.btn_sync_pose = QPushButton("同步姿态")
        self.btn_sync_pose.setToolTip("立即从 Pocket 3 读取当前云台真实角度")
        coop_row.addWidget(self.btn_coop_toggle, 1)
        coop_row.addWidget(self.btn_sync_pose)
        coop_l.addLayout(coop_row)
        lay.addWidget(coop_card)

        lay.addStretch(1)
        return w

    def _build_output_tab(self) -> QWidget:
        w = QWidget()
        lay = QVBoxLayout(w)
        lay.setContentsMargins(12, 12, 12, 14)
        lay.setSpacing(10)

        rs = self.settings.recording

        # Audio card
        card_a, ca = _make_card()
        ca.addWidget(_section_label("音频监看（支持直连 DJI Mic 2）"))
        self.audio_combo = QComboBox()
        ca.addWidget(self.audio_combo)
        self.audio_meter = StereoAudioMeter()
        ca.addWidget(self.audio_meter)

        arow = QHBoxLayout()
        self.sl_audio_vol = _LabeledSlider("系统输入音量", 0, 100, 90, lambda v: f"{v}%", default_value=90)
        self.btn_audio_mute = QPushButton("静音")
        self.btn_audio_mute.setCheckable(True)
        arow.addWidget(self.sl_audio_vol, 1)
        arow.addWidget(self.btn_audio_mute)
        ca.addLayout(arow)
        lay.addWidget(card_a)

        # Recording card
        card_r, cr = _make_card()
        cr.addWidget(_section_label("本地视频录制（FFmpeg H.264 / AAC）"))
        dir_row = QHBoxLayout()
        self.rec_dir_edit = QLineEdit(rs.record_dir)
        btn_rec_browse = QPushButton("浏览")
        btn_rec_browse.clicked.connect(self._browse_record_dir)
        btn_rec_open = QPushButton("打开")
        btn_rec_open.clicked.connect(lambda: self._open_folder(self.rec_dir_edit.text()))
        dir_row.addWidget(self.rec_dir_edit, 1)
        dir_row.addWidget(btn_rec_browse)
        dir_row.addWidget(btn_rec_open)
        cr.addLayout(dir_row)

        fmt_row = QHBoxLayout()
        fmt_row.addWidget(QLabel("封装格式"))
        self.rec_container_combo = QComboBox()
        self.rec_container_combo.addItem("MP4 (推荐)", "mp4")
        self.rec_container_combo.addItem("MKV (抗中断)", "mkv")
        self.rec_container_combo.setCurrentIndex(1 if rs.container == "mkv" else 0)
        fmt_row.addWidget(self.rec_container_combo, 1)
        cr.addLayout(fmt_row)

        self.sl_bitrate = _LabeledSlider("录像码率", 6, 50, rs.video_bitrate_mbps, lambda v: f"{v} Mbps", default_value=16)
        cr.addWidget(self.sl_bitrate)

        self.chk_rec_color = QCheckBox("录制时写入实时调色与 LUT")
        self.chk_rec_color.setChecked(rs.apply_color_to_record)
        self.chk_rec_audio = QCheckBox("同步录制选中的麦克风音频")
        self.chk_rec_audio.setChecked(rs.record_audio)
        cr.addWidget(self.chk_rec_color)
        cr.addWidget(self.chk_rec_audio)
        lay.addWidget(card_r)

        # Snapshot card
        card_s, cs_lay = _make_card()
        cs_lay.addWidget(_section_label("截图保存"))
        sdir_row = QHBoxLayout()
        self.snap_dir_edit = QLineEdit(rs.snapshot_dir)
        btn_snap_browse = QPushButton("浏览")
        btn_snap_browse.clicked.connect(self._browse_snapshot_dir)
        btn_snap_open = QPushButton("打开")
        btn_snap_open.clicked.connect(lambda: self._open_folder(self.snap_dir_edit.text()))
        sdir_row.addWidget(self.snap_dir_edit, 1)
        sdir_row.addWidget(btn_snap_browse)
        sdir_row.addWidget(btn_snap_open)
        cs_lay.addLayout(sdir_row)

        sfmt_row = QHBoxLayout()
        sfmt_row.addWidget(QLabel("截图格式"))
        self.snap_fmt_combo = QComboBox()
        self.snap_fmt_combo.addItem("PNG（无损）", "png")
        self.snap_fmt_combo.addItem("JPG（轻量）", "jpg")
        self.snap_fmt_combo.setCurrentIndex(1 if rs.snapshot_format == "jpg" else 0)
        sfmt_row.addWidget(self.snap_fmt_combo, 1)
        cs_lay.addLayout(sfmt_row)

        stimer_row = QHBoxLayout()
        stimer_row.addWidget(QLabel("拍照倒计时"))
        self.snap_timer_combo = QComboBox()
        for sec, lbl in ((0, "关闭（立即拍照）"), (3, "3 秒"), (5, "5 秒"), (10, "10 秒")):
            self.snap_timer_combo.addItem(lbl, sec)
        t_idx = {0: 0, 3: 1, 5: 2, 10: 3}.get(int(rs.snapshot_timer_sec), 0)
        self.snap_timer_combo.setCurrentIndex(t_idx)
        stimer_row.addWidget(self.snap_timer_combo, 1)
        cs_lay.addLayout(stimer_row)
        lay.addWidget(card_s)

        # Virtual Camera card
        card_v, cv_lay = _make_card()
        cv_lay.addWidget(_section_label("虚拟摄像头输出（替代 OBS 推流源）"))
        vnote = QLabel("将调色、LUT、翻转后的实时画面输出到 OBS Virtual Camera，供腾讯会议、Zoom、Discord、直播伴侣直接调用。")
        vnote.setWordWrap(True)
        vnote.setObjectName("MutedText")
        cv_lay.addWidget(vnote)
        self.btn_vcam = QPushButton("开启虚拟摄像头输出")
        self.btn_vcam.setCheckable(True)
        self.btn_vcam.setEnabled(VirtualCameraOutput.is_available())
        if not VirtualCameraOutput.is_available():
            self.btn_vcam.setText("未安装 pyvirtualcam")
        cv_lay.addWidget(self.btn_vcam)
        lay.addWidget(card_v)

        lay.addStretch(1)
        return w

    def _build_bottom_bar(self) -> QWidget:
        bar = QWidget()
        bar.setObjectName("BottomBar")
        bar.setFixedHeight(28)
        lay = QHBoxLayout(bar)
        lay.setContentsMargins(14, 2, 14, 2)
        self.status_text = QLabel("正在初始化 Pocket 3 USB 引擎…")
        self.status_text.setObjectName("MutedText")
        lay.addWidget(self.status_text, 1)
        hints = QLabel("快捷键：WASD/方向键 云台 · Q/E 滚转 · R/F 变焦 · C 回中 · Space 录像 · P 截图 · G 参考线 · M 静音")
        hints.setObjectName("MutedText")
        lay.addWidget(hints)
        return bar

    # ------------------------------------------------------------------ Signals
    def _wire_signals(self) -> None:
        # Bridge
        self.bridge.pose_updated.connect(self._on_pose_updated)
        self.bridge.audio_meter.connect(self._on_audio_meter)
        self.bridge.device_lost.connect(self._on_device_lost)
        self.bridge.bridge_error.connect(lambda m: self._set_status(m, toast=True))

        # Capture
        self.capture.started.connect(self._on_capture_started)
        self.capture.first_frame_ready.connect(self._on_capture_first_frame)
        self.capture.retrying.connect(self._on_capture_retrying)
        self.capture.stats_updated.connect(self._on_capture_stats)
        self.capture.error.connect(self._on_capture_error)

        # Recorder
        self.recorder.state_changed.connect(self._on_record_state_changed)
        self.recorder.error.connect(lambda m: self._set_status(m, toast=True))

        # Top bar
        self.btn_reconnect.clicked.connect(self._reconnect_all)
        self.res_combo.currentIndexChanged.connect(self._on_res_changed)
        self.fps_combo.currentIndexChanged.connect(self._on_fps_changed)
        self.codec_combo.currentIndexChanged.connect(self._on_codec_changed)
        self.btn_caps.clicked.connect(self._show_capabilities)
        self.btn_pip.toggled.connect(self._toggle_pip)
        self.btn_toggle_panel.toggled.connect(lambda on: self.inspector.setVisible(on))

        # PiP
        self.pip.closed_pip.connect(lambda: self.btn_pip.setChecked(False))
        self.pip.recenter_requested.connect(self._recenter)
        self.pip.zoom_step.connect(self._step_zoom)

        # Canvas
        self.canvas.drag_gimbal.connect(self._on_canvas_drag)
        self.canvas.drag_released.connect(self._on_canvas_drag_release)
        self.canvas.wheel_zoom.connect(lambda d: self._step_zoom(d * 12))
        self.canvas.double_clicked.connect(self._recenter)
        self.canvas.point_selected.connect(self._on_canvas_point)
        self.canvas.roi_selected.connect(self._on_canvas_roi_selected)

        # Floating action pill
        self.pill_recenter.clicked.connect(self._recenter)
        self.pill_flip.clicked.connect(self._selfie_flip)
        self.pill_box_track.toggled.connect(self._on_box_pill_toggled)
        self.pill_track.toggled.connect(self._set_coop_tracking)
        self.pill_timer.clicked.connect(self._cycle_snapshot_timer)
        self.btn_snapshot.clicked.connect(self._on_shutter_pressed)
        self.btn_record.clicked.connect(self._toggle_recording)
        self.pill_mute.toggled.connect(self._set_audio_muted)
        self.pill_vcam.toggled.connect(self._set_vcam_enabled)
        self.pill_mirror.toggled.connect(self._set_mirror_h)
        self.pill_grid.clicked.connect(self._cycle_grid)

        # Gimbal tab
        self.btn_toggle_joystick.toggled.connect(self._toggle_joystick_panel)
        self.joystick.vector_changed.connect(self._on_joystick_vector)
        self.joystick.released.connect(self._on_joystick_release)
        self.btn_g_recenter.clicked.connect(self._recenter)
        self.btn_g_flip.clicked.connect(self._selfie_flip)
        self.btn_g_roll0.clicked.connect(lambda: self.bridge.move_to(speed=120.0, roll=0))
        self.btn_g_zoom1.clicked.connect(lambda: self.bridge.move_to(speed=220.0, zoom=100))
        self.btn_save_preset.clicked.connect(self._save_current_preset)

        for axis, sl in (("pan", self.sl_pan), ("tilt", self.sl_tilt), ("roll", self.sl_roll), ("zoom", self.sl_zoom)):
            sl.slider.sliderPressed.connect(lambda a=axis: self._user_dragging_axis.__setitem__(a, True))
            sl.slider.sliderReleased.connect(lambda a=axis: self._user_dragging_axis.__setitem__(a, False))
            sl.value_changed.connect(lambda v, a=axis: self._on_axis_slider(a, v))
            sl.reset_requested.connect(lambda dv, a=axis, s=sl: self._on_axis_reset(a, dv, s))
        self.sl_speed.value_changed.connect(self._on_speed_changed)
        self.btn_invert_drag.clicked.connect(self._toggle_invert_drag_both)
        self.chk_invert_x.toggled.connect(lambda on: self._set_invert_drag(x=on))
        self.chk_invert_y.toggled.connect(lambda on: self._set_invert_drag(y=on))
        self.chk_drag_indicator.toggled.connect(self._set_show_drag_indicator)
        for sl in (
            self.sl_speed, self.sl_lut_int, self.sl_ev, self.sl_bright, self.sl_contrast,
            self.sl_sat, self.sl_gamma, self.sl_temp, self.sl_tint, self.sl_sharp,
            self.sl_zebra, self.sl_target_y, self.sl_headroom, self.sl_track_sens,
            self.sl_track_dz, self.sl_audio_vol, self.sl_bitrate,
        ):
            sl.reset_requested.connect(lambda dv, s=sl: self._set_status(f"已恢复默认：{s._title_text} → {s._fmt(dv)}", toast=True))

        # Image tab
        self.btn_load_lut.clicked.connect(self._choose_lut_file)
        self.btn_reset_color.clicked.connect(self._reset_color_grading)
        self.sl_lut_int.value_changed.connect(lambda v: self._update_color(lut_intensity=v / 100.0))
        self.sl_ev.value_changed.connect(lambda v: self._update_color(ev=v / 10.0))
        self.sl_bright.value_changed.connect(lambda v: self._update_color(brightness=v))
        self.sl_contrast.value_changed.connect(lambda v: self._update_color(contrast=v))
        self.sl_sat.value_changed.connect(lambda v: self._update_color(saturation=v))
        self.sl_gamma.value_changed.connect(lambda v: self._update_color(gamma=v / 100.0))
        self.sl_temp.value_changed.connect(lambda v: self._update_color(temperature=v))
        self.sl_tint.value_changed.connect(lambda v: self._update_color(tint=v))
        self.sl_sharp.value_changed.connect(lambda v: self._update_color(sharpness=v))

        self.grid_combo.currentIndexChanged.connect(self._on_grid_combo)
        self.chk_zebra.toggled.connect(lambda on: self._update_monitor(zebra_enabled=on))
        self.sl_zebra.value_changed.connect(lambda v: self._update_monitor(zebra_threshold=v))
        self.chk_false_color.toggled.connect(lambda on: self._update_monitor(false_color=on))
        self.chk_peaking.toggled.connect(lambda on: self._update_monitor(focus_peaking=on))
        self.peaking_color_combo.currentIndexChanged.connect(
            lambda _i: self._update_monitor(peaking_color=self.peaking_color_combo.currentData())
        )
        self.chk_hist.toggled.connect(self._on_scope_toggled)
        self.chk_wave.toggled.connect(self._on_scope_toggled)
        self.chk_hud.toggled.connect(lambda on: self._update_monitor(show_hud=on))

        self.btn_mirror_h.toggled.connect(self._set_mirror_h)
        self.btn_flip_v.toggled.connect(lambda on: self._update_color(flip_v=on))
        self.btn_rotate.clicked.connect(self._cycle_rotate)

        # Tracking tab
        self.btn_box_select.toggled.connect(self._set_box_select_mode)
        self.btn_track_toggle.toggled.connect(self._set_face_tracking_enabled)
        self.btn_track_stop.clicked.connect(self._stop_pc_tracking)
        self.algo_combo.currentIndexChanged.connect(
            lambda _i: self._update_tracking(algorithm=self.algo_combo.currentData())
        )
        self.btn_coop_toggle.toggled.connect(self._set_coop_tracking)
        self.btn_sync_pose.clicked.connect(self._sync_pose_now)
        self.sl_target_y.value_changed.connect(lambda v: self._update_tracking(target_y=v / 100.0))
        self.sl_headroom.value_changed.connect(lambda v: self._update_tracking(headroom=v / 100.0))
        self.sl_track_sens.value_changed.connect(lambda v: self._update_tracking(sensitivity=v / 100.0))
        self.sl_track_dz.value_changed.connect(lambda v: self._update_tracking(deadzone=v / 100.0))
        self.chk_auto_zoom.toggled.connect(lambda on: self._update_tracking(auto_zoom=on))

        # Output tab
        self.audio_combo.currentIndexChanged.connect(self._on_audio_device_changed)
        self.sl_audio_vol.value_changed.connect(lambda v: self.bridge.set_audio_volume(v / 100.0))
        self.btn_audio_mute.toggled.connect(self._set_audio_muted)
        self.btn_vcam.toggled.connect(self._set_vcam_enabled)
        self.rec_container_combo.currentIndexChanged.connect(self._save_recording_prefs)
        self.sl_bitrate.value_changed.connect(self._save_recording_prefs)
        self.chk_rec_color.toggled.connect(self._save_recording_prefs)
        self.chk_rec_audio.toggled.connect(self._save_recording_prefs)
        self.snap_fmt_combo.currentIndexChanged.connect(self._save_recording_prefs)
        self.snap_timer_combo.currentIndexChanged.connect(self._on_snap_timer_combo)
        self.rec_dir_edit.editingFinished.connect(self._save_recording_prefs)
        self.snap_dir_edit.editingFinished.connect(self._save_recording_prefs)

    # ------------------------------------------------------------------ Lifecycle & Connect
    def _bootstrap(self) -> None:
        if not self.bridge.start():
            self.canvas.clear_frame("原生桥接程序 PocketBridge.exe 启动失败")
            return
        self._reconnect_all()

    def _reconnect_all(self) -> None:
        self._set_status("正在扫描 Osmo Pocket 3 USB 设备…")
        self.capture.stop()
        devs = self.bridge.list_devices(include_formats=True)
        if not devs.get("ok"):
            self._set_connected_ui(False)
            self._set_status(str(devs.get("error", "扫描设备失败")))
            return

        self._video_devices = list(devs.get("video") or [])
        self._audio_devices = list(devs.get("audio") or [])

        # Populate audio device list
        self.audio_combo.blockSignals(True)
        self.audio_combo.clear()
        chosen_audio_idx = 0
        for i, ad in enumerate(self._audio_devices):
            name = ad.get("name", "")
            self.audio_combo.addItem(name, ad.get("id", ""))
            if self.settings.preferred_audio_device and name == self.settings.preferred_audio_device:
                chosen_audio_idx = i
            elif not self.settings.preferred_audio_device and ad.get("isPocket3"):
                chosen_audio_idx = i
        if self._audio_devices:
            self.audio_combo.setCurrentIndex(chosen_audio_idx)
        self.audio_combo.blockSignals(False)

        # Pick Pocket 3 video device
        target_v = next((d for d in self._video_devices if d.get("isPocket3")), None)
        if target_v is None and self.settings.preferred_video_device:
            target_v = next((d for d in self._video_devices if d.get("name") == self.settings.preferred_video_device), None)
        if target_v is None:
            target_v = next((d for d in self._video_devices if d.get("isDji")), None)

        if target_v is None:
            self._set_connected_ui(False)
            self.canvas.clear_frame(
                "未检测到 Osmo Pocket 3\n请使用数据线连接电脑，并在相机屏幕上选择「Webcam 网络摄像头」模式后点击右上角「重连」"
            )
            self._set_status("未检测到 Osmo Pocket 3")
            return

        self._current_video_device = target_v
        probe = self.bridge.connect_video(target_v.get("path") or target_v.get("name") or "")
        self._probe_data = probe
        if not probe.get("ok"):
            self._set_connected_ui(False)
            self.canvas.clear_frame(str(probe.get("error", "连接 Pocket 3 控制接口失败")))
            self._set_status(str(probe.get("error", "连接失败")))
            return

        # Apply probed axis ranges and current values
        axes = probe.get("axes") or {}
        for name, sl in (("pan", self.sl_pan), ("tilt", self.sl_tilt), ("roll", self.sl_roll), ("zoom", self.sl_zoom)):
            a = axes.get(name) or {}
            if a.get("supported"):
                mn, mx, cur = int(a["min"]), int(a["max"]), int(a["current"])
                self._axes_range[name] = (mn, mx)
                self._axes_state[name] = cur
                sl.set_range_silent(mn, mx)
                sl.set_default_value(int(a.get("default", 100 if name == "zoom" else 0)))
                sl.set_value_silent(cur)
                sl.setEnabled(True)
            else:
                sl.setEnabled(False)
        self._refresh_pose_readout()

        # Populate formats combo
        self._populate_formats(probe.get("formats") or [])

        # Connect audio endpoint for WASAPI meter/volume
        if self._audio_devices:
            self._connect_selected_audio()

        if self._camera_tracking_coop:
            self.bridge.set_poll(True)

        self._set_connected_ui(True, target_v.get("name", "OsmoPocket3"))
        self._start_selected_capture()
        if not self._render_timer.isActive():
            self._render_timer.start()

    @staticmethod
    def _zoom_max_for_resolution(w: int, h: int, hw_max: int = 400) -> int:
        """Pocket 3 firmware limits zoom by resolution: 4K=2x, 2.7K=3x, 1080P/720P=4x."""
        long_side = max(int(w), int(h))
        if long_side >= 3840:
            cap = 200
        elif long_side >= 2560:
            cap = 300
        else:
            cap = 400
        return min(int(hw_max), cap)

    def _apply_zoom_limit_for_resolution(self, w: int, h: int) -> None:
        hw_zoom = (self._probe_data.get("axes") or {}).get("zoom") or {}
        hw_min = int(hw_zoom.get("min", 100))
        hw_max = int(hw_zoom.get("max", 400))
        eff_max = max(hw_min, self._zoom_max_for_resolution(w, h, hw_max))
        self._axes_range["zoom"] = (hw_min, eff_max)
        self.sl_zoom.set_range_silent(hw_min, eff_max)
        self.sl_zoom.set_title(f"变焦 Zoom（上限 {eff_max / 100.0:.1f}×）")
        cur = self._axes_state.get("zoom", hw_min)
        if cur > eff_max:
            cur = eff_max
            self._axes_state["zoom"] = cur
            self._refresh_pose_readout()
        self.sl_zoom.set_value_silent(cur)
        if self._connected:
            res = self.bridge.set_zoom_max(eff_max)
            axes = res.get("axes")
            if isinstance(axes, dict) and "zoom" in axes:
                self._axes_state["zoom"] = int(axes["zoom"])
                self.sl_zoom.set_value_silent(int(axes["zoom"]))
                self._refresh_pose_readout()

    @staticmethod
    def _resolution_label(w: int, h: int) -> str:
        long_side = max(w, h)
        if long_side >= 3840:
            tier = "4K"
        elif long_side >= 2560:
            tier = "2.7K"
        elif long_side >= 1920:
            tier = "1080P"
        elif long_side >= 1280:
            tier = "720P"
        else:
            tier = f"{w}×{h}"
        if h > w:
            return f"{tier} 竖屏 ({w}×{h})"
        return f"{tier} ({w}×{h})"

    def _populate_formats(self, formats: List[Dict[str, Any]]) -> None:
        tree: Dict[tuple[int, int], Dict[int, List[str]]] = {}
        for fmt in formats:
            w = int(fmt.get("width", 0))
            h = int(fmt.get("height", 0))
            codec = str(fmt.get("codec", "MJPG")).upper()
            max_fps = int(fmt.get("maxFps", 30))
            if w <= 0 or h <= 0:
                continue
            fps_map = tree.setdefault((w, h), {})
            fps_list = [30, 60] if max_fps >= 60 else [30]
            for fps in fps_list:
                codecs = fps_map.setdefault(fps, [])
                if codec not in codecs:
                    codecs.append(codec)

        # Sort codecs with MJPG first (more stable default on USB 2.0/3.0), then H264
        for fps_map in tree.values():
            for fps in fps_map:
                fps_map[fps].sort(key=lambda c: (0 if c == "MJPG" else 1, c))

        self._format_tree = tree
        landscape = sorted([k for k in tree if k[1] <= k[0]], key=lambda k: (-k[0], -k[1]))
        portrait = sorted([k for k in tree if k[1] > k[0]], key=lambda k: (-k[1], -k[0]))

        self.res_combo.blockSignals(True)
        self.res_combo.clear()
        for k in landscape:
            self.res_combo.addItem(self._resolution_label(k[0], k[1]), k)
        if landscape and portrait:
            self.res_combo.insertSeparator(self.res_combo.count())
        for k in portrait:
            self.res_combo.addItem(self._resolution_label(k[0], k[1]), k)

        pref_key = (int(self.settings.preferred_width), int(self.settings.preferred_height))
        chosen_idx = -1
        for i in range(self.res_combo.count()):
            if self.res_combo.itemData(i) == pref_key:
                chosen_idx = i
                break
        if chosen_idx < 0:
            for i in range(self.res_combo.count()):
                if self.res_combo.itemData(i) is not None:
                    chosen_idx = i
                    break
        if chosen_idx >= 0:
            self.res_combo.setCurrentIndex(chosen_idx)
        self.res_combo.blockSignals(False)

        self._sync_fps_and_codec_combos(
            prefer_fps=int(self.settings.preferred_fps),
            prefer_codec=self.settings.preferred_codec.upper(),
        )

    def _sync_fps_and_codec_combos(self, prefer_fps: int, prefer_codec: str) -> None:
        res = self.res_combo.currentData()
        self.fps_combo.blockSignals(True)
        self.fps_combo.clear()
        self.codec_combo.blockSignals(True)
        self.codec_combo.clear()

        if not res or res not in self._format_tree:
            self.fps_combo.setEnabled(False)
            self.codec_combo.setEnabled(False)
            self.fps_combo.blockSignals(False)
            self.codec_combo.blockSignals(False)
            return

        fps_map = self._format_tree[res]
        fps_values = sorted(fps_map.keys())
        fps_idx = 0
        for i, fps in enumerate(fps_values):
            self.fps_combo.addItem(f"{fps}fps", fps)
            if fps == prefer_fps:
                fps_idx = i
        self.fps_combo.setCurrentIndex(fps_idx)
        self.fps_combo.setEnabled(len(fps_values) > 1)
        if 60 in fps_values and res[0] >= 3840:
            self.fps_combo.setToolTip("4K 60fps 仅支持 H264，建议配合高速 USB 数据线")
        else:
            self.fps_combo.setToolTip("选择当前分辨率支持的帧率")
        self.fps_combo.blockSignals(False)

        sel_fps = int(self.fps_combo.currentData())
        codecs = fps_map.get(sel_fps, [])
        c_idx = 0
        for i, c in enumerate(codecs):
            self.codec_combo.addItem(c, c)
            if c == prefer_codec:
                c_idx = i
        self.codec_combo.setCurrentIndex(c_idx)
        self.codec_combo.setEnabled(len(codecs) > 1)
        self.codec_combo.blockSignals(False)

    def _on_res_changed(self, _idx: int) -> None:
        res = self.res_combo.currentData()
        if not res:
            return
        self._sync_fps_and_codec_combos(
            prefer_fps=int(self.settings.preferred_fps),
            prefer_codec=self.settings.preferred_codec.upper(),
        )
        self._apply_format_change()

    def _on_fps_changed(self, _idx: int) -> None:
        res = self.res_combo.currentData()
        sel_fps = self.fps_combo.currentData()
        if not res or sel_fps is None or res not in self._format_tree:
            return
        codecs = self._format_tree[res].get(int(sel_fps), [])
        self.codec_combo.blockSignals(True)
        self.codec_combo.clear()
        c_idx = 0
        for i, c in enumerate(codecs):
            self.codec_combo.addItem(c, c)
            if c == self.settings.preferred_codec.upper():
                c_idx = i
        if codecs:
            self.codec_combo.setCurrentIndex(c_idx)
        self.codec_combo.setEnabled(len(codecs) > 1)
        self.codec_combo.blockSignals(False)
        self._apply_format_change()

    def _on_codec_changed(self, _idx: int) -> None:
        self._apply_format_change()

    def _apply_format_change(self) -> None:
        if self._connected:
            if self.recorder.is_recording:
                self.recorder.stop()
            self._start_selected_capture()

    def _set_format_controls_enabled(self, enabled: bool) -> None:
        if not enabled:
            self.res_combo.setEnabled(False)
            self.fps_combo.setEnabled(False)
            self.codec_combo.setEnabled(False)
            return
        res = self.res_combo.currentData()
        self.res_combo.setEnabled(bool(self._format_tree))
        if res and res in self._format_tree:
            fps_map = self._format_tree[res]
            self.fps_combo.setEnabled(len(fps_map) > 1)
            sel_fps = self.fps_combo.currentData()
            codecs = fps_map.get(int(sel_fps), []) if sel_fps is not None else []
            self.codec_combo.setEnabled(len(codecs) > 1)
        else:
            self.fps_combo.setEnabled(False)
            self.codec_combo.setEnabled(False)

    def _select_format_combos_silent(self, cfg: CaptureConfig) -> None:
        res_key = (int(cfg.width), int(cfg.height))
        self.res_combo.blockSignals(True)
        for i in range(self.res_combo.count()):
            if self.res_combo.itemData(i) == res_key:
                self.res_combo.setCurrentIndex(i)
                break
        self.res_combo.blockSignals(False)
        self._sync_fps_and_codec_combos(prefer_fps=int(cfg.fps), prefer_codec=cfg.codec.upper())

    def _format_display_text(self, cfg: CaptureConfig) -> str:
        return f"{self._resolution_label(cfg.width, cfg.height)} · {cfg.fps}fps · {cfg.codec.upper()}"

    def _start_selected_capture(self, explicit_cfg: Optional[CaptureConfig] = None, is_fallback: bool = False) -> None:
        if explicit_cfg is not None:
            cfg = explicit_cfg
            self._select_format_combos_silent(cfg)
        else:
            res = self.res_combo.currentData()
            fps = self.fps_combo.currentData()
            codec = self.codec_combo.currentData()
            if not res or fps is None or not codec:
                return
            w, h = int(res[0]), int(res[1])
            cfg = CaptureConfig(
                device_name=self._current_video_device.get("name", "OsmoPocket3"),
                device_path=self._current_video_device.get("path", ""),
                codec=str(codec),
                width=w,
                height=h,
                fps=int(fps),
            )
            self._fallback_attempted = False

        self.settings.preferred_codec = cfg.codec
        self.settings.preferred_width = cfg.width
        self.settings.preferred_height = cfg.height
        self.settings.preferred_fps = cfg.fps
        save_settings(self.settings)

        self._pending_cfg = cfg
        self._switching_format = True
        self._last_frame_seq = -1
        self._apply_zoom_limit_for_resolution(cfg.width, cfg.height)
        self._set_format_controls_enabled(False)
        label = self._format_display_text(cfg)
        if is_fallback:
            title = f"正在恢复至 {label}"
            sub = "新规格暂时不可用，已自动退回上一可用规格…"
        elif self._last_good_cfg is not None:
            title = f"正在切换至 {label}"
            sub = "正在释放上一路视频流并重新协商 USB…"
        else:
            title = f"正在连接 {label}"
            sub = "正在等待 Pocket 3 输出首帧画面…"
        self.canvas.set_loading(True, title, sub, attempt=1, max_attempts=4)
        self._set_status(title + "…")
        self._switch_watchdog.start()
        self.capture.start(cfg)

    def _connect_selected_audio(self) -> None:
        idx = self.audio_combo.currentIndex()
        if idx < 0:
            return
        name = self.audio_combo.currentText()
        dev_id = self.audio_combo.currentData() or ""
        self._current_audio_name = name
        self.settings.preferred_audio_device = name
        res = self.bridge.connect_audio(dev_id or name)
        if res.get("ok"):
            self.sl_audio_vol.set_value_silent(int(round(float(res.get("volume", 1.0)) * 100)))
            muted = bool(res.get("muted", False))
            self._sync_mute_buttons(muted)

    def _check_hotplug(self) -> None:
        if self._connected:
            return
        devs = self.bridge.list_devices(include_formats=False)
        if not devs.get("ok"):
            return
        vlist = devs.get("video") or []
        if any(d.get("isPocket3") for d in vlist):
            self._hotplug_timer.stop()
            self._set_status("检测到 Osmo Pocket 3 重新接入，正在自动连接…", toast=True)
            self._reconnect_all()

    def _set_connected_ui(self, connected: bool, name: str = "") -> None:
        self._connected = connected
        if connected:
            self._hotplug_timer.stop()
            self.status_pill.setText("● 已连接")
            self.status_pill.setToolTip(f"{name} 已连接 (USB)")
            self.status_pill.setObjectName("StatusPillOk")
        else:
            if not self._hotplug_timer.isActive():
                self._hotplug_timer.start()
            self.status_pill.setText("● 未连接")
            self.status_pill.setToolTip("未检测到 Osmo Pocket 3")
            self.status_pill.setObjectName("StatusPillOff")
        self.status_pill.style().unpolish(self.status_pill)
        self.status_pill.style().polish(self.status_pill)
        self.status_pill.updateGeometry()

    @staticmethod
    def _downscale_for_preview(bgr: np.ndarray, max_dim: int = 1280) -> np.ndarray:
        h, w = bgr.shape[:2]
        long_side = max(h, w)
        if long_side <= max_dim:
            return bgr
        scale = max_dim / float(long_side)
        nw = max(2, int(round(w * scale)))
        nh = max(2, int(round(h * scale)))
        return cv2.resize(bgr, (nw, nh), interpolation=cv2.INTER_LINEAR)

    # ------------------------------------------------------------------ Render Loop
    def _on_render_tick(self) -> None:
        if self.recorder.is_recording:
            secs = int(self.recorder.elapsed_seconds)
            rec_txt = f"{secs // 60:02d}:{secs % 60:02d}"
            self.rec_top_badge.setText(f"● REC {rec_txt}")
            self.canvas.set_recording(True, rec_txt)
        else:
            self.canvas.set_recording(False)

        raw, seq, _ts = self.capture.get_latest_frame(self._last_frame_seq)
        if raw is None:
            return
        self._last_frame_seq = seq
        self._last_raw_frame = raw

        raw_h, raw_w = raw.shape[:2]
        if self.settings.color.rotate_deg in (90, 270):
            full_w, full_h = raw_h, raw_w
        else:
            full_w, full_h = raw_w, raw_h

        need_full = self.recorder.is_recording or self.vcam.is_active
        if need_full:
            # Compute full native resolution only when recording or virtual camera needs it
            processed_full = self.color.process(raw, self.settings.color, apply_transform=True)
            if self.recorder.is_recording:
                rec_frame = (
                    processed_full
                    if self.settings.recording.apply_color_to_record
                    else self.color.apply_transform(raw, self.settings.color)
                )
                self.recorder.push_frame(rec_frame)
            if self.vcam.is_active:
                self.vcam.send(processed_full)
            preview_proc = self._downscale_for_preview(processed_full, 1280)
        else:
            # Fast path: downscale 4K -> <=1280px BEFORE grading, tracking, overlays, scopes & Qt RGB copy
            preview_src = self._downscale_for_preview(raw, 1280)
            preview_proc = self.color.process(preview_src, self.settings.color, apply_transform=True)

        self._last_display_frame = preview_proc

        # PC-side tracking (CSRT runs every 2nd frame ~15Hz; KCF runs every frame ~30Hz)
        if self.settings.tracking.enabled:
            self._track_tick += 1
            step = 1 if (self.settings.tracking.mode == "object" and self.settings.tracking.algorithm == "kcf") else 2
            if self._track_tick % step == 0:
                res = self.tracker.update(preview_proc, self.settings.tracking)
                self._last_track_box = res.box
                self._last_track_state = res.state
                self._last_track_label = res.label
                self._last_track_target = res.target_norm
                self._update_track_status_badge(res.state, res.label)
                if self._connected and not self._camera_tracking_coop and not self._has_manual_motion():
                    # If user flipped horizontal mirror, invert pan sign so visual tracking stays right
                    pan_v = -res.vel_pan if self.settings.color.mirror_h else res.vel_pan
                    tilt_v = -res.vel_tilt if self.settings.color.flip_v else res.vel_tilt
                    self.bridge.set_velocity(pan=pan_v, tilt=tilt_v, zoom=res.vel_zoom)
        else:
            self._last_track_box = None
            self._last_track_state = "idle"
            self._last_track_label = ""
            self._last_track_target = None

        # Monitor pixel overlays on preview-sized frame (display only — never baked into recording/vcam!)
        self._overlay_phase = (self._overlay_phase + 1) % 1000
        preview = apply_monitor_overlays(preview_proc, self.settings.monitor, self._overlay_phase)

        # HUD displays TRUE native capture resolution
        fps = self._frame_stats.get("fps", 0.0)
        codec = self._frame_stats.get("codec", "")
        z = self._axes_state.get("zoom", 100) / 100.0
        prof_tag = {"off": "原片", "dlog_m": "D-Log M", "hlg": "HLG", "lut": "LUT"}.get(self.settings.color.profile, "")
        mode_tag = "  · 机内跟随" if self._camera_tracking_coop else (
            f"  · {self._last_track_label}" if (self.settings.tracking.enabled and self._last_track_label) else ""
        )
        self.canvas.set_hud(f"{full_w}×{full_h}  {fps:.1f}fps  {codec}  {z:.2f}×  {prof_tag}{mode_tag}")
        self.canvas.update_frame(
            preview,
            self._last_track_box,
            self._last_track_state,
            self._last_track_label,
            self._last_track_target,
        )

        if self.pip.isVisible():
            self.pip.update_frame(preview_proc)

        # Update scopes at ~10Hz (each scope now takes <1.2ms on preview buffer)
        if self.settings.monitor.show_histogram or self.settings.monitor.show_waveform:
            self._scope_tick += 1
            if self._scope_tick % 3 == 0:
                if self.settings.monitor.show_histogram:
                    self.hist_view.set_image(compute_histogram_image(preview_proc))
                if self.settings.monitor.show_waveform:
                    self.wave_view.set_image(compute_waveform_image(preview_proc))

    # ------------------------------------------------------------------ Bridge / Capture Callbacks
    def _on_pose_updated(self, axes: dict) -> None:
        for name, sl in (("pan", self.sl_pan), ("tilt", self.sl_tilt), ("roll", self.sl_roll), ("zoom", self.sl_zoom)):
            if name in axes:
                val = int(axes[name])
                self._axes_state[name] = val
                if not self._user_dragging_axis[name]:
                    sl.set_value_silent(val)
        self._refresh_pose_readout()

    def _refresh_pose_readout(self) -> None:
        p = self._axes_state.get("pan", 0)
        t = self._axes_state.get("tilt", 0)
        r = self._axes_state.get("roll", 0)
        z = self._axes_state.get("zoom", 100) / 100.0
        self.pose_readout.setText(f"P: {p:+d}°   T: {t:+d}°   R: {r:+d}°   Z: {z:.2f}×")

    def _on_audio_meter(self, msg: dict) -> None:
        self.audio_meter.set_levels(
            float(msg.get("left", 0.0)),
            float(msg.get("right", 0.0)),
            bool(msg.get("muted", False)),
        )

    def _on_device_lost(self, reason: str) -> None:
        self._switch_watchdog.stop()
        self.capture.stop()
        self._switching_format = False
        self.canvas.set_loading(False)
        self._set_connected_ui(False)
        self.canvas.clear_frame(f"{reason}\n请重新插拔数据线并点击「重连」（软件也会自动检测恢复）")
        self._set_status(reason, toast=True)

    def _on_capture_started(self, w: int, h: int, codec: str) -> None:
        self._frame_stats["width"] = w
        self._frame_stats["height"] = h
        self._frame_stats["codec"] = codec
        if self._switching_format and self._pending_cfg is not None:
            self.canvas.set_loading(
                True,
                f"正在切换至 {self._format_display_text(self._pending_cfg)}",
                "已连接视频流，正在解码首帧画面…",
                attempt=max(1, self.canvas._loading_attempt),
                max_attempts=4,
            )

    def _on_capture_first_frame(self, w: int, h: int, codec: str) -> None:
        self._switch_watchdog.stop()
        self._switching_format = False
        self._fallback_attempted = False
        if self._pending_cfg is not None:
            self._last_good_cfg = self._pending_cfg
        self._apply_zoom_limit_for_resolution(w, h)
        self.canvas.set_loading(False)
        self._set_format_controls_enabled(True)
        self._set_status(f"画面已就绪：{w}×{h} ({codec})", toast=True)

    def _on_capture_retrying(self, attempt: int, max_attempts: int, detail: str) -> None:
        title = (
            f"正在切换至 {self._format_display_text(self._pending_cfg)}"
            if self._pending_cfg is not None
            else "正在重连 Osmo Pocket 3"
        )
        sub = f"相机短暂忙线，正在第 {attempt}/{max_attempts} 次自动重连…"
        self.canvas.set_loading(True, title, sub, attempt=attempt, max_attempts=max_attempts)
        self._set_status(f"{sub} ({detail[:60]})")

    def _on_switch_timeout(self) -> None:
        if not self._switching_format:
            return
        self._on_capture_error("等待视频首帧超时，Pocket 3 可能暂未完成规格切换")

    def _on_capture_stats(self, stats: dict) -> None:
        self._frame_stats.update(stats)
        self.perf_label.setText(f"{stats.get('fps', 0):.1f} fps · {stats.get('decode_ms', 0):.1f} ms")

    def _on_capture_error(self, err: str) -> None:
        self._switch_watchdog.stop()
        prev = self._last_good_cfg
        pend = self._pending_cfg
        same_as_prev = (
            prev is not None
            and pend is not None
            and prev.width == pend.width
            and prev.height == pend.height
            and prev.fps == pend.fps
            and prev.codec == pend.codec
        )
        # Graceful single auto-fallback to previous working resolution on switch failure
        if prev is not None and not self._fallback_attempted and not same_as_prev and self._connected:
            self._fallback_attempted = True
            self._set_status(f"目标规格切换失败，正在自动退回上一可用规格…", toast=True)
            self._start_selected_capture(explicit_cfg=prev, is_fallback=True)
            return

        self.capture.stop()
        self._switching_format = False
        self.canvas.set_loading(False)
        self._set_format_controls_enabled(True)
        self._set_status(f"视频采集错误：{err}", toast=True)
        self.canvas.clear_frame(
            f"视频流打开失败（已自动重连 4 次）\n{err}\n\n"
            "请确认没有其他软件占用 OsmoPocket3，或点击右上角「重连」（软件将继续自动检测设备）"
        )
        self._set_connected_ui(False)

    def _on_audio_device_changed(self, _idx: int) -> None:
        self._connect_selected_audio()

    # ------------------------------------------------------------------ Gimbal Controls
    def _has_manual_motion(self) -> bool:
        return (
            bool(self._held_keys)
            or abs(self._joystick_vec[0]) > 0.02
            or abs(self._joystick_vec[1]) > 0.02
            or abs(self._canvas_drag_vec[0]) > 0.02
            or abs(self._canvas_drag_vec[1]) > 0.02
        )

    def _apply_combined_velocity(self, force: bool = False) -> None:
        if not self._connected:
            return
        vx = self._joystick_vec[0] + self._canvas_drag_vec[0]
        vy = self._joystick_vec[1] + self._canvas_drag_vec[1]
        vr = 0.0
        vz = 0.0

        if Qt.Key.Key_A in self._held_keys or Qt.Key.Key_Left in self._held_keys:
            vx -= 1.0
        if Qt.Key.Key_D in self._held_keys or Qt.Key.Key_Right in self._held_keys:
            vx += 1.0
        if Qt.Key.Key_W in self._held_keys or Qt.Key.Key_Up in self._held_keys:
            vy += 1.0
        if Qt.Key.Key_S in self._held_keys or Qt.Key.Key_Down in self._held_keys:
            vy -= 1.0
        if Qt.Key.Key_Q in self._held_keys:
            vr -= 1.0
        if Qt.Key.Key_E in self._held_keys:
            vr += 1.0
        if Qt.Key.Key_R in self._held_keys:
            vz += 1.0
        if Qt.Key.Key_F in self._held_keys:
            vz -= 1.0

        # Small center deadzone prevents micro-jitter from triggering tiny motor ticks
        if abs(vx) < 0.04:
            vx = 0.0
        if abs(vy) < 0.04:
            vy = 0.0

        vx = max(-1.0, min(1.0, vx))
        vy = max(-1.0, min(1.0, vy))
        base = float(self.settings.gimbal_speed)
        # Smooth cubic-linear blend: fine slow precision near center, brisk max sweep
        pan_sign = -1.0 if self.settings.color.mirror_h else 1.0
        tilt_sign = -1.0 if self.settings.color.flip_v else 1.0
        curve_x = vx * vx * vx * 0.55 + vx * 0.45
        curve_y = vy * vy * vy * 0.55 + vy * 0.45
        if self._camera_tracking_coop:
            vx = 0.0
            vy = 0.0
            vr = 0.0
        vel_pan = round(pan_sign * curve_x * base, 2) if not self._camera_tracking_coop else 0.0
        vel_tilt = round(tilt_sign * curve_y * base * 0.85, 2) if not self._camera_tracking_coop else 0.0
        vel_roll = round(vr * min(50.0, base * 0.6), 2) if not self._camera_tracking_coop else 0.0
        vel_zoom = round(vz * max(60.0, base * 1.8), 2)

        vec = (vel_pan, vel_tilt, vel_roll, vel_zoom)
        is_stop = (vel_pan == 0.0 and vel_tilt == 0.0 and vel_roll == 0.0 and vel_zoom == 0.0)
        now = time.monotonic()
        if not force and not is_stop:
            if vec == self._last_sent_vel:
                return
            # Throttle mouse-move flood to ~60Hz
            if (now - self._last_vel_send_ts) < 0.015:
                return

        self._last_vel_send_ts = now
        self._last_sent_vel = vec
        self.bridge.set_velocity(pan=vel_pan, tilt=vel_tilt, roll=vel_roll, zoom=vel_zoom)

    def _on_joystick_vector(self, x: float, y: float) -> None:
        self._joystick_vec = (x, y)
        self._apply_combined_velocity(force=False)

    def _on_joystick_release(self) -> None:
        self._joystick_vec = (0.0, 0.0)
        self._apply_combined_velocity(force=True)

    def _on_canvas_drag(self, x: float, y: float) -> None:
        ix = -1.0 if self.settings.invert_drag_x else 1.0
        iy = -1.0 if self.settings.invert_drag_y else 1.0
        self._canvas_drag_vec = (x * ix, y * iy)
        self._apply_combined_velocity(force=False)

    def _toggle_invert_drag_both(self, checked: bool) -> None:
        self._set_invert_drag(x=bool(checked), y=bool(checked))
        self._set_status(
            "画面拖动已切换为：反向抓图模式（水平 + 垂直反向）" if checked else "画面拖动已恢复为：推屏转向模式",
            toast=True,
        )

    def _set_invert_drag(self, x: Optional[bool] = None, y: Optional[bool] = None) -> None:
        if x is not None:
            self.settings.invert_drag_x = bool(x)
        if y is not None:
            self.settings.invert_drag_y = bool(y)
        self.chk_invert_x.blockSignals(True)
        self.chk_invert_x.setChecked(self.settings.invert_drag_x)
        self.chk_invert_x.blockSignals(False)
        self.chk_invert_y.blockSignals(True)
        self.chk_invert_y.setChecked(self.settings.invert_drag_y)
        self.chk_invert_y.blockSignals(False)
        self.btn_invert_drag.blockSignals(True)
        self.btn_invert_drag.setChecked(self.settings.invert_drag_x and self.settings.invert_drag_y)
        self.btn_invert_drag.blockSignals(False)
        self.canvas.set_drag_inverted(self.settings.invert_drag_x or self.settings.invert_drag_y)
        save_settings(self.settings)

    def _set_show_drag_indicator(self, show: bool) -> None:
        self.settings.show_drag_indicator = bool(show)
        self.canvas.set_show_drag_indicator(bool(show))
        save_settings(self.settings)
        self._set_status("已显示拖动指示器" if show else "已隐藏拖动指示器", toast=True)

    def _on_canvas_drag_release(self) -> None:
        self._canvas_drag_vec = (0.0, 0.0)
        self._apply_combined_velocity(force=True)

    def _on_canvas_point(self, nx: float, ny: float) -> None:
        if self.settings.tracking.enabled:
            self.tracker.set_target_point(nx, ny)
            self._set_status("已切换追踪参考点", toast=True)

    def _on_axis_slider(self, axis: str, val: int) -> None:
        if self._camera_tracking_coop and axis != "zoom":
            return
        self._axes_state[axis] = val
        self._refresh_pose_readout()
        if self._connected:
            self.bridge.set_axes(**{axis: int(val)})

    def _on_axis_reset(self, axis: str, default_val: int, sl: _LabeledSlider) -> None:
        if self._camera_tracking_coop and axis != "zoom":
            self._set_status("机内跟随协同中，已锁定云台回正", toast=True)
            return
        if self._connected:
            spd = 200.0 if axis == "zoom" else 120.0
            self.bridge.move_to(speed=spd, **{axis: int(default_val)})
        else:
            sl.set_value_silent(default_val)
            self._axes_state[axis] = int(default_val)
            self._refresh_pose_readout()
        self._set_status(f"已恢复默认：{sl._title_text} → {sl._fmt(default_val)}", toast=True)

    def _on_speed_changed(self, val: int) -> None:
        self.settings.gimbal_speed = float(val)
        save_settings(self.settings)

    def _recenter(self) -> None:
        if self._camera_tracking_coop:
            self._set_status("机内跟随协同中，已锁定回中（请先关闭「机内跟随」）", toast=True)
            return
        if self._connected:
            self.bridge.recenter(include_zoom=False, speed=120.0)
            self._set_status("云台正在平滑回中…", toast=True)

    def _selfie_flip(self) -> None:
        if self._camera_tracking_coop:
            self._set_status("机内跟随协同中，已锁定翻转（请先关闭「机内跟随」）", toast=True)
            return
        if self._connected:
            self.bridge.selfie_flip()
            self._set_status("正在执行 180° 翻转…", toast=True)

    def _step_zoom(self, delta: int) -> None:
        if not self._connected:
            return
        mn, mx = self._axes_range["zoom"]
        cur = self._axes_state.get("zoom", 100)
        nxt = max(mn, min(mx, cur + delta))
        self._axes_state["zoom"] = nxt
        self.sl_zoom.set_value_silent(nxt)
        self._refresh_pose_readout()
        self.bridge.set_axes(zoom=nxt)

    # ------------------------------------------------------------------ Presets
    def _rebuild_preset_buttons(self) -> None:
        while self.preset_grid.count():
            item = self.preset_grid.takeAt(0)
            if item.widget():
                item.widget().deleteLater()

        for i, p in enumerate(self.settings.presets):
            btn = QPushButton(f"{p.name}\nP{p.pan} T{p.tilt} · {p.zoom / 100.0:.1f}×")
            btn.setObjectName("PresetChip")
            btn.setContextMenuPolicy(Qt.ContextMenuPolicy.CustomContextMenu)
            btn.clicked.connect(lambda _c, idx=i: self._apply_preset(idx))
            btn.customContextMenuRequested.connect(lambda pos, b=btn, idx=i: self._preset_menu(b, pos, idx))
            self.preset_grid.addWidget(btn, i // 2, i % 2)

    def _apply_preset(self, idx: int) -> None:
        if self._camera_tracking_coop:
            self._set_status("机内跟随协同中，已锁定预设机位切换", toast=True)
            return
        if idx < 0 or idx >= len(self.settings.presets):
            return
        p = self.settings.presets[idx]
        z_min, z_max = self._axes_range["zoom"]
        tgt_zoom = max(z_min, min(z_max, int(p.zoom)))
        if self._connected:
            self.bridge.move_to(speed=self.settings.gimbal_smooth_speed, pan=p.pan, tilt=p.tilt, roll=p.roll, zoom=tgt_zoom)
            if tgt_zoom < p.zoom:
                self._set_status(f"切换机位：{p.name}（当前分辨率变焦上限 {z_max / 100.0:.1f}×，已自动限制）", toast=True)
            else:
                self._set_status(f"正在平滑切换机位：{p.name}", toast=True)

    def _save_current_preset(self) -> None:
        name, ok = QInputDialog.getText(self, "保存预设机位", "机位名称：", text=f"机位 {len(self.settings.presets) + 1}")
        if not ok or not name.strip():
            return
        preset = GimbalPreset(
            name=name.strip(),
            pan=self._axes_state.get("pan", 0),
            tilt=self._axes_state.get("tilt", 0),
            roll=self._axes_state.get("roll", 0),
            zoom=self._axes_state.get("zoom", 100),
        )
        self.settings.presets.append(preset)
        save_settings(self.settings)
        self._rebuild_preset_buttons()
        self._set_status(f"已保存预设机位：{preset.name}", toast=True)

    def _preset_menu(self, btn: QPushButton, pos, idx: int) -> None:
        menu = QMenu(self)
        act_update = menu.addAction("用当前姿态覆盖")
        act_rename = menu.addAction("重命名")
        act_del = menu.addAction("删除")
        chosen = menu.exec(btn.mapToGlobal(pos))
        if chosen == act_update:
            p = self.settings.presets[idx]
            p.pan = self._axes_state.get("pan", 0)
            p.tilt = self._axes_state.get("tilt", 0)
            p.roll = self._axes_state.get("roll", 0)
            p.zoom = self._axes_state.get("zoom", 100)
            save_settings(self.settings)
            self._rebuild_preset_buttons()
        elif chosen == act_rename:
            name, ok = QInputDialog.getText(self, "重命名机位", "新名称：", text=self.settings.presets[idx].name)
            if ok and name.strip():
                self.settings.presets[idx].name = name.strip()
                save_settings(self.settings)
                self._rebuild_preset_buttons()
        elif chosen == act_del:
            del self.settings.presets[idx]
            save_settings(self.settings)
            self._rebuild_preset_buttons()

    # ------------------------------------------------------------------ Image & Monitor Settings
    def _set_color_profile(self, key: str) -> None:
        if key == "lut" and not self.settings.color.lut_path:
            self._choose_lut_file()
            if not self.settings.color.lut_path:
                key = self.settings.color.profile
        self.settings.color.profile = key
        for k, b in self.prof_btns.items():
            b.blockSignals(True)
            b.setChecked(k == key)
            b.blockSignals(False)
        save_settings(self.settings)

    def _choose_lut_file(self) -> None:
        path, _ = QFileDialog.getOpenFileName(self, "选择 3D LUT (.cube)", "", "CUBE LUT (*.cube);;All Files (*.*)")
        if not path:
            return
        try:
            name = self.color.load_cube_lut(path)
            self.settings.color.lut_path = path
            self.lut_label.setText(name)
            self.lut_label.setToolTip(path)
            self._set_color_profile("lut")
            self._set_status(f"已加载 LUT：{name}", toast=True)
        except Exception as exc:
            QMessageBox.warning(self, "LUT 加载失败", str(exc))

    def _update_color(self, **kwargs) -> None:
        for k, v in kwargs.items():
            setattr(self.settings.color, k, v)
        save_settings(self.settings)

    def _reset_color_grading(self) -> None:
        c = self.settings.color
        c.ev = 0.0
        c.brightness = 0
        c.contrast = 0
        c.saturation = 0
        c.gamma = 1.0
        c.temperature = 0
        c.tint = 0
        c.sharpness = 0
        self.sl_ev.set_value_silent(0)
        self.sl_bright.set_value_silent(0)
        self.sl_contrast.set_value_silent(0)
        self.sl_sat.set_value_silent(0)
        self.sl_gamma.set_value_silent(100)
        self.sl_temp.set_value_silent(0)
        self.sl_tint.set_value_silent(0)
        self.sl_sharp.set_value_silent(0)
        save_settings(self.settings)
        self._set_status("已重置实时调色参数", toast=True)

    def _set_mirror_h(self, on: bool) -> None:
        self.settings.color.mirror_h = on
        for b in (self.pill_mirror, self.btn_mirror_h):
            b.blockSignals(True)
            b.setChecked(on)
            b.blockSignals(False)
        save_settings(self.settings)

    def _cycle_rotate(self) -> None:
        self.settings.color.rotate_deg = (self.settings.color.rotate_deg + 90) % 360
        self.btn_rotate.setText(f"旋转 {self.settings.color.rotate_deg}°")
        save_settings(self.settings)

    def _update_monitor(self, **kwargs) -> None:
        for k, v in kwargs.items():
            setattr(self.settings.monitor, k, v)
        self.canvas.set_monitor_settings(self.settings.monitor)
        save_settings(self.settings)

    def _on_grid_combo(self, _idx: int) -> None:
        self._update_monitor(grid_mode=self.grid_combo.currentData())

    def _cycle_grid(self) -> None:
        idx = (self.grid_combo.currentIndex() + 1) % self.grid_combo.count()
        self.grid_combo.setCurrentIndex(idx)
        self._set_status(f"构图参考线：{self.grid_combo.currentText()}", toast=True)

    def _on_scope_toggled(self, _on: bool) -> None:
        sh = self.chk_hist.isChecked()
        sw = self.chk_wave.isChecked()
        self.settings.monitor.show_histogram = sh
        self.settings.monitor.show_waveform = sw
        self.hist_view.setVisible(sh)
        self.wave_view.setVisible(sw)
        self.scope_strip.setVisible(sh or sw)
        save_settings(self.settings)

    # ------------------------------------------------------------------ Tracking
    def _update_track_status_badge(self, state: str, label: str) -> None:
        if state == "tracking":
            self.track_status_lbl.setText(f"状态：● {label}")
            self.track_status_lbl.setStyleSheet(
                "background: rgba(0, 212, 170, 28); color: #3BF0CB; border: 1px solid rgba(0, 212, 170, 95); "
                "border-radius: 6px; padding: 5px 8px; font-size: 11px; font-weight: 600;"
            )
        elif state == "lost":
            self.track_status_lbl.setText(f"状态：▲ {label}")
            self.track_status_lbl.setStyleSheet(
                "background: rgba(245, 166, 35, 30); color: #FFCA62; border: 1px solid rgba(245, 166, 35, 105); "
                "border-radius: 6px; padding: 5px 8px; font-size: 11px; font-weight: 600;"
            )
        else:
            txt = "待框选目标…" if self._box_select_mode else "待命"
            self.track_status_lbl.setText(f"状态：{txt}")
            self.track_status_lbl.setStyleSheet(
                "background: #131721; color: #96A1B5; border-radius: 6px; padding: 5px 8px; font-size: 11px; font-weight: 600;"
            )

    def _on_box_pill_toggled(self, on: bool) -> None:
        # If currently tracking an object, clicking pill turns it off cleanly
        if not on and self.settings.tracking.enabled and self.settings.tracking.mode == "object":
            self._stop_pc_tracking()
            return
        self._set_box_select_mode(on)

    def _set_box_select_mode(self, on: bool) -> None:
        self._box_select_mode = bool(on)
        if on and self._camera_tracking_coop:
            self._set_coop_tracking(False)
        self.canvas.set_box_select_mode(on)
        self.btn_box_select.blockSignals(True)
        self.btn_box_select.setChecked(on)
        self.btn_box_select.setText("拖拽框选中…" if on else "框选目标")
        self.btn_box_select.blockSignals(False)
        if not (self.settings.tracking.enabled and self.settings.tracking.mode == "object"):
            self.pill_box_track.blockSignals(True)
            self.pill_box_track.setChecked(on)
            self.pill_box_track.setText("框选中…" if on else "框选")
            self.pill_box_track.blockSignals(False)
        if on:
            self._update_track_status_badge("idle", "")
            self._set_status("请在画面上按住鼠标左键框选任意目标（按 Esc 取消）", toast=True)

    def _on_canvas_roi_selected(self, nx: float, ny: float, nw: float, nh: float) -> None:
        if self._last_display_frame is None:
            self._set_box_select_mode(False)
            self._set_status("当前无视频画面，无法发起框选追踪", toast=True)
            return
        if self._camera_tracking_coop:
            self._set_coop_tracking(False)
        algo = self.algo_combo.currentData() or self.settings.tracking.algorithm
        ok = self.tracker.init_object_roi(self._last_display_frame, (nx, ny, nw, nh), algorithm=algo)
        self._set_box_select_mode(False)
        if not ok:
            self._set_status("框选区域太小或初始化失败，请拉大一点重试", toast=True)
            return

        self.settings.tracking.mode = "object"
        self.settings.tracking.algorithm = algo
        self.settings.tracking.enabled = True
        self._track_tick = 0
        self.btn_track_toggle.blockSignals(True)
        self.btn_track_toggle.setChecked(False)
        self.btn_track_toggle.setText("锁人脸")
        self.btn_track_toggle.blockSignals(False)
        self.pill_box_track.blockSignals(True)
        self.pill_box_track.setChecked(True)
        self.pill_box_track.setText("停追踪")
        self.pill_box_track.blockSignals(False)
        self._update_track_status_badge("tracking", f"物体追踪 · {algo.upper()}")
        save_settings(self.settings)
        self._set_status(f"已锁定目标，开始 {algo.upper()} 平滑追踪（按 Esc 或点「停追踪」停止）", toast=True)

    def _set_coop_tracking(self, on: bool) -> None:
        self._camera_tracking_coop = bool(on)
        # Mutually exclusive with local PC tracking & box select
        if on:
            if self._box_select_mode:
                self._set_box_select_mode(False)
            if self.settings.tracking.enabled:
                self._stop_pc_tracking()

        self.coop_banner.setVisible(on)
        for widget in (
            self.joystick, self.sl_pan, self.sl_tilt, self.sl_roll,
            self.btn_g_recenter, self.btn_g_flip, self.btn_g_roll0,
            self.preset_grid_wrap, self.pill_recenter, self.pill_flip,
        ):
            widget.setEnabled(not on)

        self.pill_track.blockSignals(True)
        self.pill_track.setChecked(on)
        self.pill_track.blockSignals(False)
        self.btn_coop_toggle.blockSignals(True)
        self.btn_coop_toggle.setChecked(on)
        self.btn_coop_toggle.setText("退出机内跟随协同" if on else "开启机内跟随协同")
        self.btn_coop_toggle.blockSignals(False)

        if self._connected:
            res = self.bridge.set_poll(on)
            axes = res.get("axes")
            if isinstance(axes, dict):
                self._on_pose_updated(axes)
        if on:
            self._set_status("已进入机内 ActiveTrack 协同模式：请在 Pocket 3 触屏上双击目标开始跟随", toast=True)
        else:
            self._set_status("已切回电脑端云台操控（已同步当前机身角度，无回弹）", toast=True)

    def _sync_pose_now(self) -> None:
        if not self._connected:
            return
        res = self.bridge.get_axes()
        axes = res.get("axes")
        if res.get("ok") and isinstance(axes, dict):
            self._on_pose_updated(axes)
            self._set_status("已同步 Pocket 3 当前姿态", toast=True)

    def _set_face_tracking_enabled(self, on: bool) -> None:
        if not on:
            self._stop_pc_tracking()
            return
        if self._camera_tracking_coop:
            self._set_coop_tracking(False)
        if self._box_select_mode:
            self._set_box_select_mode(False)
        self.tracker.reset()
        self.settings.tracking.mode = "face"
        self.settings.tracking.enabled = True
        self.btn_track_toggle.blockSignals(True)
        self.btn_track_toggle.setChecked(True)
        self.btn_track_toggle.setText("人脸中…")
        self.btn_track_toggle.blockSignals(False)
        self.pill_box_track.blockSignals(True)
        self.pill_box_track.setChecked(False)
        self.pill_box_track.setText("框选")
        self.pill_box_track.blockSignals(False)
        self._update_track_status_badge("tracking", "人脸追踪")
        save_settings(self.settings)
        self._set_status("已开启电脑端人脸自动追踪", toast=True)

    def _stop_pc_tracking(self) -> None:
        self.settings.tracking.enabled = False
        self._box_select_mode = False
        self.canvas.set_box_select_mode(False)
        self.tracker.reset()
        self._last_track_box = None
        self._last_track_state = "idle"
        self._last_track_label = ""
        self._last_track_target = None
        if self._connected and not self._has_manual_motion():
            self.bridge.stop_motion()
        self.btn_box_select.blockSignals(True)
        self.btn_box_select.setChecked(False)
        self.btn_box_select.setText("框选目标")
        self.btn_box_select.blockSignals(False)
        self.btn_track_toggle.blockSignals(True)
        self.btn_track_toggle.setChecked(False)
        self.btn_track_toggle.setText("锁人脸")
        self.btn_track_toggle.blockSignals(False)
        self.pill_box_track.blockSignals(True)
        self.pill_box_track.setChecked(False)
        self.pill_box_track.setText("框选")
        self.pill_box_track.blockSignals(False)
        self._update_track_status_badge("idle", "")
        save_settings(self.settings)
        self._set_status("已停止电脑端追踪", toast=True)

    def _set_framing(self, key: str) -> None:
        self.settings.tracking.framing = key
        for k, b in self.frame_btns.items():
            b.blockSignals(True)
            b.setChecked(k == key)
            b.blockSignals(False)
        save_settings(self.settings)

    def _update_tracking(self, **kwargs) -> None:
        for k, v in kwargs.items():
            setattr(self.settings.tracking, k, v)
        save_settings(self.settings)

    # ------------------------------------------------------------------ Audio / Snapshot / Recording / VCam
    def _set_audio_muted(self, muted: bool) -> None:
        self.bridge.set_audio_mute(muted)
        self._sync_mute_buttons(muted)

    def _sync_mute_buttons(self, muted: bool) -> None:
        self.pill_mute.blockSignals(True)
        self.pill_mute.setChecked(muted)
        self.pill_mute.setText("已静音" if muted else "麦开")
        self.pill_mute.blockSignals(False)
        self.btn_audio_mute.blockSignals(True)
        self.btn_audio_mute.setChecked(muted)
        self.btn_audio_mute.setText("取消静音" if muted else "静音")
        self.btn_audio_mute.blockSignals(False)

    def _toggle_joystick_panel(self, expanded: bool) -> None:
        self.joystick_wrap.setVisible(bool(expanded))
        self.btn_toggle_joystick.setText("收起 ▴" if expanded else "展开 ▾")
        self.settings.joystick_expanded = bool(expanded)
        save_settings(self.settings)

    def _sync_timer_button(self, sec: int) -> None:
        sec = sec if sec in (0, 3, 5, 10) else 0
        self.pill_timer.blockSignals(True)
        self.pill_timer.setChecked(sec > 0)
        self.pill_timer.setText(f"{sec}s" if sec > 0 else "定时")
        self.pill_timer.blockSignals(False)

    def _cycle_snapshot_timer(self) -> None:
        cycle = [0, 3, 5, 10]
        cur = int(self.settings.recording.snapshot_timer_sec)
        nxt = cycle[(cycle.index(cur) + 1) % len(cycle)] if cur in cycle else 3
        self._set_snapshot_timer(nxt)

    def _on_snap_timer_combo(self, _idx: int) -> None:
        val = self.snap_timer_combo.currentData()
        if val is not None:
            self._set_snapshot_timer(int(val))

    def _set_snapshot_timer(self, sec: int) -> None:
        sec = sec if sec in (0, 3, 5, 10) else 0
        self.settings.recording.snapshot_timer_sec = sec
        self._sync_timer_button(sec)
        idx = {0: 0, 3: 1, 5: 2, 10: 3}.get(sec, 0)
        self.snap_timer_combo.blockSignals(True)
        self.snap_timer_combo.setCurrentIndex(idx)
        self.snap_timer_combo.blockSignals(False)
        save_settings(self.settings)
        self._set_status(f"倒计时拍照：{sec} 秒" if sec > 0 else "倒计时拍照已关闭（立即拍摄）", toast=True)

    @staticmethod
    def _play_beep(freq: int, duration_ms: int) -> None:
        def _worker():
            try:
                import winsound
                winsound.Beep(int(freq), int(duration_ms))
            except Exception:
                pass
        threading.Thread(target=_worker, daemon=True).start()

    def _on_shutter_pressed(self) -> None:
        if self._countdown_remaining > 0:
            self._cancel_countdown()
            return
        if self._last_display_frame is None:
            self._set_status("当前没有可保存的画面", toast=True)
            return
        delay = int(self.settings.recording.snapshot_timer_sec)
        if delay <= 0:
            self._take_snapshot()
            return
        self._countdown_remaining = delay
        self.canvas.set_countdown(delay)
        self._play_beep(760, 55)
        self._set_status(f"倒计时拍照：{delay} 秒后拍摄（再按 P / 快门或 Esc 取消）", toast=True)
        self._countdown_timer.start()

    def _on_countdown_tick(self) -> None:
        self._countdown_remaining -= 1
        if self._countdown_remaining <= 0:
            self._countdown_timer.stop()
            self._countdown_remaining = 0
            self.canvas.set_countdown(0)
            self._take_snapshot()
        else:
            self.canvas.set_countdown(self._countdown_remaining)
            self._play_beep(960 if self._countdown_remaining == 1 else 760, 65)

    def _cancel_countdown(self) -> None:
        if self._countdown_timer.isActive():
            self._countdown_timer.stop()
        self._countdown_remaining = 0
        self.canvas.set_countdown(0)
        self._set_status("已取消倒计时拍照", toast=True)

    def _trigger_shutter_flash(self) -> None:
        self._flash_alpha = 0.85
        self.canvas.set_flash_alpha(self._flash_alpha)
        self._flash_timer.start()

    def _on_flash_tick(self) -> None:
        self._flash_alpha -= 0.11
        if self._flash_alpha <= 0.01:
            self._flash_alpha = 0.0
            self._flash_timer.stop()
        self.canvas.set_flash_alpha(self._flash_alpha)

    def _take_snapshot(self) -> None:
        if self._last_raw_frame is None and self._last_display_frame is None:
            self._set_status("当前没有可保存的画面", toast=True)
            return
        # Always render snapshot from full-resolution raw frame for lossless native quality
        snap_frame = (
            self.color.process(self._last_raw_frame, self.settings.color, apply_transform=True)
            if self._last_raw_frame is not None
            else self._last_display_frame
        )
        assert snap_frame is not None
        save_dir = Path(self.snap_dir_edit.text().strip() or self.settings.recording.snapshot_dir)
        save_dir.mkdir(parents=True, exist_ok=True)
        fmt = self.snap_fmt_combo.currentData() or "png"
        ts = datetime.now().strftime("%Y%m%d_%H%M%S_%f")[:-3]
        out_path = save_dir / f"Pocket3_{ts}.{fmt}"
        try:
            params = [cv2.IMWRITE_JPEG_QUALITY, self.settings.recording.jpeg_quality] if fmt == "jpg" else []
            ok, buf = cv2.imencode(f".{fmt}", snap_frame, params)
            if ok:
                out_path.write_bytes(buf.tobytes())
                self._trigger_shutter_flash()
                self._play_beep(1180, 90)
                self._set_status(f"已保存截图：{out_path.name}", toast=True)
            else:
                self._set_status("截图编码失败", toast=True)
        except Exception as exc:
            self._set_status(f"截图保存失败：{exc}", toast=True)

    def _toggle_recording(self) -> None:
        if self.recorder.is_recording:
            self.recorder.stop()
            return
        if self._last_raw_frame is None:
            self.btn_record.setChecked(False)
            self._set_status("当前无画面，无法开始录制", toast=True)
            return
        h, w = self._last_raw_frame.shape[:2]
        if self.settings.color.rotate_deg in (90, 270):
            w, h = h, w
        # Ensure even dimensions for yuv420p H.264
        w, h = w - (w % 2), h - (h % 2)
        fps = int(self.settings.preferred_fps or 30)
        audio_dev = self._current_audio_name if self.chk_rec_audio.isChecked() else ""
        path = self.recorder.start(
            save_dir=self.rec_dir_edit.text().strip() or self.settings.recording.record_dir,
            width=w,
            height=h,
            fps=fps,
            container=self.rec_container_combo.currentData() or "mp4",
            bitrate_mbps=self.sl_bitrate.value(),
            audio_device=audio_dev,
        )
        if not path:
            self.btn_record.setChecked(False)

    def _on_record_state_changed(self, active: bool, path: str) -> None:
        self.btn_record.blockSignals(True)
        self.btn_record.setChecked(active)
        self.btn_record.blockSignals(False)
        self.rec_top_badge.setVisible(active)
        if active:
            self._set_status(f"开始录制：{Path(path).name}")
        else:
            self._set_status(f"录制已保存：{path}", toast=True)

    def _set_vcam_enabled(self, on: bool) -> None:
        if on:
            if self._last_raw_frame is not None:
                h, w = self._last_raw_frame.shape[:2]
                if self.settings.color.rotate_deg in (90, 270):
                    w, h = h, w
            else:
                w, h = self.settings.preferred_width, self.settings.preferred_height
            ok, msg = self.vcam.start(w, h, int(self.settings.preferred_fps or 30))
            if not ok:
                QMessageBox.warning(self, "虚拟摄像头", msg)
                on = False
            else:
                self._set_status(f"已开启虚拟摄像头输出：{msg}", toast=True)
        else:
            self.vcam.stop()
            self._set_status("已停止虚拟摄像头输出", toast=True)

        for b in (self.pill_vcam, self.btn_vcam):
            b.blockSignals(True)
            b.setChecked(on)
            b.blockSignals(False)
        self.btn_vcam.setText("停止虚拟摄像头输出" if on else "开启虚拟摄像头输出")

    def _save_recording_prefs(self) -> None:
        r = self.settings.recording
        r.record_dir = self.rec_dir_edit.text().strip() or r.record_dir
        r.snapshot_dir = self.snap_dir_edit.text().strip() or r.snapshot_dir
        r.container = self.rec_container_combo.currentData() or "mp4"
        r.video_bitrate_mbps = self.sl_bitrate.value()
        r.apply_color_to_record = self.chk_rec_color.isChecked()
        r.record_audio = self.chk_rec_audio.isChecked()
        r.snapshot_format = self.snap_fmt_combo.currentData() or "png"
        save_settings(self.settings)

    def _browse_record_dir(self) -> None:
        d = QFileDialog.getExistingDirectory(self, "选择录像保存目录", self.rec_dir_edit.text())
        if d:
            self.rec_dir_edit.setText(d)
            self._save_recording_prefs()

    def _browse_snapshot_dir(self) -> None:
        d = QFileDialog.getExistingDirectory(self, "选择截图保存目录", self.snap_dir_edit.text())
        if d:
            self.snap_dir_edit.setText(d)
            self._save_recording_prefs()

    @staticmethod
    def _open_folder(path_str: str) -> None:
        p = Path(path_str)
        p.mkdir(parents=True, exist_ok=True)
        if os.name == "nt":
            os.startfile(str(p))  # type: ignore[attr-defined]
        else:
            subprocess.Popen(["xdg-open", str(p)])

    def _toggle_pip(self, on: bool) -> None:
        if on:
            self.pip.show()
            self.pip.raise_()
        else:
            self.pip.hide()

    def _show_capabilities(self) -> None:
        CapabilityDialog(self._probe_data, self).exec()

    def _set_status(self, text: str, toast: bool = False) -> None:
        self.status_text.setText(text)
        if toast:
            self._status_toast_until = time.monotonic() + 4.0

    # ------------------------------------------------------------------ Keyboard Control
    def keyPressEvent(self, event: QKeyEvent) -> None:
        if isinstance(self.focusWidget(), QLineEdit):
            super().keyPressEvent(event)
            return
        if event.isAutoRepeat():
            return
        key = event.key()
        if key in (
            Qt.Key.Key_W, Qt.Key.Key_A, Qt.Key.Key_S, Qt.Key.Key_D,
            Qt.Key.Key_Up, Qt.Key.Key_Down, Qt.Key.Key_Left, Qt.Key.Key_Right,
            Qt.Key.Key_Q, Qt.Key.Key_E, Qt.Key.Key_R, Qt.Key.Key_F,
        ):
            # 'S' without modifier acts as Snapshot only if not holding motion? Keep motion intuitive:
            # Use Space=Record, P/F12=Snapshot? Wait: check bottom hint! Let's make Space=Record, C=Recenter, G=Grid, M=Mute, K=Snapshot;
            # Actually if user presses S for tilt down, don't trigger snapshot on S! Let's fix snapshot hotkey to P!
            self._held_keys.add(key)
            self._apply_combined_velocity(force=True)
            return
        if key == Qt.Key.Key_Escape:
            if self._countdown_remaining > 0:
                self._cancel_countdown()
            elif self._box_select_mode:
                self._set_box_select_mode(False)
                self._set_status("已取消框选", toast=True)
            elif self.settings.tracking.enabled:
                self._stop_pc_tracking()
        elif key == Qt.Key.Key_C:
            self._recenter()
        elif key == Qt.Key.Key_Space:
            self._toggle_recording()
        elif key == Qt.Key.Key_P:
            self._on_shutter_pressed()
        elif key == Qt.Key.Key_G:
            self._cycle_grid()
        elif key == Qt.Key.Key_M:
            self._set_audio_muted(not self.pill_mute.isChecked())
        else:
            super().keyPressEvent(event)

    def keyReleaseEvent(self, event: QKeyEvent) -> None:
        if event.isAutoRepeat():
            return
        key = event.key()
        if key in self._held_keys:
            self._held_keys.discard(key)
            self._apply_combined_velocity(force=True)
            return
        super().keyReleaseEvent(event)

    def changeEvent(self, event: QEvent) -> None:
        if event.type() == QEvent.Type.ActivationChange and not self.isActiveWindow():
            if self._held_keys:
                self._held_keys.clear()
                self._apply_combined_velocity(force=True)
        super().changeEvent(event)

    def closeEvent(self, event: QCloseEvent) -> None:
        self._switch_watchdog.stop()
        self._countdown_timer.stop()
        self._flash_timer.stop()
        self._hotplug_timer.stop()
        self._render_timer.stop()
        self.pip.close()
        self.recorder.stop()
        self.vcam.stop()
        self.capture.stop()
        self.bridge.stop()
        save_settings(self.settings)
        super().closeEvent(event)
