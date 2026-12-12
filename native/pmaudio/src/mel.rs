//! Log-mel spectrograms for the models that describe how a track sounds.
//!
//! Written from the published parameters of the models, not from the source of Essentia (AGPL):
//! * `MUSICNN` is `librosa.feature.melspectrogram(sr=16000, n_fft=512, hop_length=256, n_mels=96)` followed by
//!   `log10(1 + 10000 x)`, the input of MusiCNN and Discogs-EffNet (the code of MusiCNN and librosa is under the ISC licence),
//!   with the symmetric Hann window and the linear resampler the model was trained with;
//! * `BEAT_THIS` is the `LogMelSpect` of Beat This! (MIT).
//!
//! The resampler is part of a recipe: the vector of a track leaves cosine 0.99 when only the resampler changes.
use rustfft::{num_complex::Complex32, Fft, FftPlanner};
use std::{
    f64::consts::PI,
    panic::{catch_unwind, AssertUnwindSafe},
    ptr, slice,
    sync::Arc,
};

const MUSICNN: u32 = 1;
const BEAT_THIS: u32 = 2;

struct Recipe {
    rate: u32,
    frame: usize,
    hop: usize,
    bands: usize,
    low: f64,
    high: f64,
    linear: bool,
    reflect: bool,
    /// Both ends of the Hann window are zero; otherwise it is periodic.
    symmetric: bool,
    power: bool,
    equal_area: bool,
    scale: f32,
    log: fn(f32) -> f32,
}

impl Recipe {
    fn of(id: u32) -> Option<Self> {
        match id {
            MUSICNN => Some(Self {
                rate: 16000,
                frame: 512,
                hop: 256,
                bands: 96,
                low: 0.,
                high: 8000.,
                linear: true,
                reflect: false,
                symmetric: true,
                power: true,
                equal_area: true,
                scale: 1.,
                log: |x| (1. + 10000. * x).log10(),
            }),
            BEAT_THIS => Some(Self {
                rate: 22050,
                frame: 1024,
                hop: 441,
                bands: 128,
                low: 30.,
                high: 11000.,
                linear: false,
                reflect: true,
                symmetric: false,
                power: false,
                equal_area: false,
                scale: 1. / 32.,
                log: |x| (1000. * x).ln_1p(),
            }),
            _ => None,
        }
    }
}

fn hz_to_mel(hz: f64) -> f64 {
    if hz < 1000. {
        hz * 3. / 200.
    } else {
        15. + (hz / 1000.).ln() * 27. / 6.4f64.ln()
    }
}

fn mel_to_hz(mel: f64) -> f64 {
    if mel < 15. {
        mel * 200. / 3.
    } else {
        1000. * ((mel - 15.) * 6.4f64.ln() / 27.).exp()
    }
}

/// Triangles between neighbouring points of the Slaney mel scale: the first bin and the weights of each band.
fn filters(recipe: &Recipe) -> Vec<(usize, Vec<f32>)> {
    let (low, high) = (hz_to_mel(recipe.low), hz_to_mel(recipe.high));
    let step = (high - low) / (recipe.bands + 1) as f64;
    let points: Vec<f64> = (0..recipe.bands + 2)
        .map(|i| mel_to_hz(low + step * i as f64))
        .collect();
    let bin = recipe.rate as f64 / recipe.frame as f64;
    points
        .windows(3)
        .map(|p| {
            let norm = if recipe.equal_area {
                2. / (p[2] - p[0])
            } else {
                1.
            };
            let weights: Vec<f64> = (0..=recipe.frame / 2)
                .map(|i| {
                    let hz = i as f64 * bin;
                    ((hz - p[0]) / (p[1] - p[0]))
                        .min((p[2] - hz) / (p[2] - p[1]))
                        .max(0.)
                        * norm
                })
                .collect();
            let Some(first) = weights.iter().position(|w| *w > 0.) else {
                return (0, Vec::new());
            };
            let last = weights.iter().rposition(|w| *w > 0.).unwrap();
            (
                first,
                weights[first..=last].iter().map(|w| *w as f32).collect(),
            )
        })
        .collect()
}

