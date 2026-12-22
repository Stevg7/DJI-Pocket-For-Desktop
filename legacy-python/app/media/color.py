"""Real-time color grading, D-Log M / HLG preview restoration, and .cube 3D LUT engine."""
from __future__ import annotations

from pathlib import Path
from typing import Optional, Tuple

import cv2
import numpy as np

from app.config import ColorSettings


class CubeLUT:
    """Fast 3D .cube LUT loader and applier using quantized lookup table."""

    def __init__(self, name: str, size: int, table_bgr: np.ndarray,
                 domain_min: Tuple[float, float, float] = (0.0, 0.0, 0.0),
                 domain_max: Tuple[float, float, float] = (1.0, 1.0, 1.0)) -> None:
        self.name = name
        self.size = size
        # Shape: (size, size, size, 3) indexed by [b_idx, g_idx, r_idx] in uint8 BGR order
        self.table_bgr = table_bgr
        self.domain_min = domain_min
        self.domain_max = domain_max
        # Precomputed uint8 index map for 0..255 -> 0..size-1 (fast path)
        scale = float(size - 1) / 255.0
        idx = np.clip(np.round(np.arange(256, dtype=np.float32) * scale), 0, size - 1).astype(np.int32)
        self._idx_r = idx
        self._idx_g = idx * size
        self._idx_b = idx * (size * size)
        self._flat = table_bgr.reshape(-1, 3)  # indexed by b*S^2 + g*S + r

    @classmethod
    def from_file(cls, path: str | Path) -> "CubeLUT":
        p = Path(path)
        size = 0
        domain_min = (0.0, 0.0, 0.0)
        domain_max = (1.0, 1.0, 1.0)
        values = []
        with p.open("r", encoding="utf-8", errors="ignore") as f:
            for raw_line in f:
                line = raw_line.strip()
                if not line or line.startswith("#") or line.startswith("TITLE"):
                    continue
                if line.startswith("LUT_3D_SIZE"):
                    size = int(line.split()[1])
                    continue
                if line.startswith("DOMAIN_MIN"):
                    parts = line.split()[1:4]
                    domain_min = tuple(float(x) for x in parts)  # type: ignore[assignment]
                    continue
                if line.startswith("DOMAIN_MAX"):
                    parts = line.split()[1:4]
                    domain_max = tuple(float(x) for x in parts)  # type: ignore[assignment]
                    continue
                if line.startswith("LUT_1D_SIZE"):
                    raise ValueError("暂不支持 1D LUT，请使用 3D .cube LUT 文件")
                parts = line.split()
                if len(parts) >= 3:
                    try:
                        values.append((float(parts[0]), float(parts[1]), float(parts[2])))
                    except ValueError:
                        continue

        if size <= 1:
            raise ValueError("无效的 .cube 文件：缺少 LUT_3D_SIZE")
        expected = size ** 3
        if len(values) != expected:
            raise ValueError(f"LUT 数据点数量不匹配：期望 {expected}，实际 {len(values)}")

        # .cube order: R varies fastest, then G, then B
        arr = np.asarray(values, dtype=np.float32).reshape((size, size, size, 3))
        arr = np.clip(arr * 255.0 + 0.5, 0, 255).astype(np.uint8)
        # Convert RGB -> BGR
        table_bgr = arr[..., ::-1].copy()
        return cls(name=p.stem, size=size, table_bgr=table_bgr,
                   domain_min=domain_min, domain_max=domain_max)

    def apply(self, bgr: np.ndarray, intensity: float = 1.0) -> np.ndarray:
        if intensity <= 0.001:
            return bgr
        b = bgr[..., 0]
        g = bgr[..., 1]
        r = bgr[..., 2]
        flat_idx = self._idx_b[b] + self._idx_g[g] + self._idx_r[r]
        mapped = self._flat[flat_idx]
        if intensity >= 0.999:
            return mapped
        return cv2.addWeighted(mapped, float(intensity), bgr, float(1.0 - intensity), 0.0)


