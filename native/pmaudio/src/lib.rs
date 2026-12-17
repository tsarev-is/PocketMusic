mod comparison;
mod mel;
mod transition;
mod whole;

pub const PM_RESULT_V3: u32 = 3;

use ebur128::{EbuR128, Mode};
use rustfft::{num_complex::Complex32, Fft, FftPlanner};
use rusty_chromaprint::{Configuration, FingerprintCompressor, Fingerprinter};
use std::{
    panic::{catch_unwind, AssertUnwindSafe},
    ptr, slice,
    sync::Arc,
};
const N: usize = 4096;

struct Spectrum {
    channels: usize,
    rate: u32,
    at: usize,
    fft: Arc<dyn Fft<f32>>,
    buf: Vec<Vec<Complex32>>,
    scratch: Vec<Complex32>,
    window: Vec<f32>,
    power: Vec<f64>,
    local: Option<Vec<f64>>,
    bands: Vec<comparison::Band>,
    blocks: usize,
}
impl Spectrum {
    fn new(rate: u32, channels: usize, compare: bool) -> Self {
        let fft = FftPlanner::new().plan_fft_forward(N);
        Self {
            channels,
            rate,
            at: 0,
            scratch: vec![Complex32::default(); fft.get_inplace_scratch_len()],
            fft,
            buf: vec![vec![Complex32::default(); N]; channels],
            window: (0..N)
                .map(|i| 0.5 - 0.5 * (std::f32::consts::TAU * i as f32 / N as f32).cos())
                .collect(),
            power: vec![0.; N / 2 + 1],
            local: compare.then(|| vec![0.; N / 2 + 1]),
            bands: Vec::new(),
            blocks: 0,
        }
    }
    fn feed(&mut self, pcm: &[f32]) {
        for frame in pcm.chunks_exact(self.channels) {
            for (b, &s) in self.buf.iter_mut().zip(frame) {
                b[self.at] = Complex32::new(s * self.window[self.at], 0.);
            }
            self.at += 1;
            if self.at == N {
                for b in &mut self.buf {
                    self.fft.process_with_scratch(b, &mut self.scratch);
                    for (i, v) in b.iter().take(N / 2 + 1).enumerate() {
                        let power = v.norm_sqr() as f64;
                        self.power[i] += power;
                        if let Some(local) = &mut self.local {
                            local[i] += power;
                        }
                    }
                }
                self.at = 0;
                self.blocks += 1;
                if self.blocks % self.band_blocks() == 0 {
                    self.finish_band();
                }
            }
        }
    }
    fn band_blocks(&self) -> usize {
        (3 * self.rate as usize / N).max(1)
    }
    fn finish_band(&mut self) {
        if let Some(power) = &mut self.local {
            self.bands.push(comparison::Band::measure(
                power,
                self.rate as f64 / N as f64,
            ));
            power.fill(0.);
        }
    }
    fn limit(&self) -> f64 {
        let hz = self.rate as f64 / N as f64;
        let peak = self.power
            [(1000. / hz).ceil() as usize..=((5000. / hz).floor() as usize).min(N / 2)]
            .iter()
            .copied()
            .fold(0., f64::max);
        if peak == 0. {
            return f64::NAN;
        }
        self.power.iter().rposition(|v| *v >= peak * 1e-6).unwrap() as f64 * hz
    }
}
pub struct Analyzer {
    transition: transition::Transition,
    transition_only: bool,
    frames: usize,
    histogram: [u32; 1000],
    compressed: Vec<u8>,
    meter: EbuR128,
    fp: Fingerprinter,
    spectrum: Spectrum,
    left: usize,
    scratch: Vec<i16>,
    done: bool,
    timeline: Option<comparison::Timeline>,
    wave: Option<whole::Wave>,
    /// The frames a comparison may take, for a handle opened for one.
    budget: Option<usize>,
    exceeded: bool,
}
impl Analyzer {
    /// Gives up the comparison and its memory; the measurements of the file go on.
    fn exceed(&mut self) {
        self.exceeded = true;
        self.timeline = None;
        self.wave = None;
        self.left = 0;
        self.fp = Fingerprinter::new(&Configuration::preset_test2());
        self.spectrum.local = None;
        self.spectrum.bands = Vec::new();
    }
}
#[repr(C)]
pub struct Output {
    pub version: u32,
    pub lufs: f64,
    pub peak: f64,
    pub band_hz: f64,
    pub fingerprint: *const u8,
    pub length: usize,
    pub histogram: *const u32,
    pub key: i32,
    pub mode: i32,
    pub key_confidence: f64,
    pub audible_start_ms: i64,
    pub audible_end_ms: i64,
    pub outro_start_ms: i64,
}
#[no_mangle]
pub extern "C" fn pm_analyzer_new(rate: u32, channels: u32) -> *mut Analyzer {
    new_analyzer(rate, channels, None, false)
}

