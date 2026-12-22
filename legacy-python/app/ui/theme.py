"""Sleek dark cinema studio theme inspired by DJI Mimo & modern pro camera desks."""
from __future__ import annotations

from pathlib import Path

_ASSETS_DIR = (Path(__file__).resolve().parent / "assets").as_posix()

APP_QSS = """
* {
    font-family: "Microsoft YaHei UI", "Segoe UI", "PingFang SC", sans-serif;
    font-size: 12px;
    color: #E8ECF2;
    outline: none;
}

QMainWindow, QDialog {
    background-color: #0D0F14;
}

QWidget#TopBar {
    background-color: #13161E;
    border-bottom: 1px solid #222734;
}

QWidget#BottomBar {
    background-color: #11141B;
    border-top: 1px solid #202532;
}

QWidget#InspectorPanel {
    background-color: #141720;
    border-left: 1px solid #222734;
}

QLabel {
    background: transparent;
}

QScrollArea, QScrollArea > QWidget, QScrollArea > QWidget > QWidget {
    border: none;
    background-color: #141720;
}

QWidget#TabPage, QWidget#ScrollViewport {
    background-color: #141720;
}

QWidget#FloatingActionPill {
    background-color: #141822;
    border: 1px solid #2F374A;
    border-radius: 26px;
}

QWidget#Card {
    background-color: #1A1E29;
    border: 1px solid #262C3B;
    border-radius: 10px;
}

QLabel#BrandTitle {
    font-size: 15px;
    font-weight: 700;
    color: #FFFFFF;
    letter-spacing: 0.3px;
}

QLabel#BrandBadge {
    background-color: #F5A623;
    color: #0D0F14;
    font-size: 10px;
    font-weight: 700;
    padding: 2px 6px;
    border-radius: 4px;
}

QLabel#SectionTitle {
    font-size: 11px;
    font-weight: 700;
    color: #8A95A8;
    letter-spacing: 0.8px;
}

QLabel#MutedText {
    color: #7E899E;
    font-size: 11px;
}

QLabel#ValueBadge {
    color: #F2F5FA;
    font-family: "Cascadia Mono", "Consolas", monospace;
    font-size: 11px;
    font-weight: 600;
    background-color: #222836;
    border-radius: 5px;
    padding: 2px 6px;
}

QLabel#StatusPillOk {
    background-color: rgba(0, 212, 170, 32);
    border: 1px solid rgba(0, 212, 170, 95);
    color: #2CE6C0;
    font-size: 11px;
    font-weight: 600;
    border-radius: 12px;
    padding: 4px 10px;
}

QLabel#StatusPillOff {
    background-color: rgba(255, 107, 107, 28);
    border: 1px solid rgba(255, 107, 107, 90);
    color: #FF8A8A;
    font-size: 11px;
    font-weight: 600;
    border-radius: 12px;
    padding: 4px 10px;
}

QLabel#RecBadge {
    background-color: rgba(255, 69, 58, 38);
    border: 1px solid rgba(255, 69, 58, 130);
    color: #FF6B63;
    font-family: "Cascadia Mono", "Consolas", monospace;
    font-size: 11px;
    font-weight: 700;
    border-radius: 10px;
    padding: 3px 9px;
}

QPushButton {
    background-color: #222735;
    border: 1px solid #2F3648;
    border-radius: 8px;
    color: #E8ECF2;
    padding: 6px 12px;
    font-weight: 600;
}

QPushButton:hover {
    background-color: #2B3244;
    border-color: #3E4860;
}

QPushButton:pressed {
    background-color: #1D222E;
}

QPushButton:checked {
    background-color: rgba(0, 212, 170, 36);
    border-color: #00D4AA;
    color: #4BF0CE;
}

QPushButton:disabled {
    background-color: #171A23;
    border-color: #222734;
    color: #555E70;
}

QPushButton#AccentBtn {
    background-color: #00C49E;
    border: 1px solid #00D9AE;
    color: #0A1412;
    font-weight: 700;
}

QPushButton#AccentBtn:hover {
    background-color: #15D6B0;
}

QPushButton#AmberBtn {
    background-color: rgba(245, 166, 35, 34);
    border: 1px solid rgba(245, 166, 35, 120);
    color: #FFCA62;
}

QPushButton#AmberBtn:hover {
    background-color: rgba(245, 166, 35, 56);
}

QPushButton#DangerBtn {
    background-color: rgba(255, 77, 79, 28);
    border: 1px solid rgba(255, 77, 79, 95);
    color: #FF8888;
}

QPushButton#DangerBtn:hover {
    background-color: rgba(255, 77, 79, 52);
}

QPushButton#ShutterBtn {
    background-color: #F4F6FA;
    border: 3px solid #4A536A;
    border-radius: 20px;
    color: #0D0F14;
    font-weight: 700;
    font-size: 12px;
    min-width: 34px;
    max-width: 34px;
    min-height: 34px;
    max-height: 34px;
    padding: 0px;
}

QPushButton#RecordBtn {
    background-color: #E63946;
    border: 3px solid #4A536A;
    border-radius: 21px;
    color: #FFFFFF;
    font-weight: 700;
    font-size: 12px;
    min-width: 36px;
    max-width: 36px;
    min-height: 36px;
    max-height: 36px;
    padding: 0px;
}

QPushButton#ShutterBtn:hover {
    background-color: #FFFFFF;
    border-color: #00D4AA;
}

QPushButton#RecordBtn:hover {
    background-color: #FF4C59;
    border-color: #6B7489;
}

QPushButton#RecordBtn:checked {
    background-color: #FF3B30;
    border: 3px solid #FF9E99;
    border-radius: 10px;
}

QPushButton#PillBtn {
    background-color: transparent;
    border: 1px solid transparent;
    border-radius: 16px;
    color: #C7D0DF;
    padding: 6px 11px;
    font-weight: 600;
}

QPushButton#PillBtn:hover {
    background-color: #252B3A;
    color: #FFFFFF;
}

QPushButton#PillBtn:checked {
    background-color: rgba(0, 212, 170, 38);
    border-color: #00D4AA;
    color: #3BF0CB;
}

QPushButton#PresetChip {
    background-color: #1F2432;
    border: 1px solid #2E3547;
    border-radius: 8px;
    padding: 6px 8px;
    text-align: left;
    font-weight: 600;
    font-size: 11px;
}

QPushButton#PresetChip:hover {
    background-color: #283044;
    border-color: #F5A623;
    color: #FFFFFF;
}

QComboBox, QLineEdit {
    background-color: #1E2330;
    border: 1px solid #2F3648;
    border-radius: 7px;
    padding: 5px 9px;
    color: #E8ECF2;
    selection-background-color: #00C49E;
}

QComboBox:hover, QLineEdit:focus {
    border-color: #00C49E;
}

QComboBox:disabled {
    background-color: #181C26;
    border-color: #252B39;
    color: #96A1B5;
}

QComboBox::drop-down:disabled {
    width: 0px;
}

QComboBox::down-arrow:disabled {
    image: none;
    width: 0px;
}

QComboBox::drop-down {
    border: none;
    width: 22px;
    subcontrol-origin: padding;
    subcontrol-position: top right;
}

QComboBox::down-arrow {
    image: url(__ASSETS__/chevron_down.svg);
    width: 11px;
    height: 11px;
    margin-right: 6px;
}

QComboBox QAbstractItemView {
    background-color: #1A1F2B;
    border: 1px solid #2F3648;
    selection-background-color: #00B894;
    selection-color: #091210;
    padding: 4px;
}

QTabWidget::pane {
    border: none;
    background: transparent;
}

QTabBar {
    background-color: #10131A;
    border-bottom: 1px solid #222734;
}

QTabBar::tab {
    background: transparent;
    color: #7E899E;
    padding: 10px 14px;
    font-weight: 600;
    border-bottom: 2px solid transparent;
}

QTabBar::tab:hover {
    color: #C7D0DF;
}

QTabBar::tab:selected {
    color: #FFFFFF;
    border-bottom: 2px solid #00D4AA;
}

QSlider::groove:horizontal {
    border: none;
    height: 4px;
    background: #2A3142;
    border-radius: 2px;
}

QSlider::sub-page:horizontal {
    background: #00C9A2;
    border-radius: 2px;
}

QSlider::handle:horizontal {
    background: #F4F6FA;
    border: 2px solid #00C9A2;
    width: 14px;
    height: 14px;
    margin: -6px 0;
    border-radius: 8px;
}

QSlider::handle:horizontal:hover {
    background: #FFFFFF;
    border-color: #36F2CC;
}

QCheckBox {
    spacing: 8px;
    color: #D2D9E5;
}

QCheckBox::indicator {
    width: 16px;
    height: 16px;
    border-radius: 4px;
    border: 1px solid #3B4357;
    background: #1B202C;
}

QCheckBox::indicator:checked {
    background: #00C49E;
    border-color: #00D9AE;
    image: url(__ASSETS__/check.svg);
}

QScrollArea {
    border: none;
    background-color: #141720;
}

QScrollBar:vertical {
    background: transparent;
    width: 7px;
    margin: 2px;
}

QScrollBar::handle:vertical {
    background: #2C3344;
    border-radius: 3px;
    min-height: 24px;
}

QScrollBar::handle:vertical:hover {
    background: #404A62;
}

QScrollBar::add-line:vertical, QScrollBar::sub-line:vertical {
    height: 0;
}

QToolTip {
    background-color: #1D2230;
    color: #F0F3F8;
    border: 1px solid #353E52;
    border-radius: 5px;
    padding: 4px 8px;
}
""".replace("__ASSETS__", _ASSETS_DIR)
