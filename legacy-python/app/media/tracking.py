"""PC-side object tracking (CSRT / KCF ROI box selection) and auto face framing."""
from __future__ import annotations

import time
from dataclasses import dataclass
from typing import Optional, Tuple

import cv2
import numpy as np

from app.config import TrackingSettings


@dataclass
class TrackResult:
    box: Optional[Tuple[int, int, int, int]] = None  # (x, y, w, h) in frame coords
    state: str = "idle"                              # idle | tracking | lost
    label: str = ""
    target_norm: Optional[Tuple[float, float]] = None
    vel_pan: float = 0.0
    vel_tilt: float = 0.0
    vel_zoom: float = 0.0


def _create_cv_tracker(algorithm: str):
    algo = (algorithm or "csrt").lower()
    if algo == "kcf":
        if hasattr(cv2, "TrackerKCF_create"):
            return cv2.TrackerKCF_create()
        return cv2.legacy.TrackerKCF_create()
    if hasattr(cv2, "TrackerCSRT_create"):
        return cv2.TrackerCSRT_create()
    return cv2.legacy.TrackerCSRT_create()


class ObjectTracker:
    """Unified arbitrary-object (CSRT/KCF) + face tracker with smooth visual-servo output."""

    def __init__(self) -> None:
        cascade_path = str(cv2.data.haarcascades + "haarcascade_frontalface_default.xml")
        self._cascade = cv2.CascadeClassifier(cascade_path)
        self._cv_tracker = None
        self._tracker_scale = 1.0
        self._tracker_algo = "csrt"
        self._active_mode = "none"   # none | object | face
        self._smoothed_box: Optional[Tuple[float, float, float, float]] = None
        self._target_box_ratio: float = 0.24
        self._lost_since: Optional[float] = None
        self._missed_frames = 0
        self._locked_center: Optional[Tuple[float, float]] = None
        self._vel_pan = 0.0
        self._vel_tilt = 0.0
        self._vel_zoom = 0.0

    @property
    def active_mode(self) -> str:
        return self._active_mode

    @property
    def has_object_roi(self) -> bool:
        return self._cv_tracker is not None and self._active_mode == "object"

    def reset(self) -> None:
        self._cv_tracker = None
        self._active_mode = "none"
        self._smoothed_box = None
        self._lost_since = None
        self._missed_frames = 0
        self._locked_center = None
        self._vel_pan = 0.0
        self._vel_tilt = 0.0
        self._vel_zoom = 0.0

    def set_target_point(self, norm_x: float, norm_y: float) -> None:
        self._locked_center = (norm_x, norm_y)

    def init_object_roi(
        self,
        bgr: np.ndarray,
        norm_rect: Tuple[float, float, float, float],
        algorithm: str = "csrt",
    ) -> bool:
        """Initializes CSRT/KCF tracker on a normalized (x, y, w, h) ROI in bgr."""
        fh, fw = bgr.shape[:2]
        nx, ny, nw, nh = norm_rect
        x1 = max(0.0, min(1.0, nx))
        y1 = max(0.0, min(1.0, ny))
        x2 = max(0.0, min(1.0, nx + nw))
        y2 = max(0.0, min(1.0, ny + nh))
        if (x2 - x1) < 0.025 or (y2 - y1) < 0.025:
            return False

        algo = (algorithm or "csrt").lower()
        target_w = 540.0 if algo == "csrt" else 640.0
        scale = min(1.0, target_w / float(max(fw, 1)))
        dw = max(160, int(round(fw * scale)))
        dh = max(90, int(round(fh * scale)))
        small = cv2.resize(bgr, (dw, dh), interpolation=cv2.INTER_AREA)

        rx = max(0, min(dw - 12, int(round(x1 * dw))))
        ry = max(0, min(dh - 12, int(round(y1 * dh))))
        rw = max(12, min(dw - rx, int(round((x2 - x1) * dw))))
        rh = max(12, min(dh - ry, int(round((y2 - y1) * dh))))

        try:
            tracker = _create_cv_tracker(algo)
            tracker.init(small, (rx, ry, rw, rh))
        except Exception:
            return False

        self._cv_tracker = tracker
        self._tracker_scale = scale
        self._tracker_algo = algo
        self._active_mode = "object"
        self._smoothed_box = (x1 * fw, y1 * fh, (x2 - x1) * fw, (y2 - y1) * fh)
        self._target_box_ratio = max(0.08, min(0.75, y2 - y1))
        self._lost_since = None
        self._missed_frames = 0
        self._vel_pan = 0.0
        self._vel_tilt = 0.0
        self._vel_zoom = 0.0
        return True

    def _compute_target_point(self, s: TrackingSettings, is_face: bool) -> Tuple[float, float]:
        tx = 0.5
        if s.framing == "left":
            tx = 0.36
        elif s.framing == "right":
            tx = 0.64
        ty = max(0.20, min(0.60, s.headroom)) if is_face else max(0.20, min(0.80, s.target_y))
        return tx, ty

    def _compute_velocity(
        self,
        box: Tuple[float, float, float, float],
        fw: int,
        fh: int,
        s: TrackingSettings,
        is_face: bool,
    ) -> Tuple[float, float, float, Tuple[float, float]]:
        x, y, w, h = box
        cx = (x + w * 0.5) / float(max(1, fw))
        cy = (y + h * 0.5) / float(max(1, fh))
        tx, ty = self._compute_target_point(s, is_face)

        dz = max(0.02, s.deadzone)
        err_x = cx - tx
        err_y = cy - ty

        # Continuous C0 deadzone ramp (zero jump crossing the boundary) + conservative gain
        # tuned for Pocket 3's ~80-100ms internal gimbal servo poll to prevent oscillation.
        ex = float(np.sign(err_x)) * max(0.0, abs(err_x) - dz)
        ey = float(np.sign(err_y)) * max(0.0, abs(err_y) - dz)

        # Sign matches joystick convention: +pan turns right (chases err_x > 0),
        # +tilt turns up (chases err_y < 0). main_window inverts sign if mirror_h/flip_v is active.
        target_pan = max(-60.0, min(60.0, ex * 112.0 * s.sensitivity))
        target_tilt = max(-45.0, min(45.0, -ey * 86.0 * s.sensitivity))

        target_zoom = 0.0
        if s.auto_zoom:
            ratio = h / float(max(1, fh))
            desired = s.target_face_ratio if is_face else self._target_box_ratio
            z_err = desired - ratio
            if abs(z_err) > 0.05:
                target_zoom = max(-36.0, min(36.0, float(np.sign(z_err)) * (abs(z_err) - 0.05) * 165.0 * s.sensitivity))

        # EMA low-pass keeps velocity transitions cinematic
        alpha = 0.48
        self._vel_pan = self._vel_pan * (1.0 - alpha) + target_pan * alpha
        self._vel_tilt = self._vel_tilt * (1.0 - alpha) + target_tilt * alpha
        self._vel_zoom = self._vel_zoom * (1.0 - alpha) + target_zoom * alpha

        if abs(self._vel_pan) < 0.35:
            self._vel_pan = 0.0
        if abs(self._vel_tilt) < 0.35:
            self._vel_tilt = 0.0
        if abs(self._vel_zoom) < 0.35:
            self._vel_zoom = 0.0
        return self._vel_pan, self._vel_tilt, self._vel_zoom, (tx, ty)

    def _decay_velocity(self) -> Tuple[float, float, float]:
        self._vel_pan *= 0.6
        self._vel_tilt *= 0.6
        self._vel_zoom *= 0.6
        if abs(self._vel_pan) < 0.4:
            self._vel_pan = 0.0
        if abs(self._vel_tilt) < 0.4:
            self._vel_tilt = 0.0
        if abs(self._vel_zoom) < 0.4:
            self._vel_zoom = 0.0
        return self._vel_pan, self._vel_tilt, self._vel_zoom

    def update(self, bgr: np.ndarray, s: TrackingSettings) -> TrackResult:
        if not s.enabled:
            self.reset()
            return TrackResult(state="idle")

        if s.mode == "object":
            return self._update_object(bgr, s)
        return self._update_face(bgr, s)

    def _update_object(self, bgr: np.ndarray, s: TrackingSettings) -> TrackResult:
        if self._cv_tracker is None:
            vp, vt, vz = self._decay_velocity()
            return TrackResult(state="idle", target_norm=self._compute_target_point(s, False), vel_pan=vp, vel_tilt=vt, vel_zoom=vz)

        fh, fw = bgr.shape[:2]
        scale = self._tracker_scale
        dw = max(160, int(round(fw * scale)))
        dh = max(90, int(round(fh * scale)))
        small = cv2.resize(bgr, (dw, dh), interpolation=cv2.INTER_AREA)

        try:
            ok, raw_box = self._cv_tracker.update(small)
        except Exception:
            ok, raw_box = False, (0, 0, 0, 0)

        if ok:
            rx, ry, rw, rh = [float(v) for v in raw_box]
            # Validate tracker didn't collapse or explode off-frame
            valid = (
                rw >= 10.0 and rh >= 10.0
                and rw <= dw * 0.94 and rh <= dh * 0.94
                and (rx + rw) > 4.0 and (ry + rh) > 4.0
                and rx < dw - 4.0 and ry < dh - 4.0
            )
            ok = valid

        target_pt = self._compute_target_point(s, False)
        if not ok:
            now = time.monotonic()
            if self._lost_since is None:
                self._lost_since = now
            vp, vt, vz = self._decay_velocity()
            box_i = tuple(int(round(v)) for v in self._smoothed_box) if self._smoothed_box else None
            if (now - self._lost_since) > 1.8:
                # Hold box reference slightly longer or show lost status cleanly
                return TrackResult(box=box_i, state="lost", label="目标丢失（可重新框选）", target_norm=target_pt, vel_pan=0.0, vel_tilt=0.0, vel_zoom=0.0)
            return TrackResult(box=box_i, state="lost", label="目标丢失", target_norm=target_pt, vel_pan=vp, vel_tilt=vt, vel_zoom=vz)

        self._lost_since = None
        fx, fy, fbw, fbh = raw_box[0] / scale, raw_box[1] / scale, raw_box[2] / scale, raw_box[3] / scale
        if self._smoothed_box is None:
            self._smoothed_box = (fx, fy, fbw, fbh)
        else:
            alpha = 0.55
            self._smoothed_box = tuple(
                alpha * c + (1.0 - alpha) * p for c, p in zip((fx, fy, fbw, fbh), self._smoothed_box)
            )  # type: ignore[assignment]

        vp, vt, vz, target_pt = self._compute_velocity(self._smoothed_box, fw, fh, s, False)
        algo_tag = self._tracker_algo.upper()
        return TrackResult(
            box=tuple(int(round(v)) for v in self._smoothed_box),
            state="tracking",
            label=f"物体追踪 · {algo_tag}",
            target_norm=target_pt,
            vel_pan=vp,
            vel_tilt=vt,
            vel_zoom=vz,
        )

    def _update_face(self, bgr: np.ndarray, s: TrackingSettings) -> TrackResult:
        self._active_mode = "face"
        target_pt = self._compute_target_point(s, True)
        if self._cascade.empty():
            return TrackResult(state="idle", target_norm=target_pt)

        fh, fw = bgr.shape[:2]
        scale = 480.0 / float(max(fw, 1))
        dw = max(160, int(round(fw * scale)))
        dh = max(90, int(round(fh * scale)))
        small = cv2.resize(bgr, (dw, dh), interpolation=cv2.INTER_AREA)
        gray = cv2.equalizeHist(cv2.cvtColor(small, cv2.COLOR_BGR2GRAY))

        faces = self._cascade.detectMultiScale(gray, scaleFactor=1.15, minNeighbors=5, minSize=(36, 36))
        chosen = None
        if len(faces) > 0:
            if self._smoothed_box is not None:
                px, py, pw, ph = self._smoothed_box
                pcx, pcy = px + pw * 0.5, py + ph * 0.5
                if self._locked_center is not None:
                    pcx, pcy = self._locked_center[0] * fw, self._locked_center[1] * fh
                    self._locked_center = None
                best_score = 1e18
                for (fx, fy, fbw, fbh) in faces:
                    x, y, w, h = fx / scale, fy / scale, fbw / scale, fbh / scale
                    cx, cy = x + w * 0.5, y + h * 0.5
                    score = ((cx - pcx) ** 2 + (cy - pcy) ** 2) ** 0.5 - w * 0.25
                    if score < best_score:
                        best_score = score
                        chosen = (x, y, w, h)
            else:
                fx, fy, fbw, fbh = max(faces, key=lambda b: b[2] * b[3])
                chosen = (fx / scale, fy / scale, fbw / scale, fbh / scale)

        if chosen is not None:
            self._missed_frames = 0
            if self._smoothed_box is None:
                self._smoothed_box = chosen
            else:
                alpha = 0.45
                self._smoothed_box = tuple(
                    alpha * c + (1.0 - alpha) * p for c, p in zip(chosen, self._smoothed_box)
                )  # type: ignore[assignment]
            vp, vt, vz, target_pt = self._compute_velocity(self._smoothed_box, fw, fh, s, True)
            return TrackResult(
                box=tuple(int(round(v)) for v in self._smoothed_box),
                state="tracking",
                label="人脸追踪",
                target_norm=target_pt,
                vel_pan=vp,
                vel_tilt=vt,
                vel_zoom=vz,
            )

        self._missed_frames += 1
        vp, vt, vz = self._decay_velocity()
        if self._missed_frames > 12:
            self._smoothed_box = None
            return TrackResult(state="lost", label="未检测到人脸", target_norm=target_pt, vel_pan=vp, vel_tilt=vt, vel_zoom=vz)
        box_i = tuple(int(round(v)) for v in self._smoothed_box) if self._smoothed_box else None
        return TrackResult(box=box_i, state="lost", label="人脸短暂丢失", target_norm=target_pt, vel_pan=vp, vel_tilt=vt, vel_zoom=vz)