/// Changes the sample rate of a mono stream, independently of how the stream is cut into blocks.
pub(super) enum Resampler {
    Same,
    /// A line between two neighbouring samples, one sample late: the linear converter of libsamplerate, which the page of the
    /// embedding model asks for. It folds what is above the new Nyquist limit back, and the model was run with exactly that.
    /// The ratio of the rates is kept in single precision like there, so the samples are the same to the last bit of a long track.
    Linear {
        step: f64,
        next: u64,
        read: u64,
        last: f32,
    },
    /// A windowed sinc with a table of phases.
    Sinc {
        from: u64,
        to: u64,
        next: u64,
        /// The input position of `held[0]`; the stream starts with zeros.
        start: i64,
        half: i64,
        phases: Vec<Vec<f32>>,
        held: Vec<f32>,
    },
}

fn gcd(a: u64, b: u64) -> u64 {
    if b == 0 {
        a
    } else {
        gcd(b, a % b)
    }
}

impl Resampler {
    pub(super) fn new(from: u32, to: u32, linear: bool) -> Self {
        if from == to {
            return Self::Same;
        }
        if linear {
            return Self::Linear {
                step: 1. / (to as f32 / from as f32) as f64,
                next: 0,
                read: 0,
                last: 0.,
            };
        }
        let divisor = gcd(from as u64, to as u64);
        let (from, to) = (from as u64 / divisor, to as u64 / divisor);
        let cutoff = (to as f64 / from as f64).min(1.) * 0.95;
        let half = (16. / cutoff).ceil() as i64;
        let count = to.min(512);
        let phases = (0..count)
            .map(|phase| {
                let shift = phase as f64 / count as f64;
                let taps: Vec<f64> = (-half + 1..=half)
                    .map(|i| {
                        let x = i as f64 - shift;
                        let sinc = if x.abs() < 1e-9 {
                            cutoff
                        } else {
                            (PI * x * cutoff).sin() / (PI * x)
                        };
                        sinc * (0.5 + 0.5 * (PI * x / (half + 1) as f64).cos())
                    })
                    .collect();
                // Every phase passes a constant unchanged.
                let sum: f64 = taps.iter().sum();
                taps.iter().map(|t| (t / sum) as f32).collect()
            })
            .collect();
        Self::Sinc {
            from,
            to,
            next: 0,
            start: -(half - 1),
            half,
            phases,
            held: vec![0.; (half - 1) as usize],
        }
    }

    pub(super) fn feed(&mut self, input: &[f32], out: &mut Vec<f32>) {
        match self {
            Self::Same => out.extend_from_slice(input),
            Self::Linear {
                step,
                next,
                read,
                last,
            } => {
                for &sample in input {
                    if *read == 0 {
                        *last = sample;
                    }
                    loop {
                        let part = *next as f64 * *step - *read as f64;
                        if part >= 1. {
                            break;
                        }
                        let (from, to) = (*last as f64, sample as f64);
                        out.push((from + part * (to - from)) as f32);
                        *next += 1;
                    }
                    *last = sample;
                    *read += 1;
                }
            }
            Self::Sinc {
                from,
                to,
                next,
                start,
                half,
                phases,
                held,
            } => {
                held.extend_from_slice(input);
                loop {
                    let at = (*next / *to) as i64;
                    let first = (at - *half + 1 - *start) as usize;
                    let taps = 2 * *half as usize;
                    if first + taps > held.len() {
                        break;
                    }
                    let phase = (*next % *to) as usize * phases.len() / *to as usize;
                    out.push(
                        held[first..first + taps]
                            .iter()
                            .zip(&phases[phase])
                            .map(|(a, b)| a * b)
                            .sum(),
                    );
                    *next += *from;
                }
                let keep = ((*next / *to) as i64 - *half + 1 - *start) as usize;
                let drop = keep.min(held.len());
                held.drain(..drop);
                *start += drop as i64;
            }
        }
    }

