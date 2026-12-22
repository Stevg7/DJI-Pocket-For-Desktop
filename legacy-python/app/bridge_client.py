"""Client wrapper for native PocketBridge.exe (DirectShow IAMCameraControl + WASAPI)."""
from __future__ import annotations

import json
import subprocess
import threading
import time
from pathlib import Path
from typing import Any, Callable, Dict, Optional

from PySide6.QtCore import QObject, Signal

APP_ROOT = Path(__file__).resolve().parent.parent
BRIDGE_EXE = APP_ROOT / "native" / "PocketBridge.exe"


class PocketBridgeClient(QObject):
    """Communicates with PocketBridge.exe over stdio JSON lines."""

    pose_updated = Signal(dict)        # {"pan": 0, "tilt": 0, "roll": 0, "zoom": 100}
    audio_meter = Signal(dict)         # {"peak": 0..1, "left": 0..1, "right": 0..1, "muted": bool}
    device_lost = Signal(str)
    bridge_error = Signal(str)

    def __init__(self, parent: Optional[QObject] = None) -> None:
        super().__init__(parent)
        self._proc: Optional[subprocess.Popen[str]] = None
        self._reader_thread: Optional[threading.Thread] = None
        self._write_lock = threading.Lock()
        self._pending_lock = threading.Lock()
        self._pending: Dict[int, tuple[threading.Event, Dict[str, Any]]] = {}
        self._seq = 0
        self._ready_event = threading.Event()
        self._stopping = False

    def start(self, timeout: float = 5.0) -> bool:
        if self._proc is not None and self._proc.poll() is None:
            return True
        if not BRIDGE_EXE.exists():
            self.bridge_error.emit(f"未找到原生桥接程序: {BRIDGE_EXE}")
            return False

        self._stopping = False
        self._ready_event.clear()
        creationflags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
        try:
            self._proc = subprocess.Popen(
                [str(BRIDGE_EXE)],
                stdin=subprocess.PIPE,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                text=True,
                encoding="utf-8",
                errors="replace",
                bufsize=1,
                creationflags=creationflags,
            )
        except Exception as exc:
            self.bridge_error.emit(f"启动 PocketBridge.exe 失败: {exc}")
            return False

        self._reader_thread = threading.Thread(target=self._read_loop, daemon=True)
        self._reader_thread.start()
        if not self._ready_event.wait(timeout):
            self.bridge_error.emit("PocketBridge.exe 启动超时")
            return False
        return True

    def stop(self) -> None:
        self._stopping = True
        proc = self._proc
        if proc is None:
            return
        try:
            self.send_async({"cmd": "quit"})
            proc.wait(timeout=1.5)
        except Exception:
            try:
                proc.kill()
            except Exception:
                pass
        finally:
            self._proc = None

    def _read_loop(self) -> None:
        proc = self._proc
        if proc is None or proc.stdout is None:
            return
        while not self._stopping:
            line = proc.stdout.readline()
            if not line:
                break
            line = line.strip()
            if not line:
                continue
            try:
                msg = json.loads(line)
            except Exception:
                continue

            evt = msg.get("event")
            if evt == "ready":
                self._ready_event.set()
                continue
            if evt == "pose":
                axes = msg.get("axes")
                if isinstance(axes, dict):
                    self.pose_updated.emit(axes)
                continue
            if evt == "audio_meter":
                self.audio_meter.emit(msg)
                continue
            if evt == "device_lost":
                self.device_lost.emit(str(msg.get("reason", "设备已断开")))
                continue

            req_id = msg.get("id")
            if req_id is not None:
                with self._pending_lock:
                    slot = self._pending.pop(int(req_id), None)
                if slot is not None:
                    ev, box = slot
                    box.update(msg)
                    ev.set()

        # Wake any waiting callers
        with self._pending_lock:
            for ev, box in self._pending.values():
                box["ok"] = False
                box["error"] = "桥接进程已退出"
                ev.set()
            self._pending.clear()

    def send_async(self, payload: Dict[str, Any]) -> None:
        """Fire-and-forget command (low latency for joystick/velocity)."""
        proc = self._proc
        if proc is None or proc.stdin is None or proc.poll() is not None:
            return
        line = json.dumps(payload, ensure_ascii=False)
        try:
            with self._write_lock:
                proc.stdin.write(line + "\n")
                proc.stdin.flush()
        except Exception:
            pass

    def call(self, payload: Dict[str, Any], timeout: float = 4.0) -> Dict[str, Any]:
        proc = self._proc
        if proc is None or proc.stdin is None or proc.poll() is not None:
            return {"ok": False, "error": "桥接进程未运行"}
        with self._pending_lock:
            self._seq += 1
            req_id = self._seq
            ev = threading.Event()
            box: Dict[str, Any] = {}
            self._pending[req_id] = (ev, box)

        msg = dict(payload)
        msg["id"] = req_id
        line = json.dumps(msg, ensure_ascii=False)
        try:
            with self._write_lock:
                proc.stdin.write(line + "\n")
                proc.stdin.flush()
        except Exception as exc:
            with self._pending_lock:
                self._pending.pop(req_id, None)
            return {"ok": False, "error": str(exc)}

        if not ev.wait(timeout):
            with self._pending_lock:
                self._pending.pop(req_id, None)
            return {"ok": False, "error": "命令响应超时"}
        return box

    # Convenience API
    def list_devices(self, include_formats: bool = True) -> Dict[str, Any]:
        return self.call({"cmd": "list_devices", "formats": include_formats}, timeout=6.0)

    def connect_video(self, device: str = "") -> Dict[str, Any]:
        return self.call({"cmd": "connect", "device": device}, timeout=6.0)

    def disconnect_video(self) -> Dict[str, Any]:
        return self.call({"cmd": "disconnect"})

    def connect_audio(self, device: str = "") -> Dict[str, Any]:
        return self.call({"cmd": "connect_audio", "device": device})

    def set_audio_volume(self, volume: float) -> Dict[str, Any]:
        return self.call({"cmd": "set_audio_volume", "volume": float(volume)})

    def set_audio_mute(self, muted: bool) -> Dict[str, Any]:
        return self.call({"cmd": "set_audio_mute", "muted": bool(muted)})

    def get_axes(self) -> Dict[str, Any]:
        return self.call({"cmd": "get"})

    def set_poll(self, enabled: bool) -> Dict[str, Any]:
        return self.call({"cmd": "set_poll", "enabled": bool(enabled)})

    def set_zoom_max(self, max_val: int) -> Dict[str, Any]:
        return self.call({"cmd": "set_zoom_max", "max": int(max_val)})

    def set_axes(self, **kwargs: int) -> None:
        cmd: Dict[str, Any] = {"cmd": "set"}
        cmd.update(kwargs)
        self.send_async(cmd)

    def move_to(self, speed: float = 100.0, **kwargs: float) -> None:
        cmd: Dict[str, Any] = {"cmd": "move_to", "speed": float(speed)}
        cmd.update(kwargs)
        self.send_async(cmd)

    def set_velocity(self, pan: float = 0.0, tilt: float = 0.0, roll: float = 0.0, zoom: float = 0.0) -> None:
        self.send_async({"cmd": "velocity", "pan": pan, "tilt": tilt, "roll": roll, "zoom": zoom})

    def stop_motion(self) -> None:
        self.send_async({"cmd": "stop"})

    def recenter(self, include_zoom: bool = False, speed: float = 120.0) -> None:
        self.send_async({"cmd": "recenter", "zoom": include_zoom, "speed": float(speed)})

    def selfie_flip(self) -> None:
        self.send_async({"cmd": "selfie_flip"})
