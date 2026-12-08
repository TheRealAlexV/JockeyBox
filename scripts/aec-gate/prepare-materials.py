#!/usr/bin/env python3
"""Cut and normalise the real-content excerpts used by the AEC harness.

Reads materials/src/*.mp3, writes 30 s 48 kHz mono 16-bit WAVs to materials/wav/.
Levels: music -20 dBFS RMS, speech -26 dBFS RMS (so speech RMS matches a
0.5 gain speaker bleed of the music).
"""
import subprocess
import wave
import numpy as np
from pathlib import Path

SR = 48000
DUR = 30.0

HERE = Path(__file__).resolve().parent
SRC = HERE / "materials" / "src"
OUT = HERE / "materials" / "wav"
OUT.mkdir(parents=True, exist_ok=True)

# (source, output, start seconds, target RMS dBFS)
JOBS = [
    ("music-bass.mp3", "music-bass.wav", 60.0, -20.0),
    ("music-vocal.mp3", "music-vocal.wav", 55.0, -20.0),
    ("speech.mp3", "speech.wav", 95.0, -26.0),
]


def decode(path: Path, start: float, dur: float) -> np.ndarray:
    cmd = [
        "ffmpeg", "-v", "error", "-ss", f"{start}", "-t", f"{dur}", "-i", str(path),
        "-ac", "1", "-ar", str(SR), "-f", "f32le", "-",
    ]
    raw = subprocess.run(cmd, check=True, capture_output=True).stdout
    return np.frombuffer(raw, dtype="<f4").astype(np.float64)


def write_wav(path: Path, x: np.ndarray) -> None:
    peak = np.max(np.abs(x))
    if peak > 0.99:
        x = x * (0.99 / peak)
    pcm = np.clip(np.round(x * 32767.0), -32768, 32767).astype("<i2")
    with wave.open(str(path), "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(SR)
        w.writeframes(pcm.tobytes())


for src, dst, start, target_db in JOBS:
    x = decode(SRC / src, start, DUR)
    rms = np.sqrt(np.mean(x * x))
    target = 10 ** (target_db / 20.0)
    x = x * (target / max(rms, 1e-12))
    write_wav(OUT / dst, x)
    # 10 ms frame activity, for the pause check
    frames = x[: len(x) // 480 * 480].reshape(-1, 480)
    fr = 20 * np.log10(np.maximum(np.sqrt(np.mean(frames * frames, axis=1)), 1e-9))
    active = np.mean(fr > (target_db - 30))
    print(f"{dst}: {len(x)/SR:.1f}s rms={20*np.log10(np.sqrt(np.mean(x*x))):.2f} dBFS "
          f"peak={20*np.log10(np.max(np.abs(x))):.2f} dBFS active_frames={active*100:.0f}%")
