"""Custom painted DJI Mimo-inspired widgets: Virtual Joystick, Video Canvas, Audio Meter, Scope View."""
from __future__ import annotations

import math
from typing import Optional, Tuple

import cv2
import numpy as np
from PySide6.QtCore import QPointF, QRectF, Qt, QTimer, Signal
from PySide6.QtGui import (
    QColor,
    QFont,
    QImage,
    QLinearGradient,
    QPainter,
    QPen,
    QRadialGradient,
)
from PySide6.QtWidgets import QWidget

from app.config import MonitorSettings


class RoundActionButton(QWidget):
    """Crisp anti-aliased DJI Mimo-style circular shutter / record button."""

    clicked = Signal()
    toggled = Signal(bool)

    def __init__(self, mode: str = "shutter", checkable: bool = False, parent: Optional[QWidget] = None) -> None:
        super().__init__(parent)
        self._mode = mode  # "shutter" | "record"
        self._checkable = checkable
        self._checked = False
        self._hover = False
        self._pressed = False
        self.setFixedSize(46, 46)
        self.setCursor(Qt.CursorShape.PointingHandCursor)

    def isChecked(self) -> bool:
        return self._checked

    def setChecked(self, val: bool) -> None:
        val = bool(val)
        if self._checked != val:
            self._checked = val
            self.update()
            if not self.signalsBlocked():
                self.toggled.emit(val)

    def enterEvent(self, event) -> None:
        self._hover = True
        self.update()
        super().enterEvent(event)

    def leaveEvent(self, event) -> None:
        self._hover = False
        self._pressed = False
        self.update()
        super().leaveEvent(event)

    def mousePressEvent(self, event) -> None:
        if event.button() == Qt.MouseButton.LeftButton:
            self._pressed = True
            self.update()

    def mouseReleaseEvent(self, event) -> None:
        if self._pressed and event.button() == Qt.MouseButton.LeftButton:
            self._pressed = False
            inside = self.rect().contains(event.position().toPoint())
            self.update()
            if inside:
                if self._checkable:
                    self._checked = not self._checked
                    self.toggled.emit(self._checked)
                self.clicked.emit()

    def paintEvent(self, event) -> None:
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        cx, cy = self.width() * 0.5, self.height() * 0.5
        outer_r = 20.0

        # Outer ring
        ring_col = QColor("#00D4AA") if (self._mode == "shutter" and self._hover) else (
            QColor("#FF7F78") if (self._mode == "record" and self._checked) else QColor("#D6DCE6" if self._hover else "#788296")
        )
        p.setBrush(Qt.BrushStyle.NoBrush)
        p.setPen(QPen(ring_col, 2.4))
        p.drawEllipse(QPointF(cx, cy), outer_r, outer_r)

        p.setPen(Qt.PenStyle.NoPen)
        if self._mode == "shutter":
            r = 13.5 if self._pressed else 15.0
            p.setBrush(QColor("#FFFFFF" if self._hover else "#EEF1F6"))
            p.drawEllipse(QPointF(cx, cy), r, r)
        else:
            if self._checked:
                # Morph to crisp rounded red square when recording
                sz = 15.0 if self._pressed else 16.5
                p.setBrush(QColor("#FF3B30"))
                p.drawRoundedRect(QRectF(cx - sz * 0.5, cy - sz * 0.5, sz, sz), 4.2, 4.2)
            else:
                r = 13.5 if self._pressed else 15.0
                p.setBrush(QColor("#FF4A55" if self._hover else "#E63946"))
                p.drawEllipse(QPointF(cx, cy), r, r)


