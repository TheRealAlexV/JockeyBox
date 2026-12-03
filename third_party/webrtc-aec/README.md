# WebRTC AEC3 gate experiment (Windows x64)

Go/no-go probe for echo cancellation in JockeyBox. Nothing here is referenced by
the app; `src/` and the solution are untouched.

## Result

- Build + load on Windows x64 from WSL: **works**, 1m54s clean build, 1.5 MB DLL.
- Single-talk ERLE: **21.53 dB at 60 ms** (flat 21.5 dB from 20 to 120 ms).
- Double-talk ERLE at 60 ms: **9.10 dB** against a gate of ≤ 6 dB.

The DSP cancels echo well but also attenuates the local talker by about 6 dB while
the far end is active, which is what the double-talk ceiling was there to catch.

## What was built

`jbaec.dll`: `tonarino/webrtc-audio-processing` 2.1.0 (bundled WebRTC APM with
AEC3), compiled as a Rust `cdylib` for `x86_64-pc-windows-gnu`, with four exported
C functions:

```c
void* jbaec_create(int sample_rate, int frame_size);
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
double-talk adds an independent 3.2 Hz-envelope talker at echo level. 2 s discarded
for convergence, ERLE measured over the remaining 8 s.

```sh
# on Windows
dotnet build aec-gate.csproj -c Release
copy jbaec.dll bin\Release\net8.0\
bin\Release\net8.0\aec-gate.exe
```

`results.txt` holds the verbatim output of the run that decided the gate.
