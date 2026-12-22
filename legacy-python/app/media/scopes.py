"""Ultra-fast video monitor scopes and overlays (Zebra, False Color, Peaking, Histogram, Waveform)."""
from __future__ import annotations

from typing import Dict, Tuple

import cv2
import numpy as np

from app.config import MonitorSettings


def _build_false_color_lut_cv() -> np.ndarray:
    """OpenCV SIMD-friendly (1, 256, 3) BGR palette mapped across 0..255 luma."""
    lut = np.zeros((1, 256, 3), dtype=np.uint8)
    for i in range(256):
        ire = i / 255.0 * 100.0
        if ire < 3.0:
            lut[0, i] = (140, 0, 120)     # Purple - crushed black
        elif ire < 12.0:
            lut[0, i] = (220, 90, 20)     # Deep blue - dark shadow
        elif ire < 24.0:
            lut[0, i] = (230, 190, 40)    # Cyan - under shadow
        elif ire < 42.0:
            t = int(100 + (ire - 24) * 3)
            lut[0, i] = (t, t, t)         # Neutral gray low-mid
        elif ire < 52.0:
            lut[0, i] = (60, 200, 60)     # Green - ~18% middle gray
        elif ire < 68.0:
            t = int(140 + (ire - 52) * 3)
            lut[0, i] = (t, t, t)         # Neutral gray skin-mid
        elif ire < 78.0:
            lut[0, i] = (190, 130, 250)   # Pink - skin key
        elif ire < 90.0:
            lut[0, i] = (40, 220, 250)    # Yellow - bright highlight
        elif ire < 96.0:
            lut[0, i] = (20, 140, 255)    # Orange - near clip
        else:
            lut[0, i] = (25, 25, 255)     # Red - clipped white
    return lut


_FALSE_COLOR_LUT_CV = _build_false_color_lut_cv()

_PEAKING_BGR = {
    "red": (40, 40, 255),
    "green": (60, 255, 60),
    "cyan": (255, 230, 40),
}

# Precomputed zebra diagonal stripe caches (zero ogrid/division per frame!)
_ZEBRA_PERIOD = 12
_ZEBRA_TILE_CACHE: Dict[Tuple[int, int], np.ndarray] = {}
_COLOR_FILL_CACHE: Dict[Tuple[int, int, str], np.ndarray] = {}