class VirtualJoystick(QWidget):
    """Spring-return circular virtual joystick emitting normalized (x, y) in [-1, 1]."""

    vector_changed = Signal(float, float)  # x (+right), y (+up)
    released = Signal()

    def __init__(self, parent: Optional[QWidget] = None) -> None:
        super().__init__(parent)
        self.setMinimumSize(176, 176)
        self.setMaximumHeight(200)
        self.setCursor(Qt.CursorShape.OpenHandCursor)
        self._dragging = False
        self._vec = QPointF(0.0, 0.0)  # normalized, y=+1 up

    def _update_from_pos(self, pos: QPointF) -> None:
        cx, cy = self.width() * 0.5, self.height() * 0.5
        max_r = max(24.0, min(self.width(), self.height()) * 0.5 - 28.0)
        dx = pos.x() - cx
        dy = pos.y() - cy
        dist = math.hypot(dx, dy)
        if dist > max_r:
            dx = dx / dist * max_r
            dy = dy / dist * max_r
        nx = dx / max_r
        ny = -dy / max_r
        self._vec = QPointF(nx, ny)
        self.vector_changed.emit(float(nx), float(ny))
        self.update()

    def mousePressEvent(self, event) -> None:
        if event.button() == Qt.MouseButton.LeftButton:
            self._dragging = True
            self.setCursor(Qt.CursorShape.ClosedHandCursor)
            self._update_from_pos(event.position())

    def mouseMoveEvent(self, event) -> None:
        if self._dragging:
            self._update_from_pos(event.position())

    def mouseReleaseEvent(self, event) -> None:
        if self._dragging:
            self._dragging = False
            self.setCursor(Qt.CursorShape.OpenHandCursor)
            self._vec = QPointF(0.0, 0.0)
            self.vector_changed.emit(0.0, 0.0)
            self.released.emit()
            self.update()

    def paintEvent(self, event) -> None:
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        w, h = self.width(), self.height()
        cx, cy = w * 0.5, h * 0.5
        outer_r = min(w, h) * 0.5 - 8.0
        travel_r = max(24.0, outer_r - 20.0)

        # Outer radial pad
        bg = QRadialGradient(cx, cy, outer_r)
        bg.setColorAt(0.0, QColor("#222836"))
        bg.setColorAt(0.75, QColor("#181C26"))
        bg.setColorAt(1.0, QColor("#13161E"))
        p.setBrush(bg)
        p.setPen(QPen(QColor("#2E3648"), 1.5))
        p.drawEllipse(QPointF(cx, cy), outer_r, outer_r)

        # Concentric ring guides
        p.setBrush(Qt.BrushStyle.NoBrush)
        p.setPen(QPen(QColor(255, 255, 255, 22), 1, Qt.PenStyle.DashLine))
        p.drawEllipse(QPointF(cx, cy), travel_r, travel_r)
        p.drawEllipse(QPointF(cx, cy), travel_r * 0.5, travel_r * 0.5)

        # Crosshair ticks
        p.setPen(QPen(QColor(255, 255, 255, 28), 1))
        p.drawLine(QPointF(cx - outer_r + 12, cy), QPointF(cx + outer_r - 12, cy))
        p.drawLine(QPointF(cx, cy - outer_r + 12), QPointF(cx, cy + outer_r - 12))

        # Direction letters
        f = QFont("Microsoft YaHei UI", 8, QFont.Weight.Bold)
        p.setFont(f)
        p.setPen(QColor("#6E7990"))
        p.drawText(QRectF(cx - 16, cy - outer_r + 4, 32, 16), Qt.AlignmentFlag.AlignCenter, "上")
        p.drawText(QRectF(cx - 16, cy + outer_r - 20, 32, 16), Qt.AlignmentFlag.AlignCenter, "下")
        p.drawText(QRectF(cx - outer_r + 4, cy - 8, 18, 16), Qt.AlignmentFlag.AlignCenter, "左")
        p.drawText(QRectF(cx + outer_r - 22, cy - 8, 18, 16), Qt.AlignmentFlag.AlignCenter, "右")

        # Vector line when active
        kx = cx + self._vec.x() * travel_r
        ky = cy - self._vec.y() * travel_r
        if self._dragging and math.hypot(self._vec.x(), self._vec.y()) > 0.03:
            p.setPen(QPen(QColor(0, 212, 170, 150), 2.5))
            p.drawLine(QPointF(cx, cy), QPointF(kx, ky))

        # Thumbstick knob
        knob_r = 21.0
        knob_grad = QRadialGradient(kx - 5, ky - 5, knob_r * 1.4)
        if self._dragging:
            knob_grad.setColorAt(0.0, QColor("#3FF5D0"))
            knob_grad.setColorAt(1.0, QColor("#00A987"))
            border_col = QColor("#8BFFEA")
        else:
            knob_grad.setColorAt(0.0, QColor("#414B62"))
            knob_grad.setColorAt(1.0, QColor("#252B39"))
            border_col = QColor("#56627E")
        p.setBrush(knob_grad)
        p.setPen(QPen(border_col, 2))
        p.drawEllipse(QPointF(kx, ky), knob_r, knob_r)

        # Center dimple
        p.setBrush(QColor(0, 0, 0, 65) if not self._dragging else QColor(10, 24, 20, 90))
        p.setPen(Qt.PenStyle.NoPen)
        p.drawEllipse(QPointF(kx, ky), 5.5, 5.5)


