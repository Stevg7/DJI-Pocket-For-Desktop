"""Local MP4/MKV video + audio recorder using FFmpeg subprocess."""
from __future__ import annotations

import queue
import shutil
import subprocess
import threading
import time
from datetime import datetime
from pathlib import Path
from typing import List, Optional

import numpy as np
from PySide6.QtCore import QObject, Signal


class LocalRecorder(QObject):
    """Pipes live BGR frames into FFmpeg (with optional live DirectShow audio)."""

    state_changed = Signal(bool, str)   # is_recording, file_path
    error = Signal(str)

    def __init__(self, parent: Optional[QObject] = None) -> None:
        super().__init__(parent)
        self._proc: Optional[subprocess.Popen[bytes]] = None
        self._thread: Optional[threading.Thread] = None
        self._stderr_thread: Optional[threading.Thread] = None
        self._stderr_lines: List[str] = []
        self._queue: queue.Queue[Optional[np.ndarray]] = queue.Queue(maxsize=24)
        self._recording = False
        self._stopping = False
        self._file_path = ""
        self._size = (0, 0)
        self._start_time = 0.0
        self._dropped = 0
        self._written = 0

    @property
    def is_recording(self) -> bool:
        return self._recording

    @property
    def file_path(self) -> str:
        return self._file_path

    @property
    def elapsed_seconds(self) -> float:
        return (time.perf_counter() - self._start_time) if self._recording else 0.0

    @property
    def dropped_frames(self) -> int:
        return self._dropped

    def start(
        self,
        save_dir: str,
        width: int,
        height: int,
        fps: int,
        container: str = "mp4",
        bitrate_mbps: int = 16,
        audio_device: str = "",
    ) -> Optional[str]:
        if self._recording:
            return self._file_path

        ffmpeg = shutil.which("ffmpeg")
        if not ffmpeg:
            self.error.emit("未找到 ffmpeg，无法录制本地视频")
            return None

        out_dir = Path(save_dir)
        out_dir.mkdir(parents=True, exist_ok=True)
        ext = "mkv" if container.lower() == "mkv" else "mp4"
        ts = datetime.now().strftime("%Y%m%d_%H%M%S")
        out_path = out_dir / f"Pocket3_{ts}.{ext}"

        cmd = [
            ffmpeg,
            "-y",
            "-hide_banner",
            "-loglevel", "error",
            "-f", "rawvideo",
            "-pix_fmt", "bgr24",
            "-s", f"{width}x{height}",
            "-r", str(max(1, fps)),
            "-i", "pipe:0",
        ]
        if audio_device:
            cmd += [
                "-thread_queue_size", "512",
                "-f", "dshow",
                "-i", f"audio={audio_device}",
                "-c:a", "aac",
                "-b:a", "192k",
            ]

        cmd += [
            "-c:v", "libx264",
            "-preset", "veryfast",
            "-tune", "zerolatency",
            "-pix_fmt", "yuv420p",
            "-b:v", f"{max(2, bitrate_mbps)}M",
        ]
        if ext == "mp4":
            cmd += ["-movflags", "+faststart"]
        if audio_device:
            cmd += ["-shortest"]
        cmd.append(str(out_path))

        creationflags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
        self._stderr_lines = []
        try:
            self._proc = subprocess.Popen(
                cmd,
                stdin=subprocess.PIPE,
                stderr=subprocess.PIPE,
                creationflags=creationflags,
            )
        except Exception as exc:
            self.error.emit(f"启动录制失败: {exc}")
            return None

        self._size = (width, height)
        self._file_path = str(out_path)
        self._recording = True
        self._stopping = False
        self._start_time = time.perf_counter()
        self._dropped = 0
        self._written = 0
        while not self._queue.empty():
            try:
                self._queue.get_nowait()
            except queue.Empty:
                break

        self._stderr_thread = threading.Thread(target=self._drain_stderr, args=(self._proc,), daemon=True, name="RecorderStderr")
        self._stderr_thread.start()
        self._thread = threading.Thread(target=self._writer_loop, args=(self._proc,), daemon=True, name="RecorderWriter")
        self._thread.start()

        # Brief wait catches fast startup errors (e.g. bad audio device name)
        time.sleep(0.55 if audio_device else 0.20)
        if self._proc is None or self._proc.poll() is not None:
            if self._stderr_thread is not None:
                self._stderr_thread.join(timeout=1.0)
            err_txt = " ".join(self._stderr_lines).strip()
            self._recording = False
            self._proc = None
            self.error.emit(f"启动录制失败：{err_txt[:220] or 'FFmpeg 立即退出'}")
            return None

        self.state_changed.emit(True, self._file_path)
        return self._file_path

    def push_frame(self, bgr: np.ndarray) -> None:
        if not self._recording:
            return
        try:
            if bgr.shape[1] != self._size[0] or bgr.shape[0] != self._size[1]:
                return
            frame = bgr if bgr.flags["C_CONTIGUOUS"] else np.ascontiguousarray(bgr)
            self._queue.put_nowait(frame.copy())
        except queue.Full:
            self._dropped += 1

    def stop(self) -> None:
        if not self._recording and self._proc is None:
            return
        was_recording = self._recording
        self._stopping = True
        self._recording = False
        try:
            self._queue.put(None, timeout=1.0)
        except Exception:
            pass
        if self._thread is not None:
            self._thread.join(timeout=4.0)
            self._thread = None

        proc = self._proc
        self._proc = None
        if proc is not None:
            try:
                if proc.stdin:
                    proc.stdin.close()
            except Exception:
                pass
            try:
                proc.wait(timeout=5.0)
            except Exception:
                proc.kill()
            if self._stderr_thread is not None:
                self._stderr_thread.join(timeout=1.0)
                self._stderr_thread = None
            if proc.returncode not in (0, None):
                err = " ".join(self._stderr_lines).strip()
                if err:
                    self.error.emit(f"录制异常退出: {err[:240]}")
        if was_recording:
            self.state_changed.emit(False, self._file_path)

    def _drain_stderr(self, proc: subprocess.Popen[bytes]) -> None:
        if proc.stderr is None:
            return
        try:
            for raw in iter(proc.stderr.readline, b""):
                line = raw.decode("utf-8", errors="ignore").strip()
                if line and len(self._stderr_lines) < 20:
                    self._stderr_lines.append(line)
        except Exception:
            pass

    def _writer_loop(self, proc: subprocess.Popen[bytes]) -> None:
        if proc.stdin is None:
            return
        failed = False
        while True:
            item = self._queue.get()
            if item is None:
                break
            try:
                proc.stdin.write(item.tobytes())
                self._written += 1
            except Exception:
                failed = True
                break

        if failed and not self._stopping:
            # Unexpected FFmpeg termination during recording
            self._recording = False
            try:
                proc.wait(timeout=2.0)
            except Exception:
                pass
            if self._stderr_thread is not None:
                self._stderr_thread.join(timeout=1.0)
            err = " ".join(self._stderr_lines).strip()
            self.error.emit(f"录制中断：{err[:220] or 'FFmpeg 管道已断开'}")
            self.state_changed.emit(False, self._file_path)
