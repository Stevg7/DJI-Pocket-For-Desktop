"""Entrypoint for DJI Osmo Mimo Desktop."""
from __future__ import annotations

import ctypes
import sys
from pathlib import Path

from PySide6.QtCore import Qt
from PySide6.QtGui import QFont, QIcon
from PySide6.QtWidgets import QApplication

from app.ui.main_window import MainWindow


def _resolve_app_icon() -> Path:
    assets_dir = Path(__file__).resolve().parent / "ui" / "assets"
    ico = assets_dir / "app_icon.ico"
    if ico.exists():
        return ico
    return assets_dir / "app_icon.png"


def main() -> int:
    if sys.platform == "win32":
        try:
            ctypes.windll.shell32.SetCurrentProcessExplicitAppUserModelID(
                "OsmoMimo.Pocket3.Desktop"
            )
        except Exception:
            pass

    QApplication.setHighDpiScaleFactorRoundingPolicy(
        Qt.HighDpiScaleFactorRoundingPolicy.PassThrough
    )
    app = QApplication(sys.argv)
    app.setApplicationName("DJI Osmo Mimo Desktop")
    app.setFont(QFont("Microsoft YaHei UI", 9))

    icon_path = _resolve_app_icon()
    if icon_path.exists():
        app.setWindowIcon(QIcon(str(icon_path)))

    win = MainWindow()
    win.show()
    return app.exec()


if __name__ == "__main__":
    raise SystemExit(main())
