# aec-gate

Measurement harness for `../../third_party/webrtc-aec`. Two modes.

## Synthetic sweep

```
aec-gate.exe
```

Runs the built-in config table: 10 s speech-shaped noise, echo delays 20/40/60/80/120 ms,
double-talk, and a lone talker with silence at the far end. Prints ERLE per config plus
the gate table.

## Real content

```
python3 prepare-materials.py            # needs ffmpeg; writes materials/wav/
aec-gate.exe --real <dir>               # dir contains wav/ and gets out/
```

Five cases over 30 s excerpts, echo at 40 ms, bleed gain 0.5:

1. bass music, single-talk echo
2. bass music, double-talk (bleed + real speech at equal level)
3. vocal music, single-talk echo
4. vocal music, double-talk
5. lone speech, music silent

Writes 20 s input/output WAVs (48 kHz 16-bit mono) to `materials/out/` and a table with:

- `erle`: 10 log10(sum near^2 / sum out^2) after 2 s of convergence.
- `sp_gain`: least-squares gain from the clean speech to the output, over speech-active
  frames. 0 dB means the talker's waveform survived intact; -6 dB means it was halved.
- `sp_rms`: output/input energy ratio over the same frames. Includes residual echo, so
  it reads higher than `sp_gain` when echo leaks.
- `loud_delta`: output/input energy for the lone-talker case.

### The pipeline adds 8.96 ms of delay

AEC3's output lags its input by 430 samples at 48 kHz. Every speech metric compensates
for it (`FindLag`); without that, a naive correlation reads about -48 dB and the harness
would report the talker as destroyed. Any product integration has to account for this
latency.

### Results

`real-results.txt` is the recorded run. Summary:

| config | st bass | st vocal | dt bass gain | dt vocal gain |
|---|---|---|---|---|
| stock | 26.2 | 24.3 | -1.9 | -6.1 |
| transparent-enr4 | 20.3 | 19.8 | -1.2 | -3.2 |
| transparent-enr3 | 20.9 | 20.5 | -1.3 | -3.4 |
| transparent-enr2 | 21.2 | 23.8 | -1.3 | -3.8 |
| all-transparent | 16.0 | 16.0 | -0.5 | -1.0 |
| grad2-enr4 (chosen) | 21.4 | 23.5 | -1.4 | -3.5 |
| grad3-enr4 | 20.8 | 22.4 | -1.3 | -3.4 |
| grad3-enr2 | 21.6 | 24.1 | -1.4 | -3.9 |

`grad2-enr4` is the chosen config: 1 dB of single-talk margin over the 20 dB gate while
keeping the talker within 1.4 dB (bass music) and 3.5 dB (vocal music).

Numbers are deterministic within one process but vary by up to about 2 dB between
process runs on the bass single-talk case, so treat single-talk figures as ±1 dB.