#[no_mangle]
pub extern "C" fn pm_transition_new(rate: u32, channels: u32) -> *mut Analyzer {
    new_analyzer(rate, channels, None, true)
}

/// Opens a handle for a comparison; `whole` also keeps what the comparison of the whole track needs.
#[no_mangle]
pub extern "C" fn pm_comparison_new(rate: u32, channels: u32, whole: i32) -> *mut Analyzer {
    new_analyzer(rate, channels, Some(whole != 0), false)
}

fn new_analyzer(rate: u32, channels: u32, comparison: Option<bool>, transition_only: bool) -> *mut Analyzer {
    catch_unwind(|| {
        let compare = comparison.is_some();
        let whole = comparison == Some(true);
        if !(8000..=384000).contains(&rate) || !(1..=8).contains(&channels) {
            return ptr::null_mut();
        }
        let mut fp = Fingerprinter::new(&Configuration::preset_test2());
        if fp.start(rate, channels).is_err() {
            return ptr::null_mut();
        }
        let meter =
            EbuR128::new(channels, rate, Mode::I | Mode::HISTOGRAM | Mode::TRUE_PEAK).unwrap();
        Box::into_raw(Box::new(Analyzer {
            transition: transition::Transition::new(rate, channels as usize),
            transition_only,
            frames: 0,
            histogram: [0; 1000],
            compressed: Vec::new(),
            meter,
            fp,
            spectrum: Spectrum::new(rate, channels as usize, compare),
            left: if compare {
                usize::MAX
            } else {
                120 * rate as usize * channels as usize
            },
            timeline: compare.then(|| comparison::Timeline::new(rate, channels as usize)),
            wave: whole.then(|| whole::Wave::new(rate, channels as usize)),
            budget: compare.then(|| comparison::budget_seconds(whole) * rate as usize),
            exceeded: false,
            scratch: Vec::new(),
            done: false,
        }))
    })
    .unwrap_or(ptr::null_mut())
}
/// Returns 1 once the stream no longer fits the budget of a comparison (it is measured further, but cannot be compared), 0 otherwise,
/// and a negative code on an error.
#[no_mangle]
pub unsafe extern "C" fn pm_feed(h: *mut Analyzer, pcm: *const f32, frames: usize) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        let Some(a) = h.as_mut() else { return -1 };
        if a.done || pcm.is_null() || frames > 1 << 20 {
            return -1;
        }
        let x = slice::from_raw_parts(pcm, frames * a.spectrum.channels);
        a.transition.feed(x);
        if a.transition_only {
            return 0;
        }
        // Export the same absolute-gated 400 ms windows used by the meter. Splitting
        // at its 100 ms hop keeps block boundaries independent of codec buffer sizes.
        let hop = (a.spectrum.rate as usize + 5) / 10;
        let mut remaining = x;
        while !remaining.is_empty() {
            let count = usize::min(hop - a.frames % hop, remaining.len() / a.spectrum.channels);
            let (block, rest) = remaining.split_at(count * a.spectrum.channels);
            if a.meter.add_frames_f32(block).is_err() {
                return -2;
            }
            a.frames += count;
            if a.frames >= 4 * hop && a.frames % hop == 0 {
                let loudness = a.meter.loudness_momentary().unwrap();
                if loudness >= -70. {
                    let bin = (((loudness + 70.) * 10.).floor() as usize).min(999);
                    a.histogram[bin] += 1;
                }
            }
            remaining = rest;
        }
        a.spectrum.feed(x);
        if let Some(budget) = a.budget.filter(|_| !a.exceeded) {
            // Checked before anything grows. An allocation that fails ends the comparison the same way instead of the process.
            let fits = a.frames <= budget
                && a.timeline.as_mut().is_none_or(|timeline| timeline.feed(x))
                && a.wave.as_mut().is_none_or(|wave| wave.feed(x));
            if !fits {
                a.exceed();
            }
        }
        let n = a.left.min(x.len());
        if n > 0 {
            a.scratch.clear();
            a.scratch
                .extend(x[..n].iter().map(|s| (s * 32768.).round() as i16));
            a.fp.consume(&a.scratch);
            a.left -= n;
        }
        i32::from(a.exceeded)
    }))
    .unwrap_or(-99)
}
#[no_mangle]
pub unsafe extern "C" fn pm_finish(h: *mut Analyzer, out: *mut Output) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        let (Some(a), Some(out)) = (h.as_mut(), out.as_mut()) else {
            return -1;
        };
        if a.done {
            return -1;
        }
        a.done = true;
        a.fp.finish();
        if a.wave.as_mut().is_some_and(|wave| !wave.finish()) {
            a.exceed();
        }
        if a.spectrum.blocks % a.spectrum.band_blocks() != 0 {
            a.spectrum.finish_band();
        }
        let fp = a.fp.fingerprint();
        let peak = (0..a.spectrum.channels)
            .map(|c| a.meter.true_peak(c as u32).unwrap())
            .fold(0., f64::max);
        let lufs = a.meter.loudness_global().unwrap();
        // Short TEST2 streams can emit a few startup words; five seconds is our minimum for recognition.
        if a.budget.is_none()
            && lufs.is_finite()
            && a.frames >= 5 * a.spectrum.rate as usize
            && !fp.is_empty()
        {
            a.compressed = FingerprintCompressor::from(&Configuration::preset_test2()).compress(fp);
        }
        let transition = a.transition.finish();
        *out = Output {
            version: PM_RESULT_V3,
            key: transition.key,
            mode: transition.mode,
            key_confidence: transition.confidence,
            audible_start_ms: transition.start,
            audible_end_ms: transition.end,
            outro_start_ms: transition.outro,
            lufs,
            peak,
            band_hz: a.spectrum.limit(),
            fingerprint: a.compressed.as_ptr(),
            length: a.compressed.len(),
            histogram: a.histogram.as_ptr(),
        };
        0
    }))
    .unwrap_or(-99)
}
#[no_mangle]
pub unsafe extern "C" fn pm_free(h: *mut Analyzer) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if !h.is_null() {
            drop(Box::from_raw(h));
        }
        0
    }))
    .unwrap_or(-99)
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn invalid() {
        unsafe {
            assert!(pm_analyzer_new(0, 0).is_null());
            assert_ne!(pm_feed(ptr::null_mut(), ptr::null(), 1), 0);
            assert_eq!(pm_free(ptr::null_mut()), 0);
        }
    }
    #[test]
    fn streamed_tone() {
        unsafe {
            let a = pm_analyzer_new(48000, 1);
            assert!(!a.is_null());
            let x: Vec<_> = (0..480000)
                .map(|i| 0.5 * (i as f32 * std::f32::consts::TAU / 48.).sin())
                .collect();
            for part in x.chunks(127) {
                assert_eq!(pm_feed(a, part.as_ptr(), part.len()), 0);
            }
            let mut out = std::mem::MaybeUninit::zeroed();
            assert_eq!(pm_finish(a, out.as_mut_ptr()), 0);
            let r: Output = out.assume_init();
            assert!(
                (r.lufs + 9.0).abs() < 0.2
                    && (20. * r.peak.log10() + 6.02).abs() < 0.2
                    && r.length > 0
            );
            assert_ne!(pm_finish(a, &mut { r }), 0);
            assert_eq!(pm_free(a), 0);
        }
    }
}