def _build_dlog_m_luma_lut() -> np.ndarray:
    """Built-in clean preview restoration curve for DJI 10-bit D-Log M -> Rec.709."""
    x = np.linspace(0.0, 1.0, 256, dtype=np.float32)
    # Lift mid-contrast with gentle shadow toe & highlight roll-off (matches Rec.709 feel)
    black_pt = 0.055
    white_pt = 0.945
    y = np.clip((x - black_pt) / (white_pt - black_pt), 0.0, 1.0)
    # Smooth filmic S-curve blend
    s_curve = y * y * (3.0 - 2.0 * y)
    y = 0.55 * s_curve + 0.45 * np.power(np.clip(y, 1e-6, 1.0), 0.92)
    # Slight shadow anchor + subtle highlight shoulder
    y = np.clip(y * 1.02 - 0.015, 0.0, 1.0)
    return np.clip(np.round(y * 255.0), 0, 255).astype(np.uint8)


def _build_hlg_luma_lut() -> np.ndarray:
    """Built-in preview tone-map curve for HLG -> SDR Rec.709."""
    x = np.linspace(0.0, 1.0, 256, dtype=np.float32)
    # Simplified HLG inverse OETF -> soft SDR roll-off
    a, b, c = 0.17883277, 0.28466892, 0.55991073
    linear = np.where(x <= 0.5, (x * x) / 3.0, (np.exp((x - c) / a) + b) / 12.0)
    # Reinhard-like highlight compression then Rec.709 display gamma
    tone = (linear * 2.2) / (1.0 + linear * 1.25)
    y = np.power(np.clip(tone, 0.0, 1.0), 1.0 / 2.2)
    return np.clip(np.round(y * 255.0), 0, 255).astype(np.uint8)