def _get_zebra_stripe_buffer(h: int, w: int) -> np.ndarray:
    """Returns a (h + _ZEBRA_PERIOD, w, 3) uint8 diagonal stripe sheet we slice by phase."""
    key = (h, w)
    buf = _ZEBRA_TILE_CACHE.get(key)
    if buf is not None:
        return buf
    # Keep cache tiny (only active preview resolution)
    if len(_ZEBRA_TILE_CACHE) >= 4:
        _ZEBRA_TILE_CACHE.clear()
    yy, xx = np.indices((h + _ZEBRA_PERIOD, w), dtype=np.int32)
    on = (((xx + yy) % _ZEBRA_PERIOD) < (_ZEBRA_PERIOD // 2))
    sheet = np.full((h + _ZEBRA_PERIOD, w, 3), 24, dtype=np.uint8)
    sheet[on] = (242, 242, 242)
    _ZEBRA_TILE_CACHE[key] = sheet
    return sheet


def _get_color_fill(h: int, w: int, color_key: str) -> np.ndarray:
    key = (h, w, color_key)
    buf = _COLOR_FILL_CACHE.get(key)
    if buf is not None:
        return buf
    if len(_COLOR_FILL_CACHE) >= 6:
        _COLOR_FILL_CACHE.clear()
    bgr = _PEAKING_BGR.get(color_key, (40, 40, 255))
    buf = np.empty((h, w, 3), dtype=np.uint8)
    buf[:] = bgr
    _COLOR_FILL_CACHE[key] = buf
    return buf


def apply_monitor_overlays(bgr: np.ndarray, m: MonitorSettings, phase: int = 0) -> np.ndarray:
    """Applies pixel-level monitoring aids using SIMD OpenCV ops and cached stripe buffers."""
    if not (m.false_color or m.zebra_enabled or m.focus_peaking):
        return bgr

    h, w = bgr.shape[:2]
    gray = cv2.cvtColor(bgr, cv2.COLOR_BGR2GRAY)

    if m.false_color:
        # OpenCV C++ LUT is ~10x faster than NumPy gather
        out = cv2.LUT(cv2.cvtColor(gray, cv2.COLOR_GRAY2BGR), _FALSE_COLOR_LUT_CV)
    else:
        out = bgr.copy()

    if m.zebra_enabled and not m.false_color:
        thresh = int(round(max(10, min(100, m.zebra_threshold)) * 2.55)) - 1
        _, mask = cv2.threshold(gray, thresh, 255, cv2.THRESH_BINARY)
        if cv2.countNonZero(mask) > 0:
            shift = (phase * 2) % _ZEBRA_PERIOD
            stripes = _get_zebra_stripe_buffer(h, w)[shift:shift + h]
            cv2.copyTo(stripes, mask, out)

    if m.focus_peaking:
        # Fast CV_8U Sobel magnitude (avoids CV_16S + absdiff + float blend)
        gx = cv2.Sobel(gray, cv2.CV_8U, 1, 0, ksize=3)
        gy = cv2.Sobel(gray, cv2.CV_8U, 0, 1, ksize=3)
        mag = cv2.add(gx, gy)
        _, edges = cv2.threshold(mag, max(12, m.peaking_threshold), 255, cv2.THRESH_BINARY)
        if cv2.countNonZero(edges) > 0:
            fill = _get_color_fill(h, w, m.peaking_color)
            cv2.copyTo(fill, edges, out)

    return out


def compute_histogram_image(bgr: np.ndarray, width: int = 260, height: int = 104) -> np.ndarray:
    """Renders a sleek dark RGB + Luma histogram image (BGR uint8) in <0.5ms."""
    small = cv2.resize(bgr, (256, 144), interpolation=cv2.INTER_NEAREST)
    canvas = np.full((height, width, 3), (22, 25, 33), dtype=np.uint8)

    for x in range(1, 4):
        gx = int(width * x / 4)
        cv2.line(canvas, (gx, 0), (gx, height), (38, 43, 55), 1)
    for y in range(1, 3):
        gy = int(height * y / 3)
        cv2.line(canvas, (0, gy), (width, gy), (38, 43, 55), 1)

    bins = 64
    xs = np.linspace(0, width - 1, bins).astype(np.int32)
    channels = [(0, (245, 130, 75)), (1, (90, 220, 130)), (2, (95, 95, 250))]
    for ch, col in channels:
        hist = cv2.calcHist([small], [ch], None, [bins], [0, 256]).ravel()
        peak = max(float(np.percentile(hist, 98)), 1.0)
        ys = height - 4 - np.clip(hist / peak * (height - 12), 0, height - 8).astype(np.int32)
        pts = np.column_stack([xs, ys]).reshape((-1, 1, 2))
        cv2.polylines(canvas, [pts], False, col, 1, cv2.LINE_AA)

    gray = cv2.cvtColor(small, cv2.COLOR_BGR2GRAY)
    lhist = cv2.calcHist([gray], [0], None, [bins], [0, 256]).ravel()
    lpeak = max(float(np.percentile(lhist, 98)), 1.0)
    lys = height - 4 - np.clip(lhist / lpeak * (height - 12), 0, height - 8).astype(np.int32)
    lpts = np.column_stack([xs, lys]).reshape((-1, 1, 2))
    cv2.polylines(canvas, [lpts], False, (235, 240, 248), 1, cv2.LINE_AA)

    return canvas


def compute_waveform_image(bgr: np.ndarray, width: int = 260, height: int = 104) -> np.ndarray:
    """Renders a crisp green luma waveform scope using fast np.bincount."""
    small = cv2.resize(bgr, (width, 96), interpolation=cv2.INTER_NEAREST)
    gray = cv2.cvtColor(small, cv2.COLOR_BGR2GRAY)
    rows = height - 1 - (gray.astype(np.int32) * (height - 1) // 255)
    cols = np.broadcast_to(np.arange(width, dtype=np.int32)[None, :], rows.shape)
    flat = (rows * width + cols).ravel()
    acc = np.bincount(flat, minlength=height * width).reshape(height, width).astype(np.float32)

    nonzero = acc[acc > 0]
    norm_div = max(float(np.percentile(nonzero, 95)) if nonzero.size else 1.0, 1.0)
    intensity = np.power(np.clip(acc / norm_div, 0.0, 1.0), 0.65)

    canvas = np.full((height, width, 3), (20, 23, 30), dtype=np.uint8)
    for ire in (25, 50, 75):
        y = int(round((height - 1) * (1.0 - ire / 100.0)))
        cv2.line(canvas, (0, y), (width, y), (42, 48, 60), 1)

    canvas[..., 0] = np.clip(canvas[..., 0] + intensity * 120, 0, 255).astype(np.uint8)
    canvas[..., 1] = np.clip(canvas[..., 1] + intensity * 240, 0, 255).astype(np.uint8)
    canvas[..., 2] = np.clip(canvas[..., 2] + intensity * 160, 0, 255).astype(np.uint8)
    return canvas
