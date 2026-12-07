"""Zero-dependency Always-On Background Voice & TTS Daemon for Game Sidekick.

Keeps TTS playback and global-hotkey voice commands running continuously in the background
even when the WebUI browser tab is closed or the player is in fullscreen Stardew Valley.

- Background TTS: polls CoopBridge/v1 /coop/v1/events and speaks new AI replies sequentially
  directly on OS speakers (OpenAI /audio/speech, local GPT-SoVITS /tts, or zero-key OS TTS).
- Global Hotkey Voice Command (Windows zero-dep winmm.dll + user32.dll): press/hold F9 (or
  configured hotkey) inside the game to speak -> auto-transcribe -> smartly route chat/command
  straight to CoopBridge/v1 without ever opening the WebUI panel!
"""
from __future__ import annotations

import array
import base64
import collections
import ctypes
import json
import logging
import math
import os
import queue
import re
import shutil
import subprocess
import tempfile
import threading
import time
import uuid
import wave
from http.client import HTTPException
from pathlib import Path
from typing import Any

LOG = logging.getLogger(__name__)
VOICE_IO_ERRORS = (OSError, HTTPException, subprocess.SubprocessError, wave.Error, ValueError)

LANG_TAG_RE = re.compile(r"^[A-Za-z]{2,3}(?:-[A-Za-z0-9]{2,8})?$")


def sanitize_lang_tag(lang: str | None, default: str = "zh-CN") -> str:
    val = str(lang or "").strip()
    return val if LANG_TAG_RE.fullmatch(val) else default

# Windows virtual-key codes for common non-conflicting Stardew Valley hotkeys
HOTKEY_VK_MAP: dict[str, int] = {
    "F9": 0x78,
    "F7": 0x76,
    "F6": 0x75,
    "V": 0x56,
    "RALT": 0xA5,
    "SCROLL": 0x91,
}


def strip_wake_word(text: str, wake_words_csv: str) -> tuple[bool, str]:
    """Check optional wake words (comma/Chinese-comma separated).
    If wake_words_csv is empty, every utterance matches immediately.
    Otherwise returns (True, stripped_text) only when text begins with one of the wake words.
    """
    raw = text.strip()
    if not raw:
        return False, ""
    words = [w.strip() for w in wake_words_csv.replace("，", ",").replace("、", ",").split(",") if w.strip()]
    if not words:
        return True, raw
    low = raw.lower()
    for w in sorted(words, key=len, reverse=True):
        wl = w.lower()
        if low.startswith(wl):
            rest = raw[len(w):].lstrip(" ，,。！？!?：:、")
            return (True, rest) if rest else (False, "")
    return False, ""


