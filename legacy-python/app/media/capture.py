"""Low-latency DirectShow video capture worker with stepped auto-retry/reconnect."""
from __future__ import annotations

import threading
import time
from dataclasses import dataclass
from typing import Optional

import av
import numpy as np
from PySide6.QtCore import QObject, Signal


@dataclass
class CaptureConfig:
    device_name: str = "OsmoPocket3"
    device_path: str = ""
    codec: str = "MJPG"     # MJPG | H264
    width: int = 1920
    height: int = 1080
    fps: int = 30


class VideoCaptureWorker(QObject):
    """Captures video frames in a background thread with clean reconnect & generation guards."""

    started = Signal(int, int, str)            # width, height, codec
    first_frame_ready = Signal(int, int, str)  # width, height, codec (emitted once per start when frame #1 arrives)
    retrying = Signal(int, int, str)           # next_attempt, max_attempts, detail
    stats_updated = Signal(dict)               # fps, width, height, codec, decode_ms
    error = Signal(str)
    stopped = Signal()

    # Pocket 3 UVC firmware often needs 0.5-1.8s after releasing the previous stream before reopening
    _RETRY_DELAYS = (0.55, 0.90, 1.40, 2.00)

    def __init__(self, parent: Optional[QObject] = None) -> None:
        super().__init__(parent)
        self._thread: Optional[threading.Thread] = None
        self._stop_event = threading.Event()
        self._frame_lock = threading.Lock()
        self._latest_frame: Optional[np.ndarray] = None
        self._latest_seq = 0
        self._latest_ts = 0.0
        self._active = False
        self._cfg: Optional[CaptureConfig] = None
        self._generation = 0

    @property
    def is_running(self) -> bool:
        return self._active

    @property
    def config(self) -> Optional[CaptureConfig]:
        return self._cfg

    def start(self, cfg: CaptureConfig) -> None:
        self.stop()
        self._generation += 1
        gen = self._generation
        self._cfg = cfg
        self._stop_event.clear()
        with self._frame_lock:
            self._latest_frame = None
            self._latest_seq = 0
        self._thread = threading.Thread(
            target=self._run,
            args=(cfg, gen),
            daemon=True,
            name="VideoCaptureWorker",
        )
        self._thread.start()

    def stop(self) -> None:
        self._generation += 1
        self._stop_event.set()
        t = self._thread
        if t is not None and t.is_alive():
            t.join(timeout=3.5)
        self._thread = None
        self._active = False

    def get_latest_frame(self, last_seq: int = -1) -> tuple[Optional[np.ndarray], int, float]:
        with self._frame_lock:
            if self._latest_frame is None or self._latest_seq == last_seq:
                return None, self._latest_seq, self._latest_ts
            return self._latest_frame, self._latest_seq, self._latest_ts

    def _is_cancelled(self, gen: int) -> bool:
        return self._stop_event.is_set() or gen != self._generation

    def _sleep_interruptible(self, seconds: float, gen: int) -> bool:
        end = time.perf_counter() + seconds
        while time.perf_counter() < end:
            if self._is_cancelled(gen):
                return False
            time.sleep(0.04)
        return not self._is_cancelled(gen)

    def _open_container(self, cfg: CaptureConfig):
        # Prefer device friendly name first, fallback to alternative PnP name if available
        candidates = []
        if cfg.device_name:
            candidates.append(f"video={cfg.device_name}")
        if cfg.device_path:
            pnp = cfg.device_path
            if not pnp.startswith("@device_"):
                pnp = "@device_pnp_" + pnp
            candidates.append(f"video={pnp}")
        if not candidates:
            candidates.append("video=OsmoPocket3")

        vcodec = cfg.codec.lower()
        if vcodec == "mjpg":
            vcodec = "mjpeg"

        opts = {
            "video_size": f"{cfg.width}x{cfg.height}",
            "framerate": str(cfg.fps),
            "vcodec": vcodec,
            "rtbufsize": "256M",
            "fflags": "nobuffer",
            "flags": "low_delay",
        }

        last_exc: Optional[Exception] = None
        for spec in candidates:
            try:
                return av.open(spec, format="dshow", options=opts)
            except Exception as exc:
                last_exc = exc

        # Retry without forcing exact framerate string (e.g. 60 vs 60.0002)
        opts_relaxed = {
            "video_size": f"{cfg.width}x{cfg.height}",
            "vcodec": vcodec,
            "rtbufsize": "256M",
            "fflags": "nobuffer",
            "flags": "low_delay",
        }
        for spec in candidates:
            try:
                return av.open(spec, format="dshow", options=opts_relaxed)
            except Exception as exc:
                last_exc = exc

        raise RuntimeError(f"无法打开视频流 {cfg.width}×{cfg.height} {cfg.codec}: {last_exc}")

    def _run(self, cfg: CaptureConfig, gen: int) -> None:
        max_attempts = len(self._RETRY_DELAYS)
        last_error = ""
        first_frame_emitted = False

        try:
            for attempt in range(1, max_attempts + 1):
                if self._is_cancelled(gen):
                    return

                delay = self._RETRY_DELAYS[attempt - 1]
                if not self._sleep_interruptible(delay, gen):
                    return

                container = None
                got_frame_this_try = False
                try:
                    container = self._open_container(cfg)
                    if self._is_cancelled(gen):
                        return
                    stream = container.streams.video[0]
                    stream.thread_type = "AUTO"
                    actual_w = int(stream.codec_context.width or cfg.width)
                    actual_h = int(stream.codec_context.height or cfg.height)
                    self._active = True
                    self.started.emit(actual_w, actual_h, cfg.codec.upper())

                    win_start = time.perf_counter()
                    frame_count = 0
                    decode_ms_acc = 0.0
                    for frame in container.decode(video=0):
                        if self._is_cancelled(gen):
                            return
                        t0 = time.perf_counter()
                        bgr = frame.to_ndarray(format="bgr24")
                        dt_ms = (time.perf_counter() - t0) * 1000.0
                        decode_ms_acc += dt_ms

                        if actual_w != bgr.shape[1] or actual_h != bgr.shape[0]:
                            actual_h, actual_w = bgr.shape[:2]
                            self.started.emit(actual_w, actual_h, cfg.codec.upper())

                        now = time.perf_counter()
                        with self._frame_lock:
                            self._latest_frame = bgr
                            self._latest_seq += 1
                            self._latest_ts = now

                        if not got_frame_this_try:
                            got_frame_this_try = True
                            if not first_frame_emitted:
                                first_frame_emitted = True
                                self.first_frame_ready.emit(actual_w, actual_h, cfg.codec.upper())

                        frame_count += 1
                        elapsed = now - win_start
                        if elapsed >= 0.5:
                            fps = frame_count / elapsed
                            avg_ms = decode_ms_acc / max(1, frame_count)
                            self.stats_updated.emit({
                                "fps": round(fps, 1),
                                "width": actual_w,
                                "height": actual_h,
                                "codec": cfg.codec.upper(),
                                "decode_ms": round(avg_ms, 1),
                            })
                            win_start = now
                            frame_count = 0
                            decode_ms_acc = 0.0

                    if not got_frame_this_try:
                        last_error = f"未收到 {cfg.width}×{cfg.height} {cfg.codec} 视频帧"
                    else:
                        last_error = "视频流意外中断"
                except Exception as exc:
                    last_error = str(exc)
                finally:
                    self._active = False
                    if container is not None:
                        try:
                            container.close()
                        except Exception:
                            pass

                if self._is_cancelled(gen):
                    return

                if attempt < max_attempts:
                    self.retrying.emit(attempt + 1, max_attempts, last_error)

            if not self._is_cancelled(gen):
                self.error.emit(last_error or f"无法打开视频流 {cfg.width}×{cfg.height} {cfg.codec}")
        finally:
            if gen == self._generation:
                self._active = False
                self.stopped.emit()