class StereoAudioMeter(QWidget):
    """Crisp horizontal stereo dB peak meter with peak-hold ticks."""

    def __init__(self, parent: Optional[QWidget] = None) -> None:
        super().__init__(parent)
        self.setMinimumHeight(34)
        self.setMaximumHeight(40)
        self._left = 0.0
        self._right = 0.0
        self._hold_l = 0.0
        self._hold_r = 0.0
        self._muted = False

    def set_levels(self, left: float, right: float, muted: bool = False) -> None:
        self._muted = muted
        self._left = max(0.0, min(1.0, left))
        self._right = max(0.0, min(1.0, right))
        self._hold_l = max(self._left, self._hold_l * 0.94)
        self._hold_r = max(self._right, self._hold_r * 0.94)
        self.update()

    @staticmethod
    def _to_meter_ratio(amp: float) -> float:
        if amp <= 1e-4:
            return 0.0
        db = 20.0 * math.log10(amp)
        return max(0.0, min(1.0, (db + 60.0) / 60.0))

    def paintEvent(self, event) -> None:
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        w, h = self.width(), self.height()
        label_w = 18
        bar_w = max(40, w - label_w - 6)
        bar_h = 9

        grad = QLinearGradient(label_w, 0, label_w + bar_w, 0)
        if self._muted:
            grad.setColorAt(0.0, QColor("#3A4150"))
            grad.setColorAt(1.0, QColor("#4A5366"))
        else:
            grad.setColorAt(0.0, QColor("#00D4AA"))
            grad.setColorAt(0.70, QColor("#39E27A"))
            grad.setColorAt(0.86, QColor("#F5A623"))
            grad.setColorAt(1.0, QColor("#FF453A"))

        f = QFont("Cascadia Mono", 8, QFont.Weight.Bold)
        p.setFont(f)
        rows = [("L", self._left, self._hold_l, 5), ("R", self._right, self._hold_r, 19)]
        for ch, val, hold, y in rows:
            p.setPen(QColor("#7E899E"))
            p.drawText(QRectF(0, y - 1, label_w - 3, bar_h + 2), Qt.AlignmentFlag.AlignRight | Qt.AlignmentFlag.AlignVCenter, ch)

            # Track
            p.setPen(Qt.PenStyle.NoPen)
            p.setBrush(QColor("#1D222E"))
            p.drawRoundedRect(QRectF(label_w, y, bar_w, bar_h), 3, 3)

            r = self._to_meter_ratio(val)
            if r > 0.002:
                p.setBrush(grad)
                p.drawRoundedRect(QRectF(label_w, y, bar_w * r, bar_h), 3, 3)

            hr = self._to_meter_ratio(hold)
            if hr > 0.02:
                hx = label_w + bar_w * hr
                p.setPen(QPen(QColor("#FF5C5C" if hr > 0.92 and not self._muted else "#E8ECF2"), 2))
                p.drawLine(QPointF(hx, y), QPointF(hx, y + bar_h))


class ScopeView(QWidget):
    """Displays live Histogram or Waveform numpy BGR images."""

    def __init__(self, title: str = "", parent: Optional[QWidget] = None) -> None:
        super().__init__(parent)
        self._title = title
        self._qimg: Optional[QImage] = None
        self.setMinimumHeight(104)
        self.setMaximumHeight(124)

    def set_image(self, bgr: np.ndarray) -> None:
        rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
        h, w, ch = rgb.shape
        self._qimg = QImage(rgb.data, w, h, ch * w, QImage.Format.Format_RGB888).copy()
        self.update()

    def paintEvent(self, event) -> None:
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        rect = self.rect().adjusted(0, 0, -1, -1)
        p.setBrush(QColor("#161921"))
        p.setPen(QPen(QColor("#272D3C"), 1))
        p.drawRoundedRect(rect, 8, 8)
        if self._qimg is not None:
            inner = rect.adjusted(4, 4, -4, -4)
            p.drawImage(inner, self._qimg)
        if self._title:
            p.setPen(QColor(255, 255, 255, 165))
            p.setFont(QFont("Microsoft YaHei UI", 8, QFont.Weight.Bold))
            p.drawText(rect.adjusted(10, 6, -8, -8), Qt.AlignmentFlag.AlignTop | Qt.AlignmentFlag.AlignLeft, self._title)


