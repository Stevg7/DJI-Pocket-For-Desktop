"""Diagnostic dialog displaying live Pocket 3 USB/UVC capabilities."""
from __future__ import annotations

from typing import Any, Dict

from PySide6.QtWidgets import (
    QDialog,
    QHBoxLayout,
    QLabel,
    QPushButton,
    QTextEdit,
    QVBoxLayout,
)


class CapabilityDialog(QDialog):
    """Shows real-time probed UVC CameraControl, VideoProcAmp, XU, and stream formats."""

    def __init__(self, probe_data: Dict[str, Any], parent=None) -> None:
        super().__init__(parent)
        self.setWindowTitle("设备能力自检报告 — USB UVC / UAC")
        self.resize(620, 500)

        layout = QVBoxLayout(self)
        layout.setContentsMargins(16, 16, 16, 16)
        layout.setSpacing(10)

        title = QLabel("Osmo Pocket 3 USB 实机硬件能力矩阵")
        title.setStyleSheet("font-size: 14px; font-weight: 700; color: #FFFFFF;")
        layout.addWidget(title)

        desc = QLabel("以下数据直接读取自当前连接设备的 DirectShow / UVC 驱动接口（可用于区分硬件直控与软件增强能力）。")
        desc.setWordWrap(True)
        desc.setStyleSheet("color: #8A95A8; font-size: 11px;")
        layout.addWidget(desc)

        text = QTextEdit()
        text.setReadOnly(True)
        text.setStyleSheet(
            "background-color: #13161E; border: 1px solid #282F40; border-radius: 8px; "
            "font-family: 'Cascadia Mono', 'Consolas', monospace; font-size: 12px; padding: 10px; color: #DCE3EE;"
        )
        text.setPlainText(self._format_report(probe_data))
        layout.addWidget(text, 1)

        btn_row = QHBoxLayout()
        btn_row.addStretch(1)
        close_btn = QPushButton("关闭")
        close_btn.setObjectName("AccentBtn")
        close_btn.clicked.connect(self.accept)
        btn_row.addWidget(close_btn)
        layout.addLayout(btn_row)

    @staticmethod
    def _format_report(d: Dict[str, Any]) -> str:
        if not d or not d.get("ok"):
            return "当前未连接设备，或探测失败：\n" + str(d.get("error", "未知错误"))

        lines = [
            f"设备名称: {d.get('name', '-')}",
            f"设备路径: {d.get('path', '-')}",
            "",
            "[1] UVC 实体云台与变焦 (IAMCameraControl)",
        ]
        axes = d.get("axes") or {}
        for k in ("pan", "tilt", "roll", "zoom"):
            a = axes.get(k) or {}
            if a.get("supported"):
                lines.append(
                    f"  ✅ {k.upper():<5}: 范围 [{a.get('min')}, {a.get('max')}] "
                    f"步进={a.get('step')} 默认={a.get('default')} 当前={a.get('current')}"
                )
            else:
                lines.append(f"  ❌ {k.upper():<5}: 不支持")

        lines.append("")
        lines.append("[2] 其他 UVC CameraControl 属性")
        extra = d.get("extraCameraControl") or {}
        sup_extra = [k for k, v in extra.items() if v]
        lines.append("  支持: " + (", ".join(sup_extra) if sup_extra else "无（固件未开放曝光/对焦/光圈直控）"))

        lines.append("")
        lines.append("[3] UVC 画面属性 (IAMVideoProcAmp)")
        if d.get("videoProcAmpAvailable"):
            amp = d.get("videoProcAmp") or {}
            sup_amp = [k for k, v in amp.items() if v]
            lines.append("  支持: " + (", ".join(sup_amp) if sup_amp else "无"))
        else:
            lines.append("  ❌ 固件未提供硬件 VideoProcAmp（本应用已启用实时软件调色与 LUT 引擎替代）")

        lines.append("")
        lines.append("[4] UVC 扩展单元 (Extension Unit GUID)")
        xus = d.get("extensionUnits") or []
        if xus:
            for g in xus:
                note = " (标准 H.264 编码控制 XU)" if g.lower() == "41769ea2-04de-e347-8b2b-f4341aff003b" else ""
                lines.append(f"  • {g}{note}")
        else:
            lines.append("  无")

        lines.append("")
        lines.append("[5] 视频输出规格 (IAMStreamConfig)")
        for fmt in d.get("formats") or []:
            orient = "竖屏" if fmt.get("vertical") else "横屏"
            lines.append(
                f"  • {fmt.get('codec', ''):<4}  {fmt.get('width')}x{fmt.get('height'):<4} ({orient})  "
                f"FPS {int(fmt.get('minFps', 0))}-{int(fmt.get('maxFps', 0))} (默认 {int(fmt.get('defaultFps', 0))})"
            )
        return "\n".join(lines)
