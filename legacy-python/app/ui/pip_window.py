"""Frameless always-on-top mini PiP monitor window with quick hover controls."""
from __future__ import annotations

from typing import Optional

import cv2
import numpy as np
from PySide6.QtCore import QPoint, QRectF, Qt, Signal
from PySide6.QtGui import QColor, QImage, QPainter, QPen
from PySide6.QtWidgets import QHBoxLayout, QPushButton, QVBoxLayout, QWidget


class PipMonitorWindow(QWidget):
    """Floating compact monitor window for desk setups and multitasking."""

    closed_pip = Signal()
    recenter_requested = Signal()
    zoom_step = Signal(int)

    def __init__(self, parent: Optional[QWidget] = None) -> None:
        super().__init__(parent)
        self.setWindowFlags(
            Qt.WindowType.Window
            | Qt.WindowType.FramelessWindowHint
            | Qt.WindowType.WindowStaysOnTopHint
            | Qt.WindowType.Tool
        )
        self.setAttribute(Qt.WidgetAttribute.WA_TranslucentBackground, False)
        self.setMinimumSize(280, 158)
        self.resize(384, 216)
        self._qimg: Optional[QImage] = None
        self._drag_pos: Optional[QPoint] = None
        self._hover = False

        layout = QVBoxLayout(self)
        layout.setContentsMargins(8, 8, 8, 8)
        layout.addStretch(1)

        self._bar = QWidget(self)
        self._bar.setStyleSheet(
            "background-color: rgba(15, 18, 25, 220); border: 1px solid #2D3446; border-radius: 14px;"
        )
        bar_l = QHBoxLayout(self._bar)
        bar_l.setContentsMargins(6, 3, 6, 3)
        bar_l.setSpacing(4)

        btn_style = (
            "QPushButton { background: transparent; border: none; color: #E8ECF2; padding: 3px 7px; font-weight: 600; border-radius: 8px; }"
            "QPushButton:hover { background: rgba(0, 212, 170, 50); color: #FFFFFF; }"
        )
        self._btn_center = QPushButton("回中")
        self._btn_z_out = QPushButton("－")
        self._btn_z_in = QPushButton("＋")
        self._btn_close = QPushButton("返回主窗")
        for b in (self._btn_center, self._btn_z_out, self._btn_z_in, self._btn_close):
            b.setStyleSheet(btn_style)
            bar_l.addWidget(b)

        self._btn_center.clicked.connect(self.recenter_requested.emit)
        self._btn_z_out.clicked.connect(lambda: self.zoom_step.emit(-15))
        self._btn_z_in.clicked.connect(lambda: self.zoom_step.emit(15))
        self._btn_close.clicked.connect(self.close)

        row = QHBoxLayout()
        row.addStretch(1)
        row.addWidget(self._bar)
        row.addStretch(1)
        layout.addLayout(row)
        self._bar.setVisible(False)

    def update_frame(self, bgr: np.ndarray) -> None:
        rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
        h, w = rgb.shape[:2]
        self._qimg = QImage(rgb.data, w, h, 3 * w, QImage.Format.Format_RGB888).copy()
        self.update()

    def enterEvent(self, event) -> None:
        self._hover = True
        self._bar.setVisible(True)
        super().enterEvent(event)

    def leaveEvent(self, event) -> None:
        self._hover = False
        self._bar.setVisible(False)
        super().leaveEvent(event)

    def mousePressEvent(self, event) -> None:
        if event.button() == Qt.MouseButton.LeftButton:
            self._drag_pos = event.globalPosition().toPoint() - self.frameGeometry().topLeft()

    def mouseMoveEvent(self, event) -> None:
        if self._drag_pos is not None and event.buttons() & Qt.MouseButton.LeftButton:
            self.move(event.globalPosition().toPoint() - self._drag_pos)

    def mouseReleaseEvent(self, event) -> None:
        self._drag_pos = None

    def mouseDoubleClickEvent(self, event) -> None:
        self.close()

    def wheelEvent(self, event) -> None:
        self.zoom_step.emit(10 if event.angleDelta().y() > 0 else -10)

    def closeEvent(self, event) -> None:
        self.closed_pip.emit()
        super().closeEvent(event)

    def paintEvent(self, event) -> None:
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        p.setRenderHint(QPainter.RenderHint.SmoothPixmapTransform)
        p.fillRect(self.rect(), QColor("#090B0F"))
        if self._qimg is not None:
            iw, ih = self._qimg.width(), self._qimg.height()
            s = min(self.width() / float(iw), self.height() / float(ih))
            dw, dh = iw * s, ih * s
            p.drawImage(QRectF((self.width() - dw) * 0.5, (self.height() - dh) * 0.5, dw, dh), self._qimg)
        p.setPen(QPen(QColor("#00C49E" if self._hover else "#2F374A"), 2))
        p.drawRect(self.rect().adjusted(1, 1, -1, -1))
