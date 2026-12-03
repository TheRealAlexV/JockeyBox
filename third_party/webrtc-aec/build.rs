fn main() {
    // WebRTC's rtc_base/system_time.cc uses timeGetTime() on Windows. The plain
    // rustc-link-lib lands before the static webrtc rlib in the link line, so it is
    // also pushed as a trailing link arg where GNU ld will actually resolve it.
    println!("cargo:rustc-link-lib=winmm");
    println!("cargo:rustc-link-arg=-lwinmm");
    // Statically absorb the mingw C++ runtime so jbaec.dll has no libstdc++-6.dll
    // dependency. These args land after the webrtc rlib, which is where static
    // archive resolution has to happen.
    println!("cargo:rustc-link-arg=-Wl,-Bstatic");
    println!("cargo:rustc-link-arg=-lstdc++");
    println!("cargo:rustc-link-arg=-lwinpthread");
    println!("cargo:rustc-link-arg=-lmsvcrt");
    println!("cargo:rustc-link-arg=-lmingwex");
    println!("cargo:rustc-link-arg=-lmingw32");
    println!("cargo:rustc-link-arg=-Wl,-Bdynamic");
}
