//! Minimal C ABI shim over WebRTC's AudioProcessing (AEC3 full band).
//! Five functions: the four original ones plus a config-taking create.

use std::ffi::CStr;
use std::os::raw::{c_char, c_int, c_void};
use webrtc_audio_processing::{Config, Processor};
use webrtc_audio_processing_config::EchoCanceller;

pub struct Handle {
    ap: Processor,
    samples: usize,
}

#[cfg(feature = "experimental-aec3-config")]
use webrtc_audio_processing::experimental::EchoCanceller3Config;

/// Applies one `key=value` pair from the config string. Returns false for unknown keys.
#[cfg(feature = "experimental-aec3-config")]
fn apply(cfg: &mut EchoCanceller3Config, key: &str, v: f32) -> bool {
    let b = v != 0.0;
    match key {
        // Transparent / suppress masking thresholds. Lower enr_transparent means the
        // suppressor goes transparent at a lower echo-to-nearend ratio.
        "suppressor.normal_tuning.mask_lf.enr_transparent" => cfg.suppressor.normal_tuning.mask_lf.enr_transparent = v,
        "suppressor.normal_tuning.mask_lf.enr_suppress" => cfg.suppressor.normal_tuning.mask_lf.enr_suppress = v,
        "suppressor.normal_tuning.mask_lf.emr_transparent" => cfg.suppressor.normal_tuning.mask_lf.emr_transparent = v,
        "suppressor.normal_tuning.mask_hf.enr_transparent" => cfg.suppressor.normal_tuning.mask_hf.enr_transparent = v,
        "suppressor.normal_tuning.mask_hf.enr_suppress" => cfg.suppressor.normal_tuning.mask_hf.enr_suppress = v,
        "suppressor.normal_tuning.mask_hf.emr_transparent" => cfg.suppressor.normal_tuning.mask_hf.emr_transparent = v,
        "suppressor.nearend_tuning.mask_lf.enr_transparent" => cfg.suppressor.nearend_tuning.mask_lf.enr_transparent = v,
        "suppressor.nearend_tuning.mask_lf.enr_suppress" => cfg.suppressor.nearend_tuning.mask_lf.enr_suppress = v,
        "suppressor.nearend_tuning.mask_lf.emr_transparent" => cfg.suppressor.nearend_tuning.mask_lf.emr_transparent = v,
        "suppressor.nearend_tuning.mask_hf.enr_transparent" => cfg.suppressor.nearend_tuning.mask_hf.enr_transparent = v,
        "suppressor.nearend_tuning.mask_hf.enr_suppress" => cfg.suppressor.nearend_tuning.mask_hf.enr_suppress = v,
        "suppressor.nearend_tuning.mask_hf.emr_transparent" => cfg.suppressor.nearend_tuning.mask_hf.emr_transparent = v,
        "suppressor.normal_tuning.max_inc_factor" => cfg.suppressor.normal_tuning.max_inc_factor = v,
        "suppressor.normal_tuning.max_dec_factor_lf" => cfg.suppressor.normal_tuning.max_dec_factor_lf = v,
        "suppressor.nearend_tuning.max_inc_factor" => cfg.suppressor.nearend_tuning.max_inc_factor = v,
        "suppressor.nearend_tuning.max_dec_factor_lf" => cfg.suppressor.nearend_tuning.max_dec_factor_lf = v,
        // Dominant nearend detector: the switch that selects nearend_tuning.
        "suppressor.dominant_nearend_detection.enr_threshold" => cfg.suppressor.dominant_nearend_detection.enr_threshold = v,
        "suppressor.dominant_nearend_detection.enr_exit_threshold" => cfg.suppressor.dominant_nearend_detection.enr_exit_threshold = v,
        "suppressor.dominant_nearend_detection.snr_threshold" => cfg.suppressor.dominant_nearend_detection.snr_threshold = v,
        "suppressor.dominant_nearend_detection.hold_duration" => cfg.suppressor.dominant_nearend_detection.hold_duration = v as i32,
        "suppressor.dominant_nearend_detection.trigger_threshold" => cfg.suppressor.dominant_nearend_detection.trigger_threshold = v as i32,
        "suppressor.dominant_nearend_detection.use_during_initial_phase" => cfg.suppressor.dominant_nearend_detection.use_during_initial_phase = b,
        "suppressor.dominant_nearend_detection.use_unbounded_echo_spectrum" => cfg.suppressor.dominant_nearend_detection.use_unbounded_echo_spectrum = b,
        "suppressor.use_subband_nearend_detection" => cfg.suppressor.use_subband_nearend_detection = b,
        // High band handling.
        "suppressor.high_bands_suppression.enr_threshold" => cfg.suppressor.high_bands_suppression.enr_threshold = v,
        "suppressor.high_bands_suppression.max_gain_during_echo" => cfg.suppressor.high_bands_suppression.max_gain_during_echo = v,
        "suppressor.high_bands_suppression.anti_howling_activation_threshold" => cfg.suppressor.high_bands_suppression.anti_howling_activation_threshold = v,
        "suppressor.high_bands_suppression.anti_howling_gain" => cfg.suppressor.high_bands_suppression.anti_howling_gain = v,
        "suppressor.conservative_hf_suppression" => cfg.suppressor.conservative_hf_suppression = b,
        "suppressor.nearend_average_blocks" => cfg.suppressor.nearend_average_blocks = v as usize,
        "suppressor.floor_first_increase" => cfg.suppressor.floor_first_increase = v,
        "suppressor.last_lf_band" => cfg.suppressor.last_lf_band = v as i32,
        "suppressor.first_hf_band" => cfg.suppressor.first_hf_band = v as i32,
        "suppressor.last_lf_smoothing_band" => cfg.suppressor.last_lf_smoothing_band = v as i32,
        "suppressor.last_permanent_lf_smoothing_band" => cfg.suppressor.last_permanent_lf_smoothing_band = v as i32,
        // Echo-path strength / near-end length.
        "ep_strength.default_gain" => cfg.ep_strength.default_gain = v,
        "ep_strength.default_len" => cfg.ep_strength.default_len = v,
        "ep_strength.nearend_len" => cfg.ep_strength.nearend_len = v,
        "ep_strength.echo_can_saturate" => cfg.ep_strength.echo_can_saturate = b,
        "ep_strength.bounded_erl" => cfg.ep_strength.bounded_erl = b,
        "ep_strength.erle_onset_compensation_in_dominant_nearend" => cfg.ep_strength.erle_onset_compensation_in_dominant_nearend = b,
        "ep_strength.use_conservative_tail_frequency_response" => cfg.ep_strength.use_conservative_tail_frequency_response = b,
        // Linear filter.
        "filter.use_linear_filter" => cfg.filter.use_linear_filter = b,
        "filter.export_linear_aec_output" => cfg.filter.export_linear_aec_output = b,
        "filter.high_pass_filter_echo_reference" => cfg.filter.high_pass_filter_echo_reference = b,
        "filter.conservative_initial_phase" => cfg.filter.conservative_initial_phase = b,
        "filter.enable_coarse_filter_output_usage" => cfg.filter.enable_coarse_filter_output_usage = b,
        // Delay estimation.
        "delay.detect_pre_echo" => cfg.delay.detect_pre_echo = b,
        "delay.use_external_delay_estimator" => cfg.delay.use_external_delay_estimator = b,
        // ERLE clamp of the residual echo estimate.
        "erle.min" => cfg.erle.min = v,
        "erle.max_l" => cfg.erle.max_l = v,
        "erle.max_h" => cfg.erle.max_h = v,
        "erle.onset_detection" => cfg.erle.onset_detection = b,
        _ => return false,
    }
    true
}