class OsAudioPlayer:
    """Zero-dependency cross-platform speaker playback (WAV/MP3) + zero-key OS TTS fallback."""

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._play_lock = threading.Lock()
        self._stop_flag = threading.Event()
        self._active_proc: subprocess.Popen[bytes] | None = None
        self._active_mci_alias: str | None = None

    def stop(self) -> None:
        # Signal owning playback thread cleanly (Windows MCI aliases are thread-affine;
        # the playback loop checks _stop_flag every 40ms and closes MCI on its own thread).
        self._stop_flag.set()
        with self._lock:
            proc = self._active_proc
        if proc is not None:
            try:
                proc.terminate()
            except OSError as exc:
                LOG.warning("Audio cleanup failed: %s", exc)

    def synthesize_os_tts_wav(self, text: str, speed: float = 1.0, out_wav: Path | None = None) -> Path | None:
        """Zero-key OS-native TTS synthesis to WAV (Windows System.Speech) or direct playback fallback."""
        clean = text.replace("\r", " ").replace("\n", " ").strip()[:360]
        if not clean:
            return None
        if os.name == "nt":
            target = out_wav or (Path(tempfile.gettempdir()) / f"gs_tts_{uuid.uuid4().hex[:10]}.wav")
            rate = max(-6, min(6, int(round((speed - 1.0) * 8))))
            b64_text = base64.b64encode(clean.encode("utf-8")).decode("ascii")
            ps = (
                "Add-Type -AssemblyName System.Speech; "
                "$s = New-Object System.Speech.Synthesis.SpeechSynthesizer; "
                f"$s.Rate = {rate}; "
                f"$txt = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{b64_text}')); "
                f"$s.SetOutputToWaveFile('{str(target).replace(chr(39), chr(39)*2)}'); "
                "$s.Speak($txt); $s.Dispose()"
            )
            creation_flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
            r = subprocess.run(
                ["powershell", "-NoProfile", "-Command", ps],
                stdin=subprocess.DEVNULL,
                capture_output=True,
                timeout=20,
                creationflags=creation_flags,
            )
            if r.returncode == 0 and target.is_file() and target.stat().st_size > 44:
                return target
            return None
        return None

    def play_os_direct_tts(self, text: str, speed: float = 1.0, volume: float = 0.9) -> bool:
        """Speak text using OS-native zero-key TTS directly on speakers."""
        clean = text.replace("\r", " ").replace("\n", " ").strip()[:360]
        if not clean:
            return False
        self.stop()
        with self._play_lock:
            self._stop_flag.clear()
            if os.name == "nt":
                wav = self.synthesize_os_tts_wav(clean, speed=speed)
                if not wav:
                    return False
                try:
                    return self._play_audio_file_locked(wav, volume=volume)
                finally:
                    try:
                        wav.unlink(missing_ok=True)
                    except OSError as exc:
                        LOG.warning("Cannot remove temporary audio file: %s", exc)
            if shutil.which("say"):
                wpm = max(110, min(300, int(round(190 * speed))))
                return self._run_proc(["say", "-r", str(wpm), clean])
            if shutil.which("espeak-ng"):
                wpm = max(110, min(280, int(round(165 * speed))))
                return self._run_proc(["espeak-ng", "-v", "zh", "-s", str(wpm), clean])
            if shutil.which("spd-say"):
                return self._run_proc(["spd-say", "-w", clean])
            return False

    def play_audio_bytes(self, data: bytes, content_type: str = "audio/mpeg", volume: float = 0.9) -> bool:
        ext = ".wav" if "wav" in content_type.lower() else (".ogg" if "ogg" in content_type.lower() else ".mp3")
        tmp = Path(tempfile.gettempdir()) / f"gs_play_{uuid.uuid4().hex[:10]}{ext}"
        try:
            tmp.write_bytes(data)
            return self.play_audio_file(tmp, volume=volume)
        finally:
            try:
                tmp.unlink(missing_ok=True)
            except OSError as exc:
                LOG.warning("Cannot remove temporary audio file: %s", exc)

    def play_audio_file(self, path: Path, volume: float = 0.9) -> bool:
        self.stop()
        with self._play_lock:
            self._stop_flag.clear()
            return self._play_audio_file_locked(path, volume=volume)

    def _play_audio_file_locked(self, path: Path, volume: float = 0.9) -> bool:
        if not path.is_file():
            return False
        vol = max(0.0, min(1.0, float(volume)))
        if os.name == "nt":
            return self._play_windows_mci(path, vol)
        if shutil.which("afplay"):
            return self._run_proc(["afplay", "-v", f"{vol:.2f}", str(path)])
        if shutil.which("ffplay"):
            return self._run_proc(["ffplay", "-nodisp", "-autoexit", "-loglevel", "quiet", "-volume", str(int(vol * 100)), str(path)])
        if shutil.which("paplay") and path.suffix.lower() == ".wav":
            return self._run_proc(["paplay", str(path)])
        if shutil.which("aplay") and path.suffix.lower() == ".wav":
            return self._run_proc(["aplay", "-q", str(path)])
        return False

    def _run_proc(self, cmd: list[str]) -> bool:
        try:
            proc = subprocess.Popen(cmd, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            with self._lock:
                self._active_proc = proc
            while proc.poll() is None:
                if self._stop_flag.is_set():
                    proc.terminate()
                    break
                time.sleep(0.05)
            return proc.returncode == 0
        except OSError as exc:
            LOG.warning("Audio operation failed: %s", exc)
            return False
        finally:
            with self._lock:
                self._active_proc = None

    def _play_windows_mci(self, path: Path, volume: float) -> bool:
        alias = f"gsplay_{uuid.uuid4().hex[:8]}"
        winmm = ctypes.windll.winmm
        with self._lock:
            self._active_mci_alias = alias
        try:
            # Prefer mpegvideo for both MP3 and WAV because Windows MCI waveaudio ignores setaudio volume.
            err = winmm.mciSendStringW(f'open "{path}" type mpegvideo alias {alias}', None, 0, 0)
            if err != 0:
                fallback_type = "waveaudio" if path.suffix.lower() == ".wav" else ""
                cmd = f'open "{path}" type {fallback_type} alias {alias}' if fallback_type else f'open "{path}" alias {alias}'
                err = winmm.mciSendStringW(cmd, None, 0, 0)
                if err != 0:
                    return False
            winmm.mciSendStringW(f"setaudio {alias} volume to {int(volume * 1000)}", None, 0, 0)
            err = winmm.mciSendStringW(f"play {alias}", None, 0, 0)
            if err != 0:
                return False
            buf = ctypes.create_unicode_buffer(64)
            deadline = time.time() + 45.0
            while time.time() < deadline and not self._stop_flag.is_set():
                if winmm.mciSendStringW(f"status {alias} mode", buf, 63, 0) != 0:
                    break
                if buf.value.strip().lower() not in ("playing", "seeking"):
                    break
                time.sleep(0.04)
            return not self._stop_flag.is_set()
        except OSError as exc:
            LOG.warning("Audio operation failed: %s", exc)
            return False
        finally:
            try:
                winmm.mciSendStringW(f"stop {alias}", None, 0, 0)
                winmm.mciSendStringW(f"close {alias}", None, 0, 0)
            except OSError as exc:
                LOG.warning("Audio cleanup failed: %s", exc)
            with self._lock:
                if self._active_mci_alias == alias:
                    self._active_mci_alias = None


class WindowsMicRecorder:
    """Zero-dependency Windows microphone recorder using built-in winmm.dll MCI."""

    def __init__(self) -> None:
        self._alias: str | None = None
        self._recording = False

    @property
    def recording(self) -> bool:
        return self._recording

    def start(self) -> bool:
        if os.name != "nt" or self._recording:
            return False
        winmm = ctypes.windll.winmm
        if winmm.waveInGetNumDevs() <= 0:
            return False
        alias = f"gsrec_{uuid.uuid4().hex[:8]}"
        if winmm.mciSendStringW(f"open new type waveaudio alias {alias}", None, 0, 0) != 0:
            return False
        winmm.mciSendStringW(f"set {alias} time format ms", None, 0, 0)
        # MCI waveaudio requires alignment & bytespersec in the SAME set command as bitspersample,
        # otherwise it silently returns MCIERR_OUTOFRANGE (282) and falls back to 8-bit 11025 Hz.
        fmt_err = winmm.mciSendStringW(
            f"set {alias} format tag pcm channels 1 samplespersec 16000 bitspersample 16 alignment 2 bytespersec 32000",
            None,
            0,
            0,
        )
        if fmt_err != 0:
            # Fallback to standard 44.1 kHz 16-bit mono if an audio driver rejects 16 kHz.
            winmm.mciSendStringW(
                f"set {alias} format tag pcm channels 1 samplespersec 44100 bitspersample 16 alignment 2 bytespersec 88200",
                None,
                0,
                0,
            )
        if winmm.mciSendStringW(f"record {alias}", None, 0, 0) != 0:
            winmm.mciSendStringW(f"close {alias}", None, 0, 0)
            return False
        self._alias = alias
        self._recording = True
        return True

    def stop_and_save(self, out_wav: Path) -> bool:
        if not self._recording or not self._alias:
            return False
        alias = self._alias
        self._alias = None
        self._recording = False
        winmm = ctypes.windll.winmm
        try:
            winmm.mciSendStringW(f"stop {alias}", None, 0, 0)
            err = winmm.mciSendStringW(f'save {alias} "{out_wav}"', None, 0, 0)
            return err == 0 and out_wav.is_file() and out_wav.stat().st_size > 100
        except OSError as exc:
            LOG.warning("Audio operation failed: %s", exc)
            return False
        finally:
            try:
                winmm.mciSendStringW(f"close {alias}", None, 0, 0)
            except OSError as exc:
                LOG.warning("Audio cleanup failed: %s", exc)


def pcm16_rms(pcm_bytes: bytes) -> float:
    """Compute RMS amplitude (0..32768) for 16-bit signed little-endian mono PCM without audioop."""
    n = len(pcm_bytes) // 2
    if n <= 0:
        return 0.0
    samples = array.array("h")
    samples.frombytes(pcm_bytes[: n * 2])
    acc = 0
    for s in samples:
        acc += s * s
    return math.sqrt(acc / n)


def write_pcm16_wav(pcm_bytes: bytes, out_wav: Path, sample_rate: int = 16000) -> None:
    with wave.open(str(out_wav), "wb") as wf:
        wf.setnchannels(1)
        wf.setsampwidth(2)
        wf.setframerate(sample_rate)
        wf.writeframes(pcm_bytes)


class VadSpeechSegmenter:
    """Lightweight adaptive-noise RMS Voice Activity Detector over 100ms 16-bit PCM chunks."""

    def __init__(
        self,
        *,
        min_rms: float = 460.0,
        noise_mult: float = 2.6,
        pre_roll_chunks: int = 3,
        confirm_chunks: int = 2,
        silence_chunks: int = 9,
        max_speech_chunks: int = 120,
    ) -> None:
        self.min_rms = float(min_rms)
        self.noise_mult = float(noise_mult)
        self.pre_roll_chunks = max(0, int(pre_roll_chunks))
        self.confirm_chunks = max(1, int(confirm_chunks))
        self.silence_chunks = max(2, int(silence_chunks))
        self.max_speech_chunks = max(10, int(max_speech_chunks))
        self.noise_floor = 120.0
        self._pre_roll: collections.deque[bytes] = collections.deque(maxlen=max(1, self.pre_roll_chunks))
        self._pending: list[bytes] = []
        self._speech: list[bytes] = []
        self._in_speech = False
        self._silent_run = 0

    def reset(self) -> None:
        self._pre_roll.clear()
        self._pending.clear()
        self._speech.clear()
        self._in_speech = False
        self._silent_run = 0

    @property
    def active(self) -> bool:
        return self._in_speech

    def feed(self, pcm_chunk: bytes) -> bytes | None:
        """Feed one ~100ms PCM chunk. Returns complete speech PCM bytes when an utterance finishes."""
        if not pcm_chunk:
            return None
        rms = pcm16_rms(pcm_chunk)
        threshold = max(self.min_rms, self.noise_floor * self.noise_mult)
        is_voice = rms >= threshold

        if not self._in_speech:
            if is_voice:
                self._pending.append(pcm_chunk)
                if len(self._pending) >= self.confirm_chunks:
                    self._in_speech = True
                    self._silent_run = 0
                    self._speech = list(self._pre_roll) + self._pending
                    self._pending = []
                    self._pre_roll.clear()
            else:
                # Slowly adapt ambient noise floor during quiet frames
                self.noise_floor = max(40.0, min(1200.0, self.noise_floor * 0.92 + rms * 0.08))
                if self._pending:
                    for c in self._pending:
                        self._pre_roll.append(c)
                    self._pending.clear()
                if self.pre_roll_chunks > 0:
                    self._pre_roll.append(pcm_chunk)
            return None

        # Inside an active speech burst
        self._speech.append(pcm_chunk)
        if is_voice:
            self._silent_run = 0
        else:
            self._silent_run += 1

        if self._silent_run >= self.silence_chunks or len(self._speech) >= self.max_speech_chunks:
            # Trim excess trailing silence (keep 200ms tail for clean STT ending)
            keep_tail = min(2, self._silent_run)
            trim = max(0, self._silent_run - keep_tail)
            out_chunks = self._speech[:-trim] if trim > 0 else self._speech
            out = b"".join(out_chunks)
            self.reset()
            return out if len(out) >= 6400 else None
        return None


class WindowsContinuousMicStream:
    """Zero-dependency 16-bit 16 kHz mono PCM streaming microphone reader via Windows winmm.dll."""

    def __init__(self, sample_rate: int = 16000, chunk_ms: int = 100, num_buffers: int = 4) -> None:
        self.sample_rate = sample_rate
        self.chunk_bytes = int(sample_rate * 2 * chunk_ms / 1000)
        self.num_buffers = max(3, num_buffers)
        self._hwi: Any = None
        self._evt: Any = None
        self._bufs: list[tuple[Any, Any]] = []
        self._winmm: Any = None
        self._kernel32: Any = None

    def open(self) -> bool:
        if os.name != "nt":
            return False
        from ctypes import wintypes

        class _WAVEFORMATEX(ctypes.Structure):
            _fields_ = [
                ("wFormatTag", wintypes.WORD),
                ("nChannels", wintypes.WORD),
                ("nSamplesPerSec", wintypes.DWORD),
                ("nAvgBytesPerSec", wintypes.DWORD),
                ("nBlockAlign", wintypes.WORD),
                ("wBitsPerSample", wintypes.WORD),
                ("cbSize", wintypes.WORD),
            ]

        class _WAVEHDR(ctypes.Structure):
            _fields_ = [
                ("lpData", ctypes.c_void_p),
                ("dwBufferLength", wintypes.DWORD),
                ("dwBytesRecorded", wintypes.DWORD),
                ("dwUser", ctypes.c_void_p),
                ("dwFlags", wintypes.DWORD),
                ("dwLoops", wintypes.DWORD),
                ("lpNext", ctypes.c_void_p),
                ("reserved", ctypes.c_void_p),
            ]

        winmm = ctypes.windll.winmm
        kernel32 = ctypes.windll.kernel32
        if winmm.waveInGetNumDevs() <= 0:
            return False

        kernel32.CreateEventW.argtypes = [ctypes.c_void_p, wintypes.BOOL, wintypes.BOOL, wintypes.LPCWSTR]
        kernel32.CreateEventW.restype = wintypes.HANDLE
        kernel32.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
        kernel32.WaitForSingleObject.restype = wintypes.DWORD
        kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
        kernel32.CloseHandle.restype = wintypes.BOOL

        winmm.waveInOpen.argtypes = [ctypes.POINTER(wintypes.HANDLE), wintypes.UINT, ctypes.POINTER(_WAVEFORMATEX), ctypes.c_void_p, ctypes.c_void_p, wintypes.DWORD]
        winmm.waveInOpen.restype = wintypes.UINT
        winmm.waveInPrepareHeader.argtypes = [wintypes.HANDLE, ctypes.POINTER(_WAVEHDR), wintypes.UINT]
        winmm.waveInUnprepareHeader.argtypes = [wintypes.HANDLE, ctypes.POINTER(_WAVEHDR), wintypes.UINT]
        winmm.waveInAddBuffer.argtypes = [wintypes.HANDLE, ctypes.POINTER(_WAVEHDR), wintypes.UINT]
        winmm.waveInStart.argtypes = [wintypes.HANDLE]
        winmm.waveInReset.argtypes = [wintypes.HANDLE]
        winmm.waveInClose.argtypes = [wintypes.HANDLE]

        evt = kernel32.CreateEventW(None, False, False, None)
        if not evt:
            return False
        hwi = wintypes.HANDLE()
        fmt = _WAVEFORMATEX(1, 1, self.sample_rate, self.sample_rate * 2, 2, 16, 0)
        if winmm.waveInOpen(ctypes.byref(hwi), 0xFFFFFFFF, ctypes.byref(fmt), evt, 0, 0x00050000) != 0:
            kernel32.CloseHandle(evt)
            return False

        bufs: list[tuple[Any, Any]] = []
        try:
            for _ in range(self.num_buffers):
                raw = ctypes.create_string_buffer(self.chunk_bytes)
                hdr = _WAVEHDR()
                hdr.lpData = ctypes.addressof(raw)
                hdr.dwBufferLength = self.chunk_bytes
                if winmm.waveInPrepareHeader(hwi, ctypes.byref(hdr), ctypes.sizeof(_WAVEHDR)) != 0:
                    raise OSError("waveInPrepareHeader_failed")
                if winmm.waveInAddBuffer(hwi, ctypes.byref(hdr), ctypes.sizeof(_WAVEHDR)) != 0:
                    raise OSError("waveInAddBuffer_failed")
                bufs.append((raw, hdr))
            if winmm.waveInStart(hwi) != 0:
                raise OSError("waveInStart_failed")
        except OSError as exc:
            LOG.warning("Cannot start the microphone: %s", exc)
            try:
                winmm.waveInReset(hwi)
                for _, hdr in bufs:
                    winmm.waveInUnprepareHeader(hwi, ctypes.byref(hdr), ctypes.sizeof(_WAVEHDR))
                winmm.waveInClose(hwi)
            except OSError as exc:
                LOG.warning("Audio cleanup failed: %s", exc)
            kernel32.CloseHandle(evt)
            return False

        self._hwi = hwi
        self._evt = evt
        self._bufs = bufs
        self._winmm = winmm
        self._kernel32 = kernel32
        return True

    def read_chunks(self, timeout_ms: int = 200) -> list[bytes]:
        if not self._hwi or not self._evt:
            return []
        self._kernel32.WaitForSingleObject(self._evt, timeout_ms)
        out: list[bytes] = []
        for raw, hdr in self._bufs:
            if hdr.dwFlags & 0x00000001:  # WHDR_DONE
                n = int(hdr.dwBytesRecorded)
                if n > 0:
                    out.append(raw.raw[:n])
                hdr.dwBytesRecorded = 0
                self._winmm.waveInAddBuffer(self._hwi, ctypes.byref(hdr), ctypes.sizeof(hdr))
        return out

    def close(self) -> None:
        hwi, evt, bufs = self._hwi, self._evt, self._bufs
        self._hwi = None
        self._evt = None
        self._bufs = []
        if hwi and self._winmm:
            try:
                self._winmm.waveInReset(hwi)
                for _, hdr in bufs:
                    self._winmm.waveInUnprepareHeader(hwi, ctypes.byref(hdr), ctypes.sizeof(hdr))
                self._winmm.waveInClose(hwi)
            except OSError as exc:
                LOG.warning("Audio cleanup failed: %s", exc)
        if evt and self._kernel32:
            try:
                self._kernel32.CloseHandle(evt)
            except OSError as exc:
                LOG.warning("Audio cleanup failed: %s", exc)


def _beep(freq: int, ms: int) -> None:
    if os.name != "nt":
        return
    try:
        import winsound
        winsound.Beep(freq, ms)
    except (ImportError, RuntimeError) as exc:
        LOG.warning("Cannot play signal tone: %s", exc)


class BackgroundVoiceDaemon:
    """Always-on background TTS listener + global hotkey voice command loop."""

    def __init__(self, state: Any, player: OsAudioPlayer | None = None) -> None:
        self.state = state
        self.player = player or OsAudioPlayer()
        self._mic = WindowsMicRecorder()
        self._stop = threading.Event()
        self._tts_queue: queue.Queue[str] = queue.Queue(maxsize=8)
        self._threads: list[threading.Thread] = []
        self._started = False
        self._lock = threading.Lock()

        # Live runtime telemetry shown in WebUI sidebar & Voice tab
        self._connected = False
        self._session_id = ""
        self._last_seq = 0
        self._primed = False
        self._speaking = False
        self._listening = False
        self._hands_free_active = False
        self._tts_cooldown_until = 0.0
        self._last_spoken = ""
        self._last_heard = ""
        self._last_action = ""
        self._last_error = ""
        self._spoken_count = 0
        self._command_count = 0

    def start(self) -> None:
        with self._lock:
            if self._started:
                return
            self._started = True
            self._stop.clear()
        targets = [
            ("gs-voice-events", self._event_poll_loop),
            ("gs-voice-tts", self._tts_worker_loop),
        ]
        if os.name == "nt":
            targets.append(("gs-voice-hotkey", self._hotkey_loop))
            targets.append(("gs-voice-vad", self._vad_loop))
        for name, fn in targets:
            t = threading.Thread(target=fn, name=name, daemon=True)
            t.start()
            self._threads.append(t)

    def stop(self) -> None:
        self._stop.set()
        self.player.stop()
        try:
            self._tts_queue.put_nowait("")
        except queue.Full:
            pass
        for t in self._threads:
            t.join(timeout=1.5)
        self._threads.clear()
        with self._lock:
            self._started = False

    def is_background_tts_active(self) -> bool:
        vcfg = self.state.read_voice_config()
        return self._started and bool(vcfg.get("voice_background_enabled", True)) and bool(vcfg.get("tts_auto_speak", True)) and vcfg.get("tts_provider") != "off"

    def status(self) -> dict[str, Any]:
        vcfg = self.state.read_voice_config()
        bg_on = bool(vcfg.get("voice_background_enabled", True))
        hk = str(vcfg.get("voice_global_hotkey") or "F9").upper()
        return {
            "running": self._started,
            "background_enabled": bg_on,
            "background_tts_active": self.is_background_tts_active(),
            "hotkey_supported": os.name == "nt",
            "hotkey_active": self._started and bg_on and os.name == "nt" and hk in HOTKEY_VK_MAP,
            "hotkey": hk,
            "hotkey_mode": str(vcfg.get("voice_hotkey_mode") or "hold"),
            "hands_free_supported": os.name == "nt",
            "hands_free_active": self._hands_free_active,
            "game_connected": self._connected,
            "speaking": self._speaking,
            "listening": self._listening,
            "queue_size": self._tts_queue.qsize(),
            "spoken_count": self._spoken_count,
            "command_count": self._command_count,
            "last_spoken": self._last_spoken,
            "last_heard": self._last_heard,
            "last_action": self._last_action,
            "last_error": self._last_error,
        }

    def enqueue_tts(self, text: str) -> bool:
        clean = str(text or "").strip()
        if not clean:
            return False
        if self._tts_queue.full():
            try:
                self._tts_queue.get_nowait()
            except queue.Empty:
                pass
        try:
            self._tts_queue.put_nowait(clean)
            return True
        except queue.Full:
            return False

    def stop_speaking(self) -> None:
        while not self._tts_queue.empty():
            try:
                self._tts_queue.get_nowait()
            except queue.Empty:
                break
        self.player.stop()

    def process_incoming_events(self, events: list[dict[str, Any]], *, primed: bool = True) -> int:
        """Inspect CoopBridge/v1 events and enqueue qualifying messages for background TTS."""
        vcfg = self.state.read_voice_config()
        if not primed or not bool(vcfg.get("voice_background_enabled", True)):
            return 0
        if not bool(vcfg.get("tts_auto_speak", True)) or vcfg.get("tts_provider") == "off":
            return 0
        speak_milestones = bool(vcfg.get("tts_speak_milestones", False))
        queued = 0
        for ev in events:
            kind = str(ev.get("kind") or "")
            txt = str(ev.get("text") or "").strip()
            if not txt:
                continue
            if kind == "peer_chat" or (speak_milestones and kind in ("alert", "milestone", "highlight")):
                if self.enqueue_tts(txt):
                    queued += 1
        return queued

    def speak_text_once(self, text: str) -> bool:
        """Synthesize and play one utterance through the configured backend (or OS zero-key fallback)."""
        vcfg = self.state.read_voice_config()
        provider = str(vcfg.get("tts_provider") or "browser")
        if provider == "off":
            return False
        speed = float(vcfg.get("tts_speed", 1.0))
        volume = float(vcfg.get("tts_volume", 0.9))
        self._speaking = True
        try:
            if provider in ("openai", "gpt_sovits"):
                audio_bytes, ctype = self.state.synthesize_tts({"text": text, "provider": provider})
                ok = self.player.play_audio_bytes(audio_bytes, content_type=ctype, volume=volume)
            else:
                # "system" or "browser" in headless background mode -> zero-key OS native TTS!
                ok = self.player.play_os_direct_tts(text, speed=speed, volume=volume)
            if ok:
                self._last_spoken = text
                self._spoken_count += 1
                self._last_error = ""
            return ok
        except VOICE_IO_ERRORS as e:
            self._last_error = f"TTS播报失败: {e}"
            return False
        finally:
            self._speaking = False
            self._tts_cooldown_until = time.monotonic() + 0.55

    def _tts_worker_loop(self) -> None:
        while not self._stop.is_set():
            try:
                text = self._tts_queue.get(timeout=0.5)
            except queue.Empty:
                continue
            if self._stop.is_set() or not text:
                continue
            self.speak_text_once(text)

    def poll_once(self) -> int:
        """Poll bridge events once; while unprimed, drain full backlog to tail so old chats are never spoken."""
        snap = self.state.live_snapshot(after_event=self._last_seq)
        if not snap.get("connected"):
            self._connected = False
            self._primed = False
            return 0
        self._connected = True
        obs = snap.get("observe") or {}
        sid = str(obs.get("session_id") or "")
        if sid and sid != self._session_id:
            self._session_id = sid
            self._last_seq = 0
            self._primed = False
            snap = self.state.live_snapshot(after_event=0)

        ev_wrap = snap.get("events") or {}
        evs = ev_wrap.get("events") or []
        next_cursor = int(ev_wrap.get("next_cursor") or self._last_seq)
        if next_cursor > self._last_seq:
            self._last_seq = next_cursor

        if not self._primed:
            # Drain remaining historical pages (>30 events) before enabling live TTS speech.
            for _ in range(30):
                if len(evs) < 30:
                    break
                prev_seq = self._last_seq
                snap = self.state.live_snapshot(after_event=prev_seq)
                if not snap.get("connected"):
                    return 0
                ev_wrap = snap.get("events") or {}
                evs = ev_wrap.get("events") or []
                next_cursor = int(ev_wrap.get("next_cursor") or prev_seq)
                if next_cursor <= prev_seq:
                    break
                self._last_seq = next_cursor
            self._primed = True
            return 0

        if evs:
            return self.process_incoming_events(evs, primed=True)
        return 0

    def _event_poll_loop(self) -> None:
        while not self._stop.is_set():
            try:
                vcfg = self.state.read_voice_config()
                if not bool(vcfg.get("voice_background_enabled", True)):
                    self._stop.wait(1.5)
                    continue
                self.poll_once()
                if not self._connected:
                    self._stop.wait(2.5)
                    continue
            except Exception as e:
                LOG.exception("Voice event polling failed")
                self._last_error = str(e)[:160]
            self._stop.wait(1.2)

    def _transcribe_wav_file(self, wav_path: Path) -> str:
        vcfg = self.state.read_voice_config()
        stt_provider = str(vcfg.get("stt_provider") or "browser")
        if stt_provider == "openai":
            b64 = base64.b64encode(wav_path.read_bytes()).decode("ascii")
            res = self.state.transcribe_stt({"audio_base64": b64, "mime_type": "audio/wav"})
            return str(res.get("text") or "").strip()
        # Zero-key Windows native SAPI speech recognition fallback (best-effort if OS pack installed)
        if os.name == "nt":
            lang = sanitize_lang_tag(vcfg.get("stt_lang"), "zh-CN")
            ps = (
                "Add-Type -AssemblyName System.Speech; "
                f"$r = New-Object System.Speech.Recognition.SpeechRecognitionEngine([System.Globalization.CultureInfo]::GetCultureInfo('{lang}')); "
                "$r.LoadGrammar((New-Object System.Speech.Recognition.DictationGrammar)); "
                f"$r.SetInputToWaveFile('{str(wav_path).replace(chr(39), chr(39)*2)}'); "
                "$res = $r.Recognize(); if ($res) { [Console]::Write($res.Text) }; $r.Dispose()"
            )
            creation_flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
            r = subprocess.run(
                ["powershell", "-NoProfile", "-Command", ps],
                stdin=subprocess.DEVNULL,
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                timeout=15,
                creationflags=creation_flags,
            )
            if r.returncode == 0 and r.stdout.strip():
                return r.stdout.strip()
        raise ValueError("后台快捷键语音识别需要配置 OpenAI 兼容 STT（如硅基流动 SenseVoiceSmall），或在浏览器开启「持续免提监听」")

    def _finish_hotkey_recording(self) -> None:
        self._listening = False
        tmp_wav = None
        try:
            tmp_wav = Path(tempfile.gettempdir()) / f"gs_hk_{uuid.uuid4().hex[:10]}.wav"
            saved = self._mic.stop_and_save(tmp_wav)
            _beep(620, 65)
            if not saved:
                self._last_error = "录音为空或未检测到麦克风"
                return
            text = self._transcribe_wav_file(tmp_wav)
            if not text:
                self._last_error = "未识别到清晰语音"
                return
            # Pressing the global hotkey is already an explicit push-to-talk trigger;
            # strip any wake word if spoken, but never drop a hotkey utterance for omitting it.
            vcfg = self.state.read_voice_config()
            ok_wake, stripped = strip_wake_word(text, str(vcfg.get("voice_wake_words") or ""))
            clean_text = stripped if (ok_wake and stripped) else text
            self._last_heard = clean_text
            res = self.state.dispatch_voice_command({"text": clean_text})
            self._last_action = str((res.get("intent") or {}).get("summary") or "语音已发送")
            self._command_count += 1
            self._last_error = ""
            _beep(1040, 75)
        except Exception as e:
            LOG.exception("Finishing hotkey recording failed")
            self._last_error = str(e)[:180]
            _beep(330, 120)
        finally:
            try:
                if tmp_wav is not None:
                    tmp_wav.unlink(missing_ok=True)
            except OSError as exc:
                LOG.warning("Cannot remove temporary audio file: %s", exc)

    def _hotkey_loop(self) -> None:
        """Poll global hotkey via GetAsyncKeyState without hooking keyboard or disturbing game focus."""
        user32 = ctypes.windll.user32
        prev_down = False
        rec_started_at = 0.0
        while not self._stop.is_set():
            vcfg = self.state.read_voice_config()
            bg_on = bool(vcfg.get("voice_background_enabled", True))
            hk = str(vcfg.get("voice_global_hotkey") or "F9").upper()
            vk = HOTKEY_VK_MAP.get(hk, 0)
            if not bg_on or not vk or vcfg.get("stt_provider") == "off":
                if self._mic.recording:
                    self._finish_hotkey_recording()
                prev_down = False
                self._stop.wait(0.4)
                continue

            down = bool(user32.GetAsyncKeyState(vk) & 0x8000)
            mode = str(vcfg.get("voice_hotkey_mode") or "hold")

            if mode == "toggle":
                if down and not prev_down:
                    if not self._mic.recording:
                        self.player.stop()
                        if self._mic.start():
                            self._listening = True
                            rec_started_at = time.time()
                            _beep(880, 65)
                    else:
                        self._finish_hotkey_recording()
            else:
                # Hold-to-talk (default): press & hold hotkey to speak, release to send
                if down and not prev_down and not self._mic.recording:
                    self.player.stop()
                    if self._mic.start():
                        self._listening = True
                        rec_started_at = time.time()
                        _beep(880, 65)
                elif not down and prev_down and self._mic.recording:
                    self._finish_hotkey_recording()

            # Safety cap: stop any accidental stuck recording at 20s
            if self._mic.recording and (time.time() - rec_started_at) > 20.0:
                self._finish_hotkey_recording()

            prev_down = down
            self._stop.wait(0.04)

    def _handle_vad_pcm(self, pcm_bytes: bytes) -> bool:
        """Transcribe a VAD-captured 16-bit 16 kHz mono PCM utterance and dispatch if wake word matches."""
        if not pcm_bytes or len(pcm_bytes) < 6400:
            return False
        tmp_wav = Path(tempfile.gettempdir()) / f"gs_vad_{uuid.uuid4().hex[:10]}.wav"
        try:
            write_pcm16_wav(pcm_bytes, tmp_wav, sample_rate=16000)
            text = self._transcribe_wav_file(tmp_wav)
            if not text:
                return False
            vcfg = self.state.read_voice_config()
            wake_csv = str(vcfg.get("voice_wake_words") or "")
            ok_wake, clean_text = strip_wake_word(text, wake_csv)
            if not ok_wake or not clean_text:
                self._last_heard = f"{text}（等待唤醒词）"
                return False
            self._last_heard = clean_text
            res = self.state.dispatch_voice_command({"text": clean_text})
            self._last_action = str((res.get("intent") or {}).get("summary") or "语音已发送")
            self._command_count += 1
            self._last_error = ""
            _beep(960, 55)
            return True
        except VOICE_IO_ERRORS as e:
            self._last_error = str(e)[:180]
            return False
        finally:
            try:
                tmp_wav.unlink(missing_ok=True)
            except OSError as exc:
                LOG.warning("Cannot remove temporary audio file: %s", exc)

    def _vad_loop(self) -> None:
        """Headless OS-level hands-free continuous listening (Windows winmm waveInOpen + RMS VAD).

        Active when background daemon + continuous listen are both enabled and cloud/local OpenAI-compat
        STT is configured, allowing 100% hands-free voice chat even when the WebUI browser tab is closed!
        """
        stream: WindowsContinuousMicStream | None = None
        vad = VadSpeechSegmenter()
        try:
            while not self._stop.is_set():
                vcfg = self.state.read_voice_config()
                want = (
                    bool(vcfg.get("voice_background_enabled", True))
                    and bool(vcfg.get("voice_continuous_listen", False))
                    and str(vcfg.get("stt_provider") or "browser") == "openai"
                )
                if not want:
                    self._hands_free_active = False
                    if stream is not None:
                        stream.close()
                        stream = None
                        vad.reset()
                    self._stop.wait(0.8)
                    continue

                if stream is None:
                    cand = WindowsContinuousMicStream()
                    if not cand.open():
                        self._hands_free_active = False
                        self._last_error = "后台免提监听无法打开麦克风"
                        self._stop.wait(3.0)
                        continue
                    stream = cand
                    vad.reset()
                    self._hands_free_active = True

                chunks = stream.read_chunks(timeout_ms=180)
                if self._speaking or self._listening or time.monotonic() < self._tts_cooldown_until:
                    vad.reset()
                    continue
                for chunk in chunks:
                    if self._stop.is_set() or self._speaking or self._listening:
                        vad.reset()
                        break
                    speech_pcm = vad.feed(chunk)
                    if speech_pcm:
                        self._handle_vad_pcm(speech_pcm)
        finally:
            self._hands_free_active = False
            if stream is not None:
                stream.close()