    /// The last samples, which need the silence after the end.
    pub(super) fn finish(&mut self, out: &mut Vec<f32>) {
        if let Self::Sinc { half, .. } = self {
            let silence = vec![0.; *half as usize];
            self.feed(&silence, out);
        }
    }
}

pub struct Mel {
    recipe: Recipe,
    channels: usize,
    limit: usize,
    resampler: Resampler,
    mono: Vec<f32>,
    /// Resampled samples that the next frames still need; the first frame is centred on the first sample.
    samples: Vec<f32>,
    total: usize,
    padded: bool,
    frames: usize,
    out: Vec<f32>,
    fft: Arc<dyn Fft<f32>>,
    buffer: Vec<Complex32>,
    scratch: Vec<Complex32>,
    window: Vec<f32>,
    filters: Vec<(usize, Vec<f32>)>,
    spectrum: Vec<f32>,
    done: bool,
}

impl Mel {
    fn new(recipe: Recipe, rate: u32, channels: usize, limit: usize) -> Self {
        let n = recipe.frame;
        let fft = FftPlanner::new().plan_fft_forward(n);
        let turn = if recipe.symmetric { n - 1 } else { n };
        Self {
            resampler: Resampler::new(rate, recipe.rate, recipe.linear),
            channels,
            limit,
            mono: Vec::new(),
            samples: Vec::new(),
            total: 0,
            padded: false,
            frames: 0,
            out: Vec::new(),
            buffer: vec![Complex32::default(); n],
            scratch: vec![Complex32::default(); fft.get_inplace_scratch_len()],
            fft,
            window: (0..n)
                .map(|i| (0.5 - 0.5 * (2. * PI * i as f64 / turn as f64).cos()) as f32)
                .collect(),
            filters: filters(&recipe),
            spectrum: vec![0.; n / 2 + 1],
            recipe,
            done: false,
        }
    }

    fn full(&self) -> bool {
        self.frames >= self.limit
    }

    fn feed(&mut self, pcm: &[f32]) {
        if self.full() {
            return;
        }
        self.mono.clear();
        let share = 1. / self.channels as f32;
        self.mono.extend(
            pcm.chunks_exact(self.channels)
                .map(|f| f.iter().sum::<f32>() * share),
        );
        let before = self.samples.len();
        self.resampler.feed(&self.mono, &mut self.samples);
        self.total += self.samples.len() - before;
        self.advance();
    }

    /// Centres the first frame on the first sample. A reflection waits for the samples it repeats.
    fn pad_start(&mut self) -> bool {
        let half = self.recipe.frame / 2;
        if self.padded {
            return true;
        }
        if self.recipe.reflect && self.samples.len() <= half {
            return false;
        }
        let pad: Vec<f32> = if self.recipe.reflect {
            self.samples[1..=half].iter().rev().copied().collect()
        } else {
            vec![0.; half]
        };
        self.samples.splice(0..0, pad);
        self.padded = true;
        true
    }

    fn advance(&mut self) {
        if !self.pad_start() {
            return;
        }
        let mut at = 0;
        while at + self.recipe.frame <= self.samples.len() && !self.full() {
            self.measure(at);
            at += self.recipe.hop;
        }
        self.samples.drain(..at.min(self.samples.len()));
    }

