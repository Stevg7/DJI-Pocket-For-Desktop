"""Optional virtual camera output (sends processed frames to OBS Virtual Camera via pyvirtualcam)."""
from __future__ import annotations

from typing import Optional

import cv2
import numpy as np

try:
    import pyvirtualcam  # type: ignore
except Exception:
    pyvirtualcam = None


class VirtualCameraOutput:
    """Streams live processed BGR frames into an installed virtual camera backend."""

    def __init__(self) -> None:
        self._cam = None
        self._size = (0, 0)

    @staticmethod
    def is_available() -> bool:
        return pyvirtualcam is not None

    @property
    def is_active(self) -> bool:
        return self._cam is not None

    @property
    def device_name(self) -> str:
        return getattr(self._cam, "device", "") if self._cam is not None else ""

    def start(self, width: int, height: int, fps: int = 30) -> tuple[bool, str]:
        if pyvirtualcam is None:
            return False, "未安装 pyvirtualcam，请先执行 pip install pyvirtualcam"
        self.stop()
        try:
            self._cam = pyvirtualcam.Camera(
                width=width,
                height=height,
                fps=max(15, min(60, fps)),
                fmt=pyvirtualcam.PixelFormat.BGR,
                print_fps=False,
            )
            self._size = (width, height)
            return True, self._cam.device
        except Exception as exc:
            self._cam = None
            return False, f"启动虚拟摄像头失败（请确认已安装 OBS Virtual Camera）: {exc}"

    def send(self, bgr: np.ndarray) -> None:
        cam = self._cam
        if cam is None:
            return
        try:
            frame = bgr
            if frame.shape[1] != self._size[0] or frame.shape[0] != self._size[1]:
                frame = cv2.resize(frame, self._size, interpolation=cv2.INTER_LINEAR)
            if not frame.flags["C_CONTIGUOUS"]:
                frame = np.ascontiguousarray(frame)
            cam.send(frame)
        except Exception:
            pass

    def stop(self) -> None:
        if self._cam is not None:
            try:
                self._cam.close()
            except Exception:
                pass
            self._cam = None
            self._size = (0, 0)