#[no_mangle]
pub extern "C" fn jbaec_create(sample_rate: c_int, frame_size: c_int) -> *mut c_void {
    jbaec_create_ex(sample_rate, frame_size, std::ptr::null())
}

/// Like jbaec_create, but takes "key=value;key=value" AEC3 config overrides.
/// Unknown keys are reported on stderr and ignored. A NULL/empty string keeps the
/// stock AEC3 defaults.
#[no_mangle]
pub extern "C" fn jbaec_create_ex(
    sample_rate: c_int,
    frame_size: c_int,
    options: *const c_char,
) -> *mut c_void {
    if sample_rate <= 0 || frame_size <= 0 {
        return std::ptr::null_mut();
    }
    // AEC3 full band only exists for 10 ms frames.
    if frame_size != sample_rate / 100 {
        return std::ptr::null_mut();
    }
    let rate = sample_rate as u32;

    #[cfg(feature = "experimental-aec3-config")]
    {
        let opts = if options.is_null() {
            ""
        } else {
            unsafe { CStr::from_ptr(options) }.to_str().unwrap_or("")
        };
        let ap;
        if opts.trim().is_empty() {
            ap = match Processor::new(rate) {
                Ok(p) => p,
                Err(_) => return std::ptr::null_mut(),
            };
        } else {
            use webrtc_audio_processing_config::{HighPassFilter, NoiseSuppression, NoiseSuppressionLevel};
            let mut aec3 = EchoCanceller3Config::default();
            let mut hpf: Option<HighPassFilter> = None;
            let mut ns: Option<NoiseSuppression> = None;
            for pair in opts.split(';') {
                let pair = pair.trim();
                if pair.is_empty() {
                    continue;
                }
                let mut kv = pair.splitn(2, '=');
                let key = kv.next().unwrap_or("").trim();
                let val = kv.next().unwrap_or("").trim();
                match val.parse::<f32>() {
                    Ok(v) => {
                        let b = v != 0.0;
                        // General APM config (not part of EchoCanceller3Config).
                        match key {
                            "general.high_pass_filter.enabled" => {
                                hpf = if b { Some(HighPassFilter::default()) } else { None };
                            }
                            "general.high_pass_filter.apply_in_full_band" => {
                                if let Some(h) = hpf.as_mut() { h.apply_in_full_band = b; }
                            }
                            "general.noise_suppression.level" => {
                                ns = match v as i32 {
                                    0 => None,
                                    1 => Some(NoiseSuppression { level: NoiseSuppressionLevel::Low, analyze_linear_aec_output: false }),
                                    2 => Some(NoiseSuppression { level: NoiseSuppressionLevel::Moderate, analyze_linear_aec_output: false }),
                                    3 => Some(NoiseSuppression { level: NoiseSuppressionLevel::High, analyze_linear_aec_output: false }),
                                    _ => Some(NoiseSuppression { level: NoiseSuppressionLevel::VeryHigh, analyze_linear_aec_output: false }),
                                };
                            }
                            _ => {
                                if !apply(&mut aec3, key, v) {
                                    eprintln!("jbaec: unknown config key '{key}'");
                                }
                            }
                        }
                    }
                    Err(_) => eprintln!("jbaec: bad value '{val}' for '{key}'"),
                }
            }
            if !aec3.validate() {
                eprintln!("jbaec: AEC3 config was clamped by validation");
            }
            ap = match Processor::with_aec3_config(rate, aec3) {
                Ok(p) => p,
                Err(e) => {
                    eprintln!("jbaec: with_aec3_config failed: {e:?}");
                    return std::ptr::null_mut();
                }
            };
            ap.set_config(Config {
                echo_canceller: Some(EchoCanceller::default()),
                high_pass_filter: hpf,
                noise_suppression: ns,
                ..Default::default()
            });
            let h = Box::new(Handle { ap, samples: frame_size as usize });
            return Box::into_raw(h) as *mut c_void;
        }
        ap.set_config(Config {
            echo_canceller: Some(EchoCanceller::default()),
            ..Default::default()
        });
        let h = Box::new(Handle { ap, samples: frame_size as usize });
        return Box::into_raw(h) as *mut c_void;
    }

    #[cfg(not(feature = "experimental-aec3-config"))]
    {
        let _ = options;
        let ap = match Processor::new(rate) {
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
