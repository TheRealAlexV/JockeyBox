# WebRTC AEC3 gate experiment (Windows x64)

Go/no-go probe for echo cancellation in JockeyBox. Nothing here is referenced by
the app; `src/` and the solution are untouched.

## Result

- Build + load on Windows x64 from WSL: **works**.
- Single-talk ERLE: **21.53 dB at 60 ms** (flat 21.5 dB from 20 to 120 ms).
- Lone talker, no far end: **-0.01 dB** (untouched).
- Double-talk ERLE at 60 ms: **9.10 dB** with stock AEC3, **3.13 dB** with the
  tuned config below. The stock behaviour attenuates the local talker by about
  6 dB; tuned, it does not.

## Tuning (config only)

`jbaec_create_ex(sample_rate, frame_size, "key=value;...")` takes AEC3 overrides;
`jbaec_create` is unchanged and keeps stock defaults. Unknown keys print a warning
on stderr. The full key list is the `match` in `src/lib.rs`, which mirrors the
fields of `webrtc::EchoCanceller3Config`, plus three general-APM keys:

```
general.high_pass_filter.enabled
general.high_pass_filter.apply_in_full_band
general.noise_suppression.level        (0 off, 1 low, 2 moderate, 3 high, 4 very high)
```

Notes on the requested knobs:

- **Transparent mode does not exist** in this WebRTC version. `Suppressor::
  transparent_mode` was removed upstream; transparency is now expressed by the
  `normal_tuning` / `nearend_tuning` masking thresholds, which are exposed.
- **Near-end detection** is `suppressor.dominant_nearend_detection`: the switch
  that selects `nearend_tuning`. This is the knob that fixes double-talk.
- **High-pass filter** is reachable (`general.high_pass_filter.*`) but Full AEC3
  hard-codes `enforce_high_pass_filtering = true`, so disabling it changes
  nothing (measured).
- **Noise suppression** is reachable; it is off by default and turning it up
  makes the double-talk case worse, not better.
- **Transient suppression** has no knob in `EchoCanceller3Config`.
- **Pre-echo estimation** is `delay.detect_pre_echo`; disabling it changes
  nothing in these tests (measured).

### Why the stock config ducks the talker

With equal-level echo and talker, echo-to-nearend ratio is about 1. The dominant
nearend detector only enters the transparent `nearend_tuning` when
`echo < enr_threshold * nearend` with `enr_threshold = 0.25`, so at equal levels it
never fires and `normal_tuning` (lf transparent 0.3, suppress 0.4) suppresses the
mixture. Raising `enr_threshold` lets it fire; raising the `nearend_tuning` masks
makes the nearend state fully transparent.

### Recommended config (real content)

The fully transparent version below passes on synthetic signals but over-triggers on
real music: single-talk ERLE drops from 26 dB (stock) to 20.3/19.8 dB and the bass
piece falls under the 20 dB gate. The shipped recommendation keeps a small suppressor
floor during the near-end state, which costs 0.1 dB of speech preservation and buys
2 dB of echo suppression:

```
suppressor.dominant_nearend_detection.enr_threshold=4
suppressor.dominant_nearend_detection.snr_threshold=10
suppressor.nearend_tuning.mask_lf.enr_transparent=2.0
suppressor.nearend_tuning.mask_lf.enr_suppress=2.2
suppressor.nearend_tuning.mask_hf.enr_transparent=1.0
suppressor.nearend_tuning.mask_hf.enr_suppress=1.2
```

Real content (30 s excerpts, 40 ms echo at 0.5 gain, real libriVox speech): single-talk
21.4 dB bass / 23.5 dB vocal, double-talk talker at -1.4 dB (bass) and -3.5 dB (vocal),
lone talker +0.04 dB. Stock AEC3 is -1.9 dB and -6.1 dB on the same talker. See
`../../scripts/aec-gate/README.md` for the full table and the audition WAVs.

The APM output lags the input by 430 samples (8.96 ms); a product integration must
account for that.

## What was built

`jbaec.dll`: `tonarino/webrtc-audio-processing` 2.1.0 (bundled WebRTC APM with
AEC3), compiled as a Rust `cdylib` for `x86_64-pc-windows-gnu`, with four exported
C functions plus a config-taking create:

