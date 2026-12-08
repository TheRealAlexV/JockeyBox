#!/usr/bin/env python3
"""Word-level lyric alignment sidecar using torchaudio's MMS forced aligner.

This is a port of the word-timing half of opensing's helper/make.py
(``words_of``/``listen``/``place``) with no dependency on the rest of that tool.
It only times words; line reconciliation against LRCLIB lives in C#
(``JockeyBox.Lyrics.LrcReconcile``).

Contract:
    python mms_align.py <audio.wav|mp3> <input.json> <output.json>
    python mms_align.py --check

Input (read as utf-8-sig so a BOM from the C# writer is harmless):
    {"lines": [{"text": "..."}], "language_hint": "en" | null}

Output, success:
    {"status": "ok", "model": "mms_fa", "mean_score": 0.83,
     "lines": [{"text": "...", "words": [
        {"start_ms": 12150, "end_ms": 12300, "text": "I", "score": 0.91}]}]}

Output, failure (``reason`` is one of the four typed tokens below):
    {"status": "error", "reason": "no_model"|"no_audio"|"empty_input"|"align_failed",
     "detail": "human readable"}

Progress:
    ``progress <0-100> <stage>`` lines on stdout, flushed, one per update.
    Stages never contain a space.

Model files go to $JOCKEYBOX_MMS_MODELS, else $JOCKEYBOX_MODELS_DIR, else
$JOCKEYBOX_HOME/uvr-models (the directory the separation engine owns).
"""

from __future__ import annotations

import json
import os
import re
import statistics
import sys
import unicodedata
from pathlib import Path

SAMPLE_RATE = 16_000
FRAME_MS = 20          # MMS_FA emits one frame every 20 ms
STEP_FRAMES = 20 * 50  # 20 s windows
HOP = 320              # model input hop, in samples
CONTEXT = 2 * SAMPLE_RATE  # 2 s of context on each side of a window


def models_dir() -> Path:
    env = os.environ.get("JOCKEYBOX_MMS_MODELS") or os.environ.get("JOCKEYBOX_MODELS_DIR")
    if env:
        return Path(env)
    home = os.environ.get("JOCKEYBOX_HOME")
    if home:
        return Path(home) / "uvr-models"
    appdata = os.environ.get("APPDATA")
    if appdata:
        return Path(appdata) / "JockeyBox" / "uvr-models"
    return Path.home() / ".local" / "share" / "JockeyBox" / "uvr-models"


def progress(pct: float, stage: str) -> None:
    value = max(0, min(100, int(pct)))
    sys.stdout.write(f"progress {value} {stage}\n")
    sys.stdout.flush()


def sound_of(word: str) -> str:
    """The letters the aligner can hear: make.py ``words_of`` exactly."""
    text = unicodedata.normalize("NFKD", word.lower().replace("\u2019", "'"))
    text = "".join(c for c in text if not unicodedata.combining(c))
    return re.sub(r"[^a-z']", "", text)


def write_error(out_path: str, reason: str, detail: str) -> None:
    payload = {"status": "error", "reason": reason, "detail": detail}
    try:
        if out_path:
            with open(out_path, "w", encoding="utf-8") as fh:
                json.dump(payload, fh, indent=2)
    except OSError:
        pass
    progress(100, "error")


def load_audio(path: str):
    import torch
    import torchaudio

    wave, rate = torchaudio.load(path)  # ffmpeg/soundfile backend picks the format
    if wave.dim() == 2 and wave.size(0) > 1:
        wave = wave.mean(dim=0, keepdim=True)
    if rate != SAMPLE_RATE:
        wave = torchaudio.functional.resample(wave, rate, SAMPLE_RATE)
    return wave.squeeze(0)


def load_model():
    import torch
    from torchaudio.pipelines import MMS_FA

    torch.hub.set_dir(str(models_dir()))
    model = MMS_FA.get_model()
    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    return MMS_FA, model.to(device).eval()