    fn measure(&mut self, at: usize) {
        let n = self.recipe.frame;
        for ((b, s), w) in self
            .buffer
            .iter_mut()
            .zip(&self.samples[at..at + n])
            .zip(&self.window)
        {
            *b = Complex32::new(s * w, 0.);
        }
        self.fft
            .process_with_scratch(&mut self.buffer, &mut self.scratch);
        for (out, v) in self.spectrum.iter_mut().zip(&self.buffer) {
            let power = v.norm_sqr();
            *out = self.recipe.scale
                * if self.recipe.power {
                    power
                } else {
                    power.sqrt()
                };
        }
        for (first, weights) in &self.filters {
            let energy: f32 = weights
                .iter()
                .zip(&self.spectrum[*first..])
                .map(|(w, s)| w * s)
                .sum();
            self.out.push((self.recipe.log)(energy));
        }
        self.frames += 1;
    }

    fn finish(&mut self) {
        if !self.full() {
            let before = self.samples.len();
            self.resampler.finish(&mut self.samples);
            self.total += self.samples.len() - before;
            self.advance();
        }
        if self.full() || !self.padded || self.total == 0 {
            return;
        }
        let half = self.recipe.frame / 2;
        let length = self.samples.len();
        if self.recipe.reflect && length > half {
            let tail: Vec<f32> = self.samples[length - 1 - half..length - 1]
                .iter()
                .rev()
                .copied()
                .collect();
            self.samples.extend(tail);
        } else {
            self.samples.resize(length + half, 0.);
        }
        self.advance();
    }
}

#[repr(C)]
pub struct MelOutput {
    pub data: *const f32,
    pub frames: usize,
    pub bands: u32,
}

/// Starts a spectrogram of at most `limit` frames.
#[no_mangle]
pub extern "C" fn pm_mel_new(recipe: u32, rate: u32, channels: u32, limit: usize) -> *mut Mel {
    catch_unwind(|| {
        if !(8000..=384000).contains(&rate)
            || !(1..=8).contains(&channels)
            || !(1..=1 << 20).contains(&limit)
        {
            return ptr::null_mut();
        }
        match Recipe::of(recipe) {
            Some(recipe) => {
                Box::into_raw(Box::new(Mel::new(recipe, rate, channels as usize, limit)))
            }
            None => ptr::null_mut(),
        }
    })
    .unwrap_or(ptr::null_mut())
}

/// Adds interleaved samples. Returns 1 when the spectrogram has reached its limit, 0 when it takes more, a negative code on an error.
///
/// # Safety
/// `h` comes from `pm_mel_new` and `pcm` points to `frames` complete frames.
#[no_mangle]
pub unsafe extern "C" fn pm_mel_feed(h: *mut Mel, pcm: *const f32, frames: usize) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        let Some(mel) = h.as_mut() else { return -1 };
        if mel.done || pcm.is_null() || frames > 1 << 20 {
            return -1;
        }
        mel.feed(slice::from_raw_parts(pcm, frames * mel.channels));
        mel.full() as i32
    }))
    .unwrap_or(-99)
}

/// Completes the spectrogram. The data stays valid until `pm_mel_free`.
///
/// # Safety
/// `h` comes from `pm_mel_new` and `out` is writable.
#[no_mangle]
pub unsafe extern "C" fn pm_mel_finish(h: *mut Mel, out: *mut MelOutput) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        let (Some(mel), Some(out)) = (h.as_mut(), out.as_mut()) else {
            return -1;
        };
        if mel.done {
            return -1;
        }
        mel.done = true;
        mel.finish();
        *out = MelOutput {
            data: mel.out.as_ptr(),
            frames: mel.frames,
            bands: mel.recipe.bands as u32,
        };
        0
    }))
    .unwrap_or(-99)
}