```c
void* jbaec_create(int sample_rate, int frame_size);
void* jbaec_create_ex(int sample_rate, int frame_size, const char* options);
void  jbaec_set_far(void* h, const float* far);
void  jbaec_process(void* h, float* near_inout);
void  jbaec_destroy(void* h);
```

Frame contract: 10 ms frames only (480 samples at 48 kHz), mono, planar, f32.

## Toolchain

Installed for this experiment on Ubuntu 24.04 (WSL):

```
sudo apt-get install -y mingw-w64 meson ninja-build libclang-dev
curl -fsSL https://sh.rustup.rs | sh -s -- -y --profile minimal
rustup target add x86_64-pc-windows-gnu
```

Versions: rustc/cargo 1.100.1, mingw-w64 GCC 13, meson 1.3.2, ninja 1.11.1,
libclang 18.

## Build

```sh
cd third_party/webrtc-aec
export PATH=$PWD/tools:$HOME/.cargo/bin:$PATH
export LIBCLANG_PATH=/usr/lib/llvm-18/lib
export BINDGEN_EXTRA_CLANG_ARGS="-isystem/usr/lib/gcc/x86_64-w64-mingw32/13-win32/include"
cargo build --release --target x86_64-pc-windows-gnu
```

- `tools/meson` wraps `meson setup` to inject `cross-windows-gnu.ini`, because the
  sys crate calls meson without a cross file.
- `LIBCLANG_PATH` is needed for bindgen.
- `BINDGEN_EXTRA_CLANG_ARGS` adds GCC's mingw include dir, otherwise bindgen fails
  on `mm_malloc.h`.

## Patches to the sys crate (vendored, `vendor/`)

Both are required for a Windows GNU target and are applied through
`[patch.crates-io]` in `Cargo.toml`:

1. **Skip COFF symbol prefixing.** `prefix_library_symbols()` renames `v2_*`
   symbols in the static archive with objcopy, but leaves the `.drectve` export
   directives pointing at the old names, so ld fails with
   `cannot export _ZN...: symbol not found`.
2. **Drop `-DWEBRTC_ENABLE_SYMBOL_EXPORT` / `-DWEBRTC_LIBRARY_IMPL`** from the
   vendored `meson.build` `common_cflags`. On Windows those turn `RTC_EXPORT` into
   `__declspec(dllexport)` in every object even for a static library, which puts
   thousands of `-export:` directives into `.drectve` and breaks the final link.

`build.rs` additionally links `winmm` (WebRTC uses `timeGetTime`) as a trailing
link arg, because the plain `rustc-link-lib` lands before the static archive.

## Runtime dependencies

`jbaec.dll` imports `libstdc++-6.dll` (and that needs `libgcc_s_seh-1.dll`,
`libwinpthread-1.dll`). All three are copied into `out/`, stripped. Shipping the
DLL means shipping those too, or building with a static libstdc++ (not done here).

## Harness

`../../scripts/aec-gate/` is a net8.0 console app that P/Invokes the DLL, generates
the signals, and prints the table. It has no reference to JockeyBox projects.

Signals: 10 s of 300-3000 Hz noise with a 4 Hz syllabic envelope at -20 dBFS; echo
= 0.5 x far delayed by 20/40/60/80/120 ms; -60 dBFS independent noise floor;
double-talk adds an independent 3.2 Hz-envelope talker at echo level; the lone
talker case has silence at the far end and reports output level change instead of
ERLE. 2 s discarded for convergence.

The harness runs every entry in its `Configs` table and prints one row per config:
single-talk ERLE at 20/60/120 ms, double-talk at 60 ms, and the lone-talker level
change in dB.

Cold load measured 582 ms on the first run right after copying the DLL (cold file
cache) and 2.4 to 7.7 ms on warm runs.

```sh
# on Windows
dotnet build aec-gate.csproj -c Release
copy jbaec.dll bin\Release\net8.0\
bin\Release\net8.0\aec-gate.exe
```

`results.txt` holds the verbatim output of the run that decided the gate.
