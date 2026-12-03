# Real-content materials

All audio here is freely licensed. Nothing is a recording of the operator or of
anyone identifiable from this machine. `prepare-materials.py` turns the downloaded
sources into 30 s, 48 kHz mono excerpts with fixed levels.

## Sources

| file | work | creator | licence | source |
|---|---|---|---|---|
| `src/music-bass.mp3` | "U Can Get It", from *Curses From Past Times (LP)* | ProleteR | [CC BY-NC-ND 3.0](http://creativecommons.org/licenses/by-nc-nd/3.0/) | https://archive.org/download/DWK123/ProleteR_-_05_-_U_Can_Get_It.mp3 (item: https://archive.org/details/DWK123) |
| `src/music-vocal.mp3` | "Easy" | Ben Mason | [CC BY-NC-SA 3.0](http://creativecommons.org/licenses/by-nc-sa/3.0/) | https://archive.org/download/badpanda074/BenMason-Easy.mp3 (item: https://archive.org/details/badpanda074) |
| `src/speech.mp3` | *The Adventures of Sherlock Holmes*, chapter 1 | Sir Arthur Conan Doyle, read for LibriVox | public domain | https://archive.org/download/adventures_holmes/adventureholmes_01_doyle_64kb.mp3 (item: https://archive.org/details/adventures_holmes) |

The two music tracks are used only as test signals inside this repository; the
non-commercial and no-derivatives terms still apply to the recordings themselves.

## Excerpts

`prepare-materials.py` cuts and normalises (offsets are in the script):

| output | source | offset | level |
|---|---|---|---|
| `wav/music-bass.wav` | music-bass.mp3 | 60 s | -20 dBFS RMS |
| `wav/music-vocal.wav` | music-vocal.mp3 | 55 s | -20 dBFS RMS |
| `wav/speech.wav` | speech.mp3 | 95 s | -26 dBFS RMS |

Speech at -26 dBFS matches the RMS of a 0.5-gain speaker bleed of the music, so the
double-talk cases have the talker and the bleed at equal level.

`wav/`, `src/` and `out/` are git-ignored: they are large and reproducible from the
URLs above with `python3 prepare-materials.py`.

## Audition files

`out/` holds the renderings handed to the operator, 20 s excerpts starting 2 s into
each case, 48 kHz 16-bit mono:

- `case-1-*` bass music, single-talk echo
- `case-2-*` bass music, double-talk (bleed + real speech)
- `case-3-*` vocal music, single-talk echo
- `case-4-*` vocal music, double-talk
- `case-5-*` lone speech, music silent
- `case-N-input.wav` is the near-end signal as the AEC sees it
- `case-N-output.wav` is after cancellation with `grad2-enr4`
- `case-2-stock-output.wav`, `case-4-stock-output.wav` are stock AEC3 on the same
  inputs, for comparison
- `case-2-transparent-enr4-output.wav`, `case-4-transparent-enr4-output.wav` are the
  fully transparent variant
