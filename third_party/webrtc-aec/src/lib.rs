//! Minimal C ABI shim over WebRTC's AudioProcessing (AEC3 full band).
//! Four functions only, so the harness never depends on Rust types.

use std::os::raw::{c_int, c_void};
use webrtc_audio_processing::{Config, Processor};
use webrtc_audio_processing_config::EchoCanceller;

pub struct Handle {
    ap: Processor,
    samples: usize,
}

#[no_mangle]
pub extern "C" fn jbaec_create(sample_rate: c_int, frame_size: c_int) -> *mut c_void {
    if sample_rate <= 0 || frame_size <= 0 {
        return std::ptr::null_mut();
    }
    // AEC3 full band only exists for 10 ms frames.
    if frame_size != sample_rate / 100 {
        return std::ptr::null_mut();
    }
    let ap = match Processor::new(sample_rate as u32) {
        Ok(p) => p,
        Err(_) => return std::ptr::null_mut(),
    };
    ap.set_config(Config {
        echo_canceller: Some(EchoCanceller::default()),
        ..Default::default()
    });
    let h = Box::new(Handle { ap, samples: frame_size as usize });
    Box::into_raw(h) as *mut c_void
}

#[no_mangle]
pub extern "C" fn jbaec_set_far(handle: *mut c_void, far: *const f32) {
    if handle.is_null() || far.is_null() {
        return;
    }
    let h = unsafe { &mut *(handle as *mut Handle) };
    let buf = unsafe { std::slice::from_raw_parts(far, h.samples) }.to_vec();
    let _ = h.ap.process_render_frame([buf]);
}

#[no_mangle]
pub extern "C" fn jbaec_process(handle: *mut c_void, near_inout: *mut f32) {
    if handle.is_null() || near_inout.is_null() {
        return;
    }
    let h = unsafe { &mut *(handle as *mut Handle) };
    let buf = unsafe { std::slice::from_raw_parts_mut(near_inout, h.samples) };
    let _ = h.ap.process_capture_frame([buf]);
}

#[no_mangle]
pub extern "C" fn jbaec_destroy(handle: *mut c_void) {
    if handle.is_null() {
        return;
    }
    unsafe { drop(Box::from_raw(handle as *mut Handle)) };
}