def listen(wave, model):
    """(frames, letters) scores for the whole track, 20 ms per frame."""
    import torch

    device = next(model.parameters()).device
    length = -(-wave.numel() // STEP_FRAMES) * STEP_FRAMES
    padded = torch.nn.functional.pad(wave, (CONTEXT, length - wave.numel() + CONTEXT + 400))
    pieces = []
    total = max(1, length // STEP_FRAMES)
    with torch.inference_mode():
        for n, at in enumerate(range(0, length, STEP_FRAMES)):
            chunk = padded[at:at + STEP_FRAMES + 2 * CONTEXT + 400][None].to(device)
            emissions, _ = model(chunk)
            pieces.append(emissions[0, CONTEXT // HOP:(CONTEXT + STEP_FRAMES) // HOP].float().cpu())
            progress(5 + 75 * (n + 1) / total, "align")
    return torch.cat(pieces)


def place(heard, lines):
    """{(line, word): (start_frame, end_frame, score)} in whole-track frames."""
    import torch
    from torchaudio.functional import forced_align, merge_tokens

    bundle = _BUNDLE
    letters, star = bundle.get_dict(), bundle.get_dict()["*"]
    tokens, owner = [star], [None]  # the star soaks up intros, solos and ad-libs
    for i, words in enumerate(lines):
        for j, (_, sound) in enumerate(words):
            for ch in sound:  # a word with no hearable letters contributes no tokens
                tokens.append(letters[ch])
                owner.append((i, j))
        tokens.append(star)
        owner.append(None)

    repeats = sum(a == b for a, b in zip(tokens, tokens[1:]))
    if len(tokens) < 3 or len(tokens) + repeats > len(heard):
        raise ValueError("token stream does not fit the audio")

    path, scores = forced_align(heard[None].contiguous(),
                                torch.tensor([tokens], dtype=torch.int32), blank=0)
    spans = merge_tokens(path[0], scores[0].exp())
    found: dict = {}
    for who, span in zip(owner, spans, strict=True):
        if who is not None:
            found.setdefault(who, []).append(span)

    out = {}
    for key, spans in found.items():
        score = sum(s.score * len(s) for s in spans) / sum(len(s) for s in spans)
        out[key] = (spans[0].start, spans[-1].end, float(score))
    return out


_BUNDLE = None


def align(audio_path: str, lines):
    global _BUNDLE

    progress(2, "audio")
    if not os.path.isfile(audio_path):
        raise _Failure("no_audio", f"audio not found: {audio_path}")
    try:
        wave = load_audio(audio_path)
    except Exception as exc:  # unreadable/corrupt audio
        raise _Failure("no_audio", f"{type(exc).__name__}: {exc}") from exc
    if wave.numel() == 0:
        raise _Failure("no_audio", "audio is empty")

    progress(5, "model")
    try:
        _BUNDLE, model = load_model()
    except Exception as exc:  # absent checkpoint and offline fetch
        raise _Failure("no_model", f"{type(exc).__name__}: {exc}") from exc

    heard = listen(wave, model)
    progress(82, "place")
    found = place(heard, lines)

    out_lines = []
    scores = []
    for i, words in enumerate(lines):
        placeable = [(j, found[(i, j)]) for j in range(len(words)) if (i, j) in found]
        if not placeable:
            out_lines.append({"text": _TEXTS[i], "words": []})
            continue

        line_start = placeable[0][1][0]
        line_end = placeable[-1][1][1]
        if line_end <= line_start:
            line_end = line_start + 1
        count = len(words)
        timed = []
        for j in range(count):
            if (i, j) in found:
                start, end, score = found[(i, j)]
            else:
                start = line_start + (line_end - line_start) * j // max(1, count)
                end = line_start + (line_end - line_start) * (j + 1) // max(1, count)
                score = 0.0
            start_ms = int(round(start * FRAME_MS))
            end_ms = max(start_ms + FRAME_MS, int(round(end * FRAME_MS)))
            timed.append({"start_ms": start_ms, "end_ms": end_ms,
                          "text": words[j][0], "score": round(float(score), 4)})
            if (i, j) in found:
                scores.append(float(score))
        out_lines.append({"text": _TEXTS[i], "words": timed})

    return {
        "status": "ok",
        "model": "mms_fa",
        "lines": out_lines,
        "mean_score": round(statistics.mean(scores), 4) if scores else 0.0,
    }


class _Failure(Exception):
    def __init__(self, reason: str, detail: str):
        super().__init__(detail)
        self.reason = reason
        self.detail = detail


_TEXTS: list[str] = []


def check() -> int:
    """Loads the model and aligns a 3-second silent buffer."""
    import torch
    from torchaudio.functional import forced_align

    progress(5, "model")
    try:
        bundle, model = load_model()
    except Exception as exc:
        print(f"no_model {type(exc).__name__}: {exc}")
        return 1
    progress(60, "align")
    try:
        silence = torch.zeros(1, 3 * SAMPLE_RATE)
        device = next(model.parameters()).device
        with torch.inference_mode():
            emissions, _ = model(silence.to(device))
        letters = bundle.get_dict()
        tokens = [letters["h"], letters["i"]]
        forced_align(emissions[0][None], torch.tensor([tokens], dtype=torch.int32), blank=0)
    except Exception as exc:
        print(f"align_failed {type(exc).__name__}: {exc}")
        return 1
    progress(100, "done")
    print("ok")
    return 0


def main(argv) -> int:
    global _TEXTS

    if "--check" in argv[1:]:
        return check()
    if len(argv) != 4:
        sys.stderr.write("usage: mms_align.py <audio> <input.json> <output.json> | --check\n")
        return 2

    audio_path, in_path, out_path = argv[1], argv[2], argv[3]
    progress(0, "input")

    try:
        with open(in_path, "r", encoding="utf-8-sig") as fh:
            payload = json.load(fh)
    except Exception as exc:
        write_error(out_path, "empty_input", f"input unreadable: {type(exc).__name__}: {exc}")
        return 1

    raw_lines = payload.get("lines") or []
    _TEXTS = [str(item.get("text", "")) if isinstance(item, dict) else str(item) for item in raw_lines]
    lines = [[(word, sound_of(word)) for word in text.split()] for text in _TEXTS]

    if not any(sound for words in lines for _, sound in words):
        write_error(out_path, "empty_input", "no line has a word the aligner can use")
        return 1

    try:
        result = align(audio_path, lines)
    except _Failure as exc:
        write_error(out_path, exc.reason, exc.detail)
        return 1
    except Exception as exc:  # never a bare traceback on stdout
        write_error(out_path, "align_failed", f"{type(exc).__name__}: {exc}")
        return 1

    with open(out_path, "w", encoding="utf-8") as fh:
        json.dump(result, fh, indent=2)
    progress(100, "done")
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
