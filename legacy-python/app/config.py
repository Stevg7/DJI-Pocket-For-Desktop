"""Persistent configuration and gimbal/color presets for DJI Osmo Mimo Desktop."""
from __future__ import annotations

import json
import os
from dataclasses import asdict, dataclass, field
from pathlib import Path
from typing import Any, Dict, List

APP_ROOT = Path(__file__).resolve().parent.parent
CONFIG_DIR = APP_ROOT / "config"
CONFIG_FILE = CONFIG_DIR / "settings.json"
DEFAULT_CAPTURE_DIR = Path.home() / "Videos" / "DJI Osmo Mimo"
DEFAULT_SNAPSHOT_DIR = Path.home() / "Pictures" / "DJI Osmo Mimo"


@dataclass
class GimbalPreset:
    name: str
    pan: int = 0
    tilt: int = 0
    roll: int = 0
    zoom: int = 100


@dataclass
class ColorSettings:
    profile: str = "off"          # off | dlog_m | hlg | lut
    lut_path: str = ""
    lut_intensity: float = 1.0    # 0.0 .. 1.0
    ev: float = 0.0               # -2.0 .. +2.0
    brightness: int = 0           # -50 .. +50
    contrast: int = 0             # -50 .. +50
    saturation: int = 0           # -100 .. +100
    gamma: float = 1.0            # 0.5 .. 2.0
    temperature: int = 0          # -100 (cool) .. +100 (warm)
    tint: int = 0                 # -100 (green) .. +100 (magenta)
    sharpness: int = 0            # 0 .. 100
    mirror_h: bool = False
    flip_v: bool = False
    rotate_deg: int = 0           # 0 | 90 | 180 | 270


@dataclass
class MonitorSettings:
    grid_mode: str = "none"       # none | thirds | golden | crosshair | safe | vertical_9_16
    zebra_enabled: bool = False
    zebra_threshold: int = 95     # 70 .. 100 (%)
    false_color: bool = False
    focus_peaking: bool = False
    peaking_color: str = "red"    # red | green | cyan
    peaking_threshold: int = 45   # 15 .. 120
    show_histogram: bool = False
    show_waveform: bool = False
    show_hud: bool = True


@dataclass
class TrackingSettings:
    enabled: bool = False
    mode: str = "object"          # object | face
    algorithm: str = "csrt"       # csrt | kcf
    framing: str = "center"       # center | left | right
    headroom: float = 0.36        # target eye/face Y ratio (0.20 .. 0.55)
    target_y: float = 0.50        # target object center Y ratio
    sensitivity: float = 1.0      # 0.3 .. 2.2
    deadzone: float = 0.06        # normalized frame fraction
    auto_zoom: bool = False
    target_face_ratio: float = 0.24


@dataclass
class RecordingSettings:
    record_dir: str = str(DEFAULT_CAPTURE_DIR)
    snapshot_dir: str = str(DEFAULT_SNAPSHOT_DIR)
    container: str = "mp4"        # mp4 | mkv
    video_bitrate_mbps: int = 16
    apply_color_to_record: bool = True
    record_audio: bool = True
    snapshot_format: str = "png"  # png | jpg
    jpeg_quality: int = 95
    snapshot_timer_sec: int = 0   # 0 | 3 | 5 | 10


@dataclass
class AppSettings:
    preferred_video_device: str = ""
    preferred_audio_device: str = ""
    preferred_codec: str = "MJPG"     # MJPG | H264
    preferred_width: int = 1920
    preferred_height: int = 1080
    preferred_fps: int = 30
    gimbal_speed: float = 65.0        # deg/s base speed for joystick / keyboard
    gimbal_smooth_speed: float = 100.0
    joystick_expanded: bool = False
    invert_drag_x: bool = False
    invert_drag_y: bool = False
    show_drag_indicator: bool = True
    virtual_cam_enabled: bool = False
    color: ColorSettings = field(default_factory=ColorSettings)
    monitor: MonitorSettings = field(default_factory=MonitorSettings)
    tracking: TrackingSettings = field(default_factory=TrackingSettings)
    recording: RecordingSettings = field(default_factory=RecordingSettings)
    presets: List[GimbalPreset] = field(default_factory=lambda: [
        GimbalPreset(name="正中机位", pan=0, tilt=0, roll=0, zoom=100),
        GimbalPreset(name="桌面俯拍", pan=0, tilt=-35, roll=0, zoom=115),
        GimbalPreset(name="自拍机位", pan=180, tilt=5, roll=0, zoom=100),
        GimbalPreset(name="特写 2x", pan=0, tilt=0, roll=0, zoom=200),
    ])


def _merge_dataclass(cls, raw: Dict[str, Any]):
    valid = {f.name for f in cls.__dataclass_fields__.values()}  # type: ignore[attr-defined]
    filtered = {k: v for k, v in (raw or {}).items() if k in valid}
    return cls(**filtered)


def load_settings() -> AppSettings:
    try:
        if CONFIG_FILE.exists():
            data = json.loads(CONFIG_FILE.read_text(encoding="utf-8"))
            s = AppSettings(
                preferred_video_device=data.get("preferred_video_device", ""),
                preferred_audio_device=data.get("preferred_audio_device", ""),
                preferred_codec=data.get("preferred_codec", "MJPG"),
                preferred_width=int(data.get("preferred_width", 1920)),
                preferred_height=int(data.get("preferred_height", 1080)),
                preferred_fps=int(data.get("preferred_fps", 30)),
                gimbal_speed=float(data.get("gimbal_speed", 65.0)),
                gimbal_smooth_speed=float(data.get("gimbal_smooth_speed", 100.0)),
                joystick_expanded=bool(data.get("joystick_expanded", False)),
                invert_drag_x=bool(data.get("invert_drag_x", False)),
                invert_drag_y=bool(data.get("invert_drag_y", False)),
                show_drag_indicator=bool(data.get("show_drag_indicator", True)),
                virtual_cam_enabled=bool(data.get("virtual_cam_enabled", False)),
                color=_merge_dataclass(ColorSettings, data.get("color", {})),
                monitor=_merge_dataclass(MonitorSettings, data.get("monitor", {})),
                tracking=_merge_dataclass(TrackingSettings, data.get("tracking", {})),
                recording=_merge_dataclass(RecordingSettings, data.get("recording", {})),
            )
            raw_presets = data.get("presets")
            if isinstance(raw_presets, list) and raw_presets:
                s.presets = [_merge_dataclass(GimbalPreset, p) for p in raw_presets]
            return s
    except Exception:
        pass
    return AppSettings()


def save_settings(settings: AppSettings) -> None:
    try:
        CONFIG_DIR.mkdir(parents=True, exist_ok=True)
        payload = asdict(settings)
        tmp = CONFIG_FILE.with_suffix(".tmp")
        tmp.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")
        os.replace(tmp, CONFIG_FILE)
    except Exception:
        pass