class ColorPipeline:
    """Low-latency real-time image transformation and software grading pipeline."""

    def __init__(self) -> None:
        self._dlog_lut = _build_dlog_m_luma_lut()
        self._hlg_lut = _build_hlg_luma_lut()
        self._cube_lut: Optional[CubeLUT] = None
        self._loaded_lut_path: str = ""
        self._cached_key = None
        self._cached_channel_luts: Optional[np.ndarray] = None  # shape (1, 256, 3) for cv2.LUT

    @property
    def loaded_lut_name(self) -> str:
        return self._cube_lut.name if self._cube_lut else ""

    def load_cube_lut(self, path: str) -> str:
        if not path:
            self._cube_lut = None
            self._loaded_lut_path = ""
            return ""
        lut = CubeLUT.from_file(path)
        self._cube_lut = lut
        self._loaded_lut_path = path
        return lut.name

    def _ensure_grade_lut(self, s: ColorSettings) -> Optional[np.ndarray]:
        key = (
            round(s.ev, 3), s.brightness, s.contrast,
            round(s.gamma, 3), s.temperature, s.tint,
        )
        if key == (0.0, 0, 0, 1.0, 0, 0):
            self._cached_key = key
            self._cached_channel_luts = None
            return None
        if key == self._cached_key and self._cached_channel_luts is not None:
            return self._cached_channel_luts

        x = np.linspace(0.0, 1.0, 256, dtype=np.float32)
        # Exposure EV (applied in soft pseudo-linear domain)
        if abs(s.ev) > 1e-4:
            ev_mul = float(2.0 ** s.ev)
            x_lin = np.power(np.clip(x, 0.0, 1.0), 2.2) * ev_mul
            x = np.power(np.clip(x_lin, 0.0, 1.0), 1.0 / 2.2)
        # Brightness & Contrast
        alpha = 1.0 + (s.contrast / 100.0) * 1.15
        beta = s.brightness / 200.0
        x = (x - 0.5) * alpha + 0.5 + beta
        # Gamma
        inv_g = 1.0 / max(0.25, float(s.gamma))
        x = np.power(np.clip(x, 0.0, 1.0), inv_g)

        # Temperature (warm: +R, -B) and Tint (magenta: +R/+B, -G)
        t = s.temperature / 100.0 * 0.16
        tn = s.tint / 100.0 * 0.12
        b = np.clip(x * (1.0 - t + tn * 0.5), 0.0, 1.0)
        g = np.clip(x * (1.0 - tn), 0.0, 1.0)
        r = np.clip(x * (1.0 + t + tn * 0.5), 0.0, 1.0)

        lut = np.empty((1, 256, 3), dtype=np.uint8)
        lut[0, :, 0] = np.round(b * 255.0).astype(np.uint8)
        lut[0, :, 1] = np.round(g * 255.0).astype(np.uint8)
        lut[0, :, 2] = np.round(r * 255.0).astype(np.uint8)
        self._cached_key = key
        self._cached_channel_luts = lut
        return lut

    def apply_transform(self, bgr: np.ndarray, s: ColorSettings) -> np.ndarray:
        out = bgr
        if s.rotate_deg == 90:
            out = cv2.rotate(out, cv2.ROTATE_90_CLOCKWISE)
        elif s.rotate_deg == 180:
            out = cv2.rotate(out, cv2.ROTATE_180)
        elif s.rotate_deg == 270:
            out = cv2.rotate(out, cv2.ROTATE_90_COUNTERCLOCKWISE)

        if s.mirror_h and s.flip_v:
            out = cv2.flip(out, -1)
        elif s.mirror_h:
            out = cv2.flip(out, 1)
        elif s.flip_v:
            out = cv2.flip(out, 0)
        return out

    def process(self, bgr: np.ndarray, s: ColorSettings, apply_transform: bool = True) -> np.ndarray:
        out = self.apply_transform(bgr, s) if apply_transform else bgr

        # 1) Profile / LUT restoration
        sat_boost = 0
        if s.profile == "dlog_m":
            mapped = cv2.LUT(out, self._dlog_lut)
            if s.lut_intensity < 0.999:
                out = cv2.addWeighted(mapped, float(s.lut_intensity), out, float(1.0 - s.lut_intensity), 0.0)
            else:
                out = mapped
            sat_boost = int(round(36 * s.lut_intensity))
        elif s.profile == "hlg":
            mapped = cv2.LUT(out, self._hlg_lut)
            if s.lut_intensity < 0.999:
                out = cv2.addWeighted(mapped, float(s.lut_intensity), out, float(1.0 - s.lut_intensity), 0.0)
            else:
                out = mapped
            sat_boost = int(round(12 * s.lut_intensity))
        elif s.profile == "lut":
            if s.lut_path and s.lut_path != self._loaded_lut_path:
                try:
                    self.load_cube_lut(s.lut_path)
                except Exception:
                    self._cube_lut = None
            if self._cube_lut is not None:
                out = self._cube_lut.apply(out, s.lut_intensity)

        # 2) Fast 3-channel grading LUT (EV, Brightness, Contrast, Gamma, Temp, Tint)
        grade_lut = self._ensure_grade_lut(s)
        if grade_lut is not None:
            out = cv2.LUT(out, grade_lut)

        # 3) Saturation (vectorized blend with Rec.709 luma — faster than full HSV roundtrip!)
        total_sat = max(-100, min(150, s.saturation + sat_boost))
        if total_sat != 0:
            factor = 1.0 + total_sat / 100.0
            gray = cv2.cvtColor(out, cv2.COLOR_BGR2GRAY)
            gray3 = cv2.cvtColor(gray, cv2.COLOR_GRAY2BGR)
            out = cv2.addWeighted(out, factor, gray3, 1.0 - factor, 0.0)

        # 4) Sharpness (unsharp mask)
        if s.sharpness > 0:
            amount = s.sharpness / 100.0 * 1.1
            blurred = cv2.GaussianBlur(out, (0, 0), sigmaX=1.2)
            out = cv2.addWeighted(out, 1.0 + amount, blurred, -amount, 0.0)

        return out