class VideoCanvas(QWidget):
    """High-speed preview canvas with interactive gimbal drag, wheel zoom, composition grids, and tracking box."""

    drag_gimbal = Signal(float, float)      # normalized velocity x, y
    drag_released = Signal()
    wheel_zoom = Signal(int)                # step delta (+ / -)
    double_clicked = Signal()
    point_selected = Signal(float, float)   # normalized (x, y) inside video frame
    roi_selected = Signal(float, float, float, float)  # normalized (x, y, w, h)

    def __init__(self, parent: Optional[QWidget] = None) -> None:
        super().__init__(parent)
        self.setMinimumSize(480, 300)
        self.setAttribute(Qt.WidgetAttribute.WA_OpaquePaintEvent, True)
        self._qimg: Optional[QImage] = None
        self._video_rect = QRectF()
        self._monitor = MonitorSettings()
        self._track_box: Optional[Tuple[int, int, int, int]] = None
        self._track_state: str = "idle"
        self._track_label: str = ""
        self._track_target_norm: Optional[Tuple[float, float]] = None
        self._frame_size: Tuple[int, int] = (1920, 1080)
        self._hud_text = ""
        self._is_recording = False
        self._rec_text = ""
        self._status_message = "等待连接 Osmo Pocket 3…"
        self._dragging = False
        self._drag_origin = QPointF()
        self._drag_curr = QPointF()
        self._drag_moved = False
        self._drag_inverted = False
        self._show_drag_indicator = True
        self._box_select_mode = False
        self._selecting_roi = False
        self._roi_start = QPointF()
        self._roi_curr = QPointF()
        self._countdown_sec: int = 0
        self._flash_alpha: float = 0.0
        self._loading: bool = False
        self._loading_title: str = ""
        self._loading_subtitle: str = ""
        self._loading_attempt: int = 0
        self._loading_max_attempts: int = 0
        self._spinner_angle: int = 0
        self._spinner_timer = QTimer(self)
        self._spinner_timer.setInterval(28)
        self._spinner_timer.timeout.connect(self._on_spinner_tick)

    def _on_spinner_tick(self) -> None:
        self._spinner_angle = (self._spinner_angle + 9) % 360
        self.update()

    def set_loading(
        self,
        active: bool,
        title: str = "",
        subtitle: str = "",
        attempt: int = 0,
        max_attempts: int = 0,
    ) -> None:
        self._loading = bool(active)
        self._loading_title = title
        self._loading_subtitle = subtitle
        self._loading_attempt = int(attempt)
        self._loading_max_attempts = int(max_attempts)
        if self._loading:
            self._dragging = False
            self._selecting_roi = False
            if not self._spinner_timer.isActive():
                self._spinner_timer.start()
        else:
            if self._spinner_timer.isActive():
                self._spinner_timer.stop()
        self.update()

    def set_drag_inverted(self, inverted: bool) -> None:
        self._drag_inverted = bool(inverted)
        self.update()

    def set_show_drag_indicator(self, show: bool) -> None:
        self._show_drag_indicator = bool(show)
        self.update()

    def set_countdown(self, seconds: int) -> None:
        self._countdown_sec = max(0, int(seconds))
        self.update()

    def set_flash_alpha(self, alpha: float) -> None:
        self._flash_alpha = max(0.0, min(1.0, float(alpha)))
        self.update()

    def set_box_select_mode(self, on: bool) -> None:
        self._box_select_mode = bool(on)
        if not on:
            self._selecting_roi = False
        self.setCursor(Qt.CursorShape.CrossCursor if on else Qt.CursorShape.ArrowCursor)
        self.update()

    def set_monitor_settings(self, m: MonitorSettings) -> None:
        self._monitor = m
        self.update()

    def set_recording(self, active: bool, text: str = "") -> None:
        self._is_recording = active
        self._rec_text = text
        self.update()

    def set_hud(self, text: str) -> None:
        self._hud_text = text

    def set_status_message(self, text: str) -> None:
        self._status_message = text
        self.update()

    def clear_frame(self, msg: str = "等待连接 Osmo Pocket 3…") -> None:
        self._qimg = None
        self._track_box = None
        self._track_state = "idle"
        self._track_label = ""
        self._track_target_norm = None
        self._status_message = msg
        self.update()

    def update_frame(
        self,
        bgr: np.ndarray,
        track_box: Optional[Tuple[int, int, int, int]] = None,
        track_state: str = "idle",
        track_label: str = "",
        track_target_norm: Optional[Tuple[float, float]] = None,
    ) -> None:
        h, w = bgr.shape[:2]
        self._frame_size = (w, h)
        self._track_box = track_box
        self._track_state = track_state
        self._track_label = track_label
        self._track_target_norm = track_target_norm
        rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
        self._qimg = QImage(rgb.data, w, h, 3 * w, QImage.Format.Format_RGB888).copy()
        self.update()

    def _clamp_to_video(self, pos: QPointF) -> QPointF:
        vr = self._video_rect
        if not vr.isValid():
            return pos
        return QPointF(
            max(vr.left(), min(vr.right(), pos.x())),
            max(vr.top(), min(vr.bottom(), pos.y())),
        )

    def mousePressEvent(self, event) -> None:
        if self._loading:
            return
        if event.button() == Qt.MouseButton.LeftButton:
            want_roi = self._box_select_mode or bool(event.modifiers() & Qt.KeyboardModifier.ShiftModifier)
            if want_roi and self._video_rect.isValid():
                pt = self._clamp_to_video(event.position())
                self._selecting_roi = True
                self._roi_start = pt
                self._roi_curr = pt
                self.setCursor(Qt.CursorShape.CrossCursor)
                self.update()
                return
            self._dragging = True
            self._drag_moved = False
            self._drag_origin = event.position()
            self._drag_curr = event.position()
            self.setCursor(Qt.CursorShape.ClosedHandCursor)

    def mouseMoveEvent(self, event) -> None:
        if self._selecting_roi:
            self._roi_curr = self._clamp_to_video(event.position())
            self.update()
            return
        if not self._dragging or self._qimg is None:
            return
        self._drag_curr = event.position()
        dx = self._drag_curr.x() - self._drag_origin.x()
        dy = self._drag_curr.y() - self._drag_origin.y()
        dist = math.hypot(dx, dy)
        dead_r = 10.0
        vr = self._video_rect
        max_r = max(110.0, min(220.0, min(vr.width(), vr.height()) * 0.28)) if vr.isValid() else 160.0
        if dist <= dead_r:
            if self._drag_moved:
                # Pulling back near anchor pauses motion smoothly without releasing mouse
                self.drag_gimbal.emit(0.0, 0.0)
            self.update()
            return
        self._drag_moved = True
        # Smooth circular magnitude (prevents 1.41x diagonal overspeed) with C0 ramp out of deadzone
        eff_dist = min(max_r, dist) - dead_r
        mag = eff_dist / max(1.0, max_r - dead_r)
        nx = (dx / dist) * mag
        ny = (-dy / dist) * mag
        self.drag_gimbal.emit(float(nx), float(ny))
        self.update()

    def mouseReleaseEvent(self, event) -> None:
        if self._selecting_roi:
            self._selecting_roi = False
            self.setCursor(Qt.CursorShape.CrossCursor if self._box_select_mode else Qt.CursorShape.ArrowCursor)
            vr = self._video_rect
            if vr.isValid():
                x1 = min(self._roi_start.x(), self._roi_curr.x())
                y1 = min(self._roi_start.y(), self._roi_curr.y())
                x2 = max(self._roi_start.x(), self._roi_curr.x())
                y2 = max(self._roi_start.y(), self._roi_curr.y())
                rw, rh = x2 - x1, y2 - y1
                if rw >= 18.0 and rh >= 18.0:
                    nx = (x1 - vr.left()) / max(1.0, vr.width())
                    ny = (y1 - vr.top()) / max(1.0, vr.height())
                    nw = rw / max(1.0, vr.width())
                    nh = rh / max(1.0, vr.height())
                    self.roi_selected.emit(float(nx), float(ny), float(nw), float(nh))
            self.update()
            return
        if self._dragging:
            self._dragging = False
            self.setCursor(Qt.CursorShape.CrossCursor if self._box_select_mode else Qt.CursorShape.ArrowCursor)
            self.update()
            if self._drag_moved:
                self.drag_released.emit()
            elif self._video_rect.isValid() and self._video_rect.contains(event.position()):
                nx = (event.position().x() - self._video_rect.left()) / max(1.0, self._video_rect.width())
                ny = (event.position().y() - self._video_rect.top()) / max(1.0, self._video_rect.height())
                self.point_selected.emit(float(nx), float(ny))

    def mouseDoubleClickEvent(self, event) -> None:
        if event.button() == Qt.MouseButton.LeftButton:
            self.double_clicked.emit()

    def wheelEvent(self, event) -> None:
        delta = event.angleDelta().y()
        if delta != 0:
            self.wheel_zoom.emit(1 if delta > 0 else -1)

    def paintEvent(self, event) -> None:
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        p.setRenderHint(QPainter.RenderHint.SmoothPixmapTransform)
        w, h = self.width(), self.height()
        p.fillRect(0, 0, w, h, QColor("#090B0F"))

        if self._qimg is None:
            if self._loading:
                self._draw_loading_overlay(p, w, h)
                return
            # Elegant placeholder state
            p.setPen(QPen(QColor("#222836"), 1.5, Qt.PenStyle.DashLine))
            box = QRectF(w * 0.14, h * 0.16, w * 0.72, h * 0.68)
            p.drawRoundedRect(box, 16, 16)
            p.setPen(QColor("#E8ECF2"))
            p.setFont(QFont("Microsoft YaHei UI", 14, QFont.Weight.Bold))
            p.drawText(QRectF(0, h * 0.5 - 32, w, 30), Qt.AlignmentFlag.AlignCenter, "DJI Osmo Pocket 3")
            p.setPen(QColor("#7E899E"))
            p.setFont(QFont("Microsoft YaHei UI", 10))
            p.drawText(QRectF(40, h * 0.5 + 4, w - 80, 48), Qt.AlignmentFlag.AlignHCenter | Qt.AlignmentFlag.AlignTop | Qt.TextFlag.TextWordWrap, self._status_message)
            return

        # Compute aspect-fit rect
        iw, ih = self._qimg.width(), self._qimg.height()
        scale = min(w / float(iw), h / float(ih))
        dw, dh = iw * scale, ih * scale
        vx, vy = (w - dw) * 0.5, (h - dh) * 0.5
        vr = QRectF(vx, vy, dw, dh)
        self._video_rect = vr
        p.drawImage(vr, self._qimg)

        # Composition guides
        self._draw_guides(p, vr)

        # Subtle canvas drag reticle (anchor ring + circular vector line + speed indicator)
        if self._show_drag_indicator and self._dragging and self._drag_moved:
            ox, oy = self._drag_origin.x(), self._drag_origin.y()
            dx = self._drag_curr.x() - ox
            dy = self._drag_curr.y() - oy
            dist = math.hypot(dx, dy)
            max_r = max(110.0, min(220.0, min(vr.width(), vr.height()) * 0.28))
            clamped = min(dist, max_r)
            ex = ox + (dx / dist * clamped if dist > 1e-3 else 0.0)
            ey = oy + (dy / dist * clamped if dist > 1e-3 else 0.0)
            accent = QColor("#F5A623") if self._drag_inverted else QColor("#00E5B8")

            p.setBrush(QColor(12, 16, 22, 110))
            p.setPen(QPen(QColor(accent.red(), accent.green(), accent.blue(), 130), 1.4))
            p.drawEllipse(QPointF(ox, oy), 11.0, 11.0)
            p.setBrush(Qt.BrushStyle.NoBrush)
            p.setPen(QPen(QColor(255, 255, 255, 42), 1.0, Qt.PenStyle.DashLine))
            p.drawEllipse(QPointF(ox, oy), max_r, max_r)

            p.setPen(QPen(QColor(accent.red(), accent.green(), accent.blue(), 200), 2.4, Qt.PenStyle.SolidLine, Qt.PenCapStyle.RoundCap))
            p.drawLine(QPointF(ox, oy), QPointF(ex, ey))

            p.setBrush(accent)
            p.setPen(QPen(QColor("#FFFFFF"), 1.6))
            p.drawEllipse(QPointF(ex, ey), 7.5, 7.5)

            pct = int(round(max(0.0, (clamped - 10.0) / max(1.0, max_r - 10.0)) * 100.0))
            tag = f"{'反向 ' if self._drag_inverted else ''}{pct}%"
            p.setFont(QFont("Cascadia Mono", 8, QFont.Weight.Bold))
            tw = p.fontMetrics().horizontalAdvance(tag) + 12
            tr = QRectF(ox - tw * 0.5, oy - 34, tw, 18)
            p.setPen(Qt.PenStyle.NoPen)
            p.setBrush(QColor(12, 16, 22, 205))
            p.drawRoundedRect(tr, 5, 5)
            p.setPen(accent)
            p.drawText(tr, Qt.AlignmentFlag.AlignCenter, tag)

        # Target framing reticle while actively tracking
        if self._track_target_norm is not None and self._track_state in ("tracking", "lost"):
            tx = vr.left() + self._track_target_norm[0] * vr.width()
            ty = vr.top() + self._track_target_norm[1] * vr.height()
            p.setPen(QPen(QColor(0, 229, 184, 110), 1.2, Qt.PenStyle.DashLine))
            p.drawLine(QPointF(tx - 14, ty), QPointF(tx + 14, ty))
            p.drawLine(QPointF(tx, ty - 14), QPointF(tx, ty + 14))
            p.setBrush(Qt.BrushStyle.NoBrush)
            p.drawEllipse(QPointF(tx, ty), 5.0, 5.0)

        # Active tracking bounding box
        if self._track_box is not None and self._track_state in ("tracking", "lost"):
            fw, fh = self._frame_size
            bx, by, bw, bh = self._track_box
            rx = vr.left() + bx / float(fw) * vr.width()
            ry = vr.top() + by / float(fh) * vr.height()
            rw = bw / float(fw) * vr.width()
            rh = bh / float(fh) * vr.height()
            box_rect = QRectF(rx, ry, rw, rh)
            is_lost = (self._track_state == "lost")
            col = QColor("#F5A623") if is_lost else QColor("#00E5B8")
            p.setBrush(QColor(245, 166, 35, 18) if is_lost else QColor(0, 229, 184, 18))
            p.setPen(QPen(QColor(col.red(), col.green(), col.blue(), 110), 1.0, Qt.PenStyle.DashLine if is_lost else Qt.PenStyle.SolidLine))
            p.drawRect(box_rect)
            self._draw_corner_box(p, box_rect, col)
            if self._track_label:
                p.setFont(QFont("Microsoft YaHei UI", 8, QFont.Weight.Bold))
                lw = p.fontMetrics().horizontalAdvance(self._track_label) + 12
                ly = max(vr.top() + 4, box_rect.top() - 22)
                tag_rect = QRectF(box_rect.left(), ly, lw, 18)
                p.setPen(Qt.PenStyle.NoPen)
                p.setBrush(QColor(12, 16, 22, 210))
                p.drawRoundedRect(tag_rect, 4, 4)
                p.setPen(col)
                p.drawText(tag_rect, Qt.AlignmentFlag.AlignCenter, self._track_label)

        # Interactive ROI rubber-band selection rectangle
        if self._selecting_roi:
            x1 = min(self._roi_start.x(), self._roi_curr.x())
            y1 = min(self._roi_start.y(), self._roi_curr.y())
            x2 = max(self._roi_start.x(), self._roi_curr.x())
            y2 = max(self._roi_start.y(), self._roi_curr.y())
            sel_rect = QRectF(x1, y1, x2 - x1, y2 - y1)
            p.setBrush(QColor(0, 229, 184, 34))
            p.setPen(QPen(QColor("#00E5B8"), 1.6, Qt.PenStyle.DashLine))
            p.drawRect(sel_rect)
            if sel_rect.width() > 24 and sel_rect.height() > 24:
                self._draw_corner_box(p, sel_rect, QColor("#3FF5D0"))

        # Top-center banner hint while in box-select mode
        if self._box_select_mode and not self._selecting_roi:
            hint = "拖拽框选任意目标开始追踪 · 按 Esc 取消"
            p.setFont(QFont("Microsoft YaHei UI", 9, QFont.Weight.Bold))
            hw = p.fontMetrics().horizontalAdvance(hint) + 26
            hr = QRectF(vr.left() + (vr.width() - hw) * 0.5, vr.top() + 14, hw, 28)
            p.setPen(QPen(QColor("#00D4AA"), 1.2))
            p.setBrush(QColor(12, 18, 22, 220))
            p.drawRoundedRect(hr, 14, 14)
            p.setPen(QColor("#62F7DA"))
            p.drawText(hr, Qt.AlignmentFlag.AlignCenter, hint)

        # Top-left HUD
        if self._monitor.show_hud and self._hud_text:
            p.setFont(QFont("Cascadia Mono", 9, QFont.Weight.DemiBold))
            fm = p.fontMetrics()
            tw = fm.horizontalAdvance(self._hud_text) + 18
            hud_rect = QRectF(vr.left() + 12, vr.top() + 12, tw, 24)
            p.setPen(QPen(QColor(255, 255, 255, 36), 1))
            p.setBrush(QColor(12, 15, 22, 185))
            p.drawRoundedRect(hud_rect, 6, 6)
            p.setPen(QColor("#E8ECF2"))
            p.drawText(hud_rect, Qt.AlignmentFlag.AlignCenter, self._hud_text)

        # Top-right REC indicator on canvas
        if self._is_recording:
            label = f"● REC  {self._rec_text}"
            p.setFont(QFont("Cascadia Mono", 10, QFont.Weight.Bold))
            tw = p.fontMetrics().horizontalAdvance(label) + 20
            rr = QRectF(vr.right() - tw - 12, vr.top() + 12, tw, 26)
            p.setPen(QPen(QColor("#FF5C52"), 1))
            p.setBrush(QColor(35, 10, 12, 210))
            p.drawRoundedRect(rr, 7, 7)
            p.setPen(QColor("#FF6961"))
            p.drawText(rr, Qt.AlignmentFlag.AlignCenter, label)

        # Self-timer countdown badge (centered translucent ring + crisp giant digit)
        if self._countdown_sec > 0:
            cx, cy = vr.center().x(), vr.center().y()
            r = max(46.0, min(vr.width(), vr.height()) * 0.115)
            p.setBrush(QColor(12, 16, 22, 185))
            p.setPen(QPen(QColor("#00E5B8"), 3.5))
            p.drawEllipse(QPointF(cx, cy), r, r)
            font_px = max(36, int(r * 1.15))
            f = QFont("Segoe UI", 10, QFont.Weight.Bold)
            f.setPixelSize(font_px)
            p.setFont(f)
            p.setPen(QColor("#FFFFFF"))
            p.drawText(QRectF(cx - r, cy - r, r * 2.0, r * 2.0), Qt.AlignmentFlag.AlignCenter, str(self._countdown_sec))

        # Camera shutter flash overlay
        if self._flash_alpha > 0.01:
            p.fillRect(vr, QColor(255, 255, 255, int(round(self._flash_alpha * 225))))

        # Frosted dark loading / reconnecting overlay (stays crisp over dimmed last frame)
        if self._loading:
            self._draw_loading_overlay(p, w, h)

    def _draw_loading_overlay(self, p: QPainter, w: int, h: int) -> None:
        p.fillRect(0, 0, w, h, QColor(9, 11, 16, 178))

        cw = min(410.0, max(280.0, w * 0.44))
        ch = 164.0 if self._loading_max_attempts > 1 else 142.0
        cx, cy = w * 0.5, h * 0.5
        card = QRectF(cx - cw * 0.5, cy - ch * 0.5, cw, ch)
        p.setBrush(QColor(18, 22, 31, 240))
        p.setPen(QPen(QColor("#2F384C"), 1.2))
        p.drawRoundedRect(card, 14, 14)

        # Animated anti-aliased teal arc spinner
        sr = 18.0
        sc_y = card.top() + 40.0
        spin_rect = QRectF(cx - sr, sc_y - sr, sr * 2.0, sr * 2.0)
        p.setBrush(Qt.BrushStyle.NoBrush)
        p.setPen(QPen(QColor(255, 255, 255, 28), 3.2))
        p.drawEllipse(spin_rect)
        pen = QPen(QColor("#00E5B8"), 3.2)
        pen.setCapStyle(Qt.PenCapStyle.RoundCap)
        p.setPen(pen)
        p.drawArc(spin_rect, int(-self._spinner_angle * 16), 220 * 16)

        # Title
        p.setFont(QFont("Microsoft YaHei UI", 11, QFont.Weight.Bold))
        p.setPen(QColor("#F2F5FA"))
        title_txt = self._loading_title or "正在连接 Osmo Pocket 3…"
        p.drawText(QRectF(card.left() + 18, card.top() + 72, cw - 36, 26), Qt.AlignmentFlag.AlignCenter, title_txt)

        # Subtitle
        p.setFont(QFont("Microsoft YaHei UI", 9))
        p.setPen(QColor("#8F9BB0"))
        sub_txt = self._loading_subtitle or "正在重新协商 USB 视频流，请稍候…"
        p.drawText(QRectF(card.left() + 18, card.top() + 99, cw - 36, 22), Qt.AlignmentFlag.AlignCenter, sub_txt)

        # Stepped retry progress dots
        if self._loading_max_attempts > 1:
            n = self._loading_max_attempts
            dot_gap = 14.0
            total_w = (n - 1) * dot_gap
            start_x = cx - total_w * 0.5
            dy = card.bottom() - 22.0
            p.setPen(Qt.PenStyle.NoPen)
            for i in range(1, n + 1):
                if i < self._loading_attempt:
                    p.setBrush(QColor("#F5A623"))
                elif i == self._loading_attempt:
                    p.setBrush(QColor("#00E5B8"))
                else:
                    p.setBrush(QColor("#313A4D"))
                p.drawEllipse(QPointF(start_x + (i - 1) * dot_gap, dy), 3.6, 3.6)

    def _draw_guides(self, p: QPainter, vr: QRectF) -> None:
        gm = self._monitor.grid_mode
        if gm == "none":
            return
        pen = QPen(QColor(255, 255, 255, 95), 1.0)
        p.setPen(pen)
        l, t, r, b = vr.left(), vr.top(), vr.right(), vr.bottom()
        w, h = vr.width(), vr.height()
        if gm == "thirds":
            for i in (1, 2):
                p.drawLine(QPointF(l + w * i / 3.0, t), QPointF(l + w * i / 3.0, b))
                p.drawLine(QPointF(l, t + h * i / 3.0), QPointF(r, t + h * i / 3.0))
        elif gm == "golden":
            for f in (0.382, 0.618):
                p.drawLine(QPointF(l + w * f, t), QPointF(l + w * f, b))
                p.drawLine(QPointF(l, t + h * f), QPointF(r, t + h * f))
        elif gm == "crosshair":
            cx, cy = l + w * 0.5, t + h * 0.5
            p.drawLine(QPointF(cx - 26, cy), QPointF(cx + 26, cy))
            p.drawLine(QPointF(cx, cy - 26), QPointF(cx, cy + 26))
            p.setPen(QPen(QColor(255, 255, 255, 50), 1.0, Qt.PenStyle.DashLine))
            p.drawLine(QPointF(cx, t), QPointF(cx, b))
            p.drawLine(QPointF(l, cy), QPointF(r, cy))
        elif gm == "safe":
            p.setPen(QPen(QColor(255, 255, 255, 100), 1.0, Qt.PenStyle.DashLine))
            p.drawRect(vr.adjusted(w * 0.05, h * 0.05, -w * 0.05, -h * 0.05))
            p.setPen(QPen(QColor(245, 166, 35, 120), 1.0, Qt.PenStyle.DashLine))
            p.drawRect(vr.adjusted(w * 0.10, h * 0.10, -w * 0.10, -h * 0.10))
        elif gm == "vertical_9_16" and w > h:
            cw = h * 9.0 / 16.0
            cx = l + (w - cw) * 0.5
            p.fillRect(QRectF(l, t, cx - l, h), QColor(0, 0, 0, 110))
            p.fillRect(QRectF(cx + cw, t, r - (cx + cw), h), QColor(0, 0, 0, 110))
            p.setPen(QPen(QColor("#F5A623"), 1.5))
            p.drawRect(QRectF(cx, t, cw, h))

    @staticmethod
    def _draw_corner_box(p: QPainter, rect: QRectF, color: QColor) -> None:
        clen = max(10.0, min(rect.width(), rect.height()) * 0.22)
        p.setPen(QPen(color, 2.5))
        l, t, r, b = rect.left(), rect.top(), rect.right(), rect.bottom()
        # Top-left
        p.drawLine(QPointF(l, t), QPointF(l + clen, t))
        p.drawLine(QPointF(l, t), QPointF(l, t + clen))
        # Top-right
        p.drawLine(QPointF(r, t), QPointF(r - clen, t))
        p.drawLine(QPointF(r, t), QPointF(r, t + clen))
        # Bottom-left
        p.drawLine(QPointF(l, b), QPointF(l + clen, b))
        p.drawLine(QPointF(l, b), QPointF(l, b - clen))
        # Bottom-right
        p.drawLine(QPointF(r, b), QPointF(r - clen, b))
        p.drawLine(QPointF(r, b), QPointF(r, b - clen))