/// # Safety
/// `h` comes from `pm_mel_new` and is not used afterwards.
#[no_mangle]
pub unsafe extern "C" fn pm_mel_free(h: *mut Mel) -> i32 {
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

    fn run(recipe: u32, rate: u32, pcm: &[f32], block: usize) -> (Vec<f32>, usize) {
        unsafe {
            let h = pm_mel_new(recipe, rate, 1, 1 << 16);
            assert!(!h.is_null());
            for part in pcm.chunks(block) {
                assert_eq!(pm_mel_feed(h, part.as_ptr(), part.len()), 0);
            }
            let mut out = std::mem::MaybeUninit::<MelOutput>::zeroed();
            assert_eq!(pm_mel_finish(h, out.as_mut_ptr()), 0);
            let out = out.assume_init();
            let data = slice::from_raw_parts(out.data, out.frames * out.bands as usize).to_vec();
            assert_eq!(pm_mel_free(h), 0);
            (data, out.frames)
        }
    }

    fn tone(rate: u32, hz: f64, seconds: usize) -> Vec<f32> {
        (0..rate as usize * seconds)
            .map(|i| (0.5 * (2. * PI * hz * i as f64 / rate as f64).sin()) as f32)
            .collect()
    }

    #[test]
    fn invalid() {
        unsafe {
            assert!(pm_mel_new(9, 44100, 2, 100).is_null());
            assert!(pm_mel_new(MUSICNN, 0, 2, 100).is_null());
            assert!(pm_mel_new(MUSICNN, 44100, 2, 0).is_null());
            assert!(pm_mel_feed(ptr::null_mut(), ptr::null(), 1) < 0);
            assert_eq!(pm_mel_free(ptr::null_mut()), 0);
        }
    }

    #[test]
    fn a_tone_lands_in_its_band_for_every_source_rate() {
        for (recipe, bands, frames) in [(MUSICNN, 96usize, 251usize), (BEAT_THIS, 128, 201)] {
            for rate in [11025, 22050, 44100, 48000, 96000] {
                let (mel, count) = run(recipe, rate, &tone(rate, 1000., 4), 4096);
                assert!(count.abs_diff(frames) <= 1, "{recipe} {rate}: {count}");
                let row = &mel[100 * bands..101 * bands];
                let loudest = (0..bands)
                    .max_by(|a, b| row[*a].total_cmp(&row[*b]))
                    .unwrap();
                let settings = Recipe::of(recipe).unwrap();
                let (low, high) = (hz_to_mel(settings.low), hz_to_mel(settings.high));
                let centre = low + (high - low) * (loudest + 1) as f64 / (bands + 1) as f64;
                assert!(
                    (mel_to_hz(centre) - 1000.).abs() < 60.,
                    "{recipe} {rate}: {loudest}"
                );
            }
        }
    }

    #[test]
    fn blocks_do_not_change_the_result() {
        for recipe in [MUSICNN, BEAT_THIS] {
            for rate in [44100, 48000, 37800] {
                let pcm = tone(rate, 440., 2);
                assert_eq!(
                    run(recipe, rate, &pcm, 127),
                    run(recipe, rate, &pcm, 1 << 19)
                );
            }
        }
    }

    #[test]
    fn the_limit_bounds_the_memory() {
        unsafe {
            let pcm = tone(44100, 440., 4);
            let h = pm_mel_new(MUSICNN, 44100, 1, 100);
            assert_eq!(pm_mel_feed(h, pcm.as_ptr(), 1000), 0);
            assert_eq!(pm_mel_feed(h, pcm.as_ptr(), pcm.len()), 1);
            assert_eq!(pm_mel_feed(h, pcm.as_ptr(), pcm.len()), 1);
            let mut out = std::mem::MaybeUninit::<MelOutput>::zeroed();
            assert_eq!(pm_mel_finish(h, out.as_mut_ptr()), 0);
            assert_eq!(out.assume_init().frames, 100);
            let mut empty = MelOutput {
                data: ptr::null(),
                frames: 0,
                bands: 0,
            };
            assert!(pm_mel_finish(h, &mut empty) < 0);
            pm_mel_free(h);
        }
    }

    #[test]
    fn a_few_samples_and_an_empty_stream_give_no_error() {
        for recipe in [MUSICNN, BEAT_THIS] {
            assert_eq!(run(recipe, 44100, &[], 1).1, 0);
            assert!(run(recipe, 44100, &[0.1; 10], 10).1 <= 1);
        }
    }
}
