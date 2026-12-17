//! How two copies agree over the whole track at one fixed alignment: no stretch in time, no drift, and every active second of both
//! sides accounted for. These are measurements only; the decision and its calibrated limits belong to the app.
use crate::{
    comparison::{self, Progress, Stopped},
    mel::Resampler,
    Analyzer,
};
use rustfft::{num_complex::Complex32, Fft, FftPlanner};
use rusty_chromaprint::Configuration;
use std::sync::Arc;

/// The rate of the band-limited waveform (content up to about 1.9 kHz) kept for the comparison.
pub(super) const RATE: u32 = 4000;
const FRAME: usize = (RATE / 1000) as usize; // 1 ms, so that a window's level is read within half a millisecond of the offset
const WINDOW: usize = 400; // 100 ms
const HOP: usize = 200; // 50 ms
/// The checks that say nothing of a pair, in `Whole::inapplicable`: neither copy has a side signal, neither has enough windows with a strong
/// side, both copies are mono, no section of the track has a band with a strong side. Any other measurement that is missing was needed.
pub const NO_SIDE: i32 = 1;
pub const NO_WIDE_SIDE: i32 = 2;
pub const NO_STEREO: i32 = 4;
pub const NO_WIDE_SECTION: i32 = 8;
const ACTIVE: f64 = 1e-5; // -50 dBFS, mean square; a quiet recording is active from 40 dB below its loud parts
const QUIET_BAND: f64 = 1e-7; // below this the low band carries no waveform worth comparing
pub(super) const MOST_OFFSET_SECONDS: f64 = 2.;
const TAPS: usize = 16;
/// Band edges that follow the bands whose energy the Opus and AAC encoders keep, so that a lossy copy keeps the level of each.
const EDGES: [f64; 20] = [
    30., 200., 400., 600., 800., 1000., 1200., 1400., 1600., 2000., 2400., 2800., 3200., 4000., 4800., 5600., 6800., 8000., 9600.,
    12000.,
];
const BANDS: usize = EDGES.len() - 1;
/// The block of the long-term spectrum, the same length of time at every sample rate.
const BLOCK_SECONDS: f64 = 4096. / 44100.;
/// The half-overlapping blocks of one section (about 3 s) whose spectrum is compared on its own.
const SECTION: usize = 64;
/// Content below this is inaudible, and encoders remove it or the constant offset of a recording: it must not count as a difference.
const RUMBLE_HZ: f64 = 30.;

/// A second-order high-pass per channel.
struct HighPass {
    b: f64,
    a1: f64,
    a2: f64,
    state: Vec<[f64; 4]>,
}

impl HighPass {
    fn new(rate: u32, channels: usize) -> Self {
        let w = std::f64::consts::TAU * RUMBLE_HZ / f64::from(rate);
        let alpha = w.sin() / std::f64::consts::SQRT_2;
        let a0 = 1. + alpha;
        Self {
            b: (1. + w.cos()) / 2. / a0,
            a1: -2. * w.cos() / a0,
            a2: (1. - alpha) / a0,
            state: vec![[0.; 4]; channels],
        }
    }

    fn step(&mut self, channel: usize, x: f32) -> f32 {
        let x = f64::from(x);
        let [x1, x2, y1, y2] = self.state[channel];
        let y = self.b * (x - 2. * x1 + x2) - self.a1 * y1 - self.a2 * y2;
        self.state[channel] = [x, x1, y, y1];
        y as f32
    }
}

/// The low-band waveform and the full-band level of one stream, kept for the whole-track comparison.
pub(super) struct Wave {
    channels: usize,
    rate: u32,
    high_pass: HighPass,
    frame: Vec<f32>,
    mid_resampler: Resampler,
    side_resampler: Option<Resampler>,
    mid_input: Vec<f32>,
    side_input: Vec<f32>,
    resampled: Vec<f32>,
    mid: Vec<i16>,
    side: Vec<i16>,
    phase: u32,
    count: usize,
    sum: f64,
    top: f32,
    energy: Vec<f32>,
    peak: Vec<f32>,
    spectrum: Spectrum,
}

impl Wave {
    pub(super) fn new(rate: u32, channels: usize) -> Self {
        Self {
            channels,
            rate,
            high_pass: HighPass::new(rate, channels),
            frame: vec![0.; channels],
            mid_resampler: Resampler::new(rate, RATE, false),
            side_resampler: (channels >= 2).then(|| Resampler::new(rate, RATE, false)),
            mid_input: Vec::new(),
            side_input: Vec::new(),
            resampled: Vec::new(),
            mid: Vec::new(),
            side: Vec::new(),
            phase: 0,
            count: 0,
            sum: 0.,
            top: 0.,
            energy: Vec::new(),
            peak: Vec::new(),
            spectrum: Spectrum::new(rate),
        }
    }

    /// Returns false when there is no memory for more. The length is bounded by the budget of the comparison.
    pub(super) fn feed(&mut self, pcm: &[f32]) -> bool {
        let more = pcm.len() / self.channels * 1000 / self.rate as usize + 2;
        if self.energy.try_reserve(more).is_err() || self.peak.try_reserve(more).is_err() || !self.spectrum.reserve(pcm.len() / self.channels) {
            return false;
        }
        self.mid_input.clear();
        self.side_input.clear();
        for samples in pcm.chunks_exact(self.channels) {
            let mut total = 0.;
            for (c, &sample) in samples.iter().enumerate() {
                let x = self.high_pass.step(c, sample);
                self.frame[c] = x;
                total += x;
                self.sum += f64::from(x * x);
                self.top = self.top.max(x.abs());
            }
            self.mid_input.push(total / self.channels as f32);
            if self.channels >= 2 {
                let (left, right) = (self.frame[0], self.frame[1]);
                self.side_input.push((left - right) * 0.5);
                self.spectrum.feed(left, right);
            } else {
                self.spectrum.feed(self.frame[0], self.frame[0]);
            }
            self.count += self.channels;
            self.phase += 1000;
            if self.phase >= self.rate {
                self.phase -= self.rate;
                self.push_frame();
            }
        }
        self.resample(false)
    }

    pub(super) fn finish(&mut self) -> bool {
        self.mid_input.clear();
        self.side_input.clear();
        if self.energy.try_reserve(1).is_err() || self.peak.try_reserve(1).is_err() {
            return false;
        }
        if self.count > 0 {
            self.push_frame();
        }
        self.resample(true)
    }

    fn push_frame(&mut self) {
        self.energy.push((self.sum / self.count as f64) as f32);
        self.peak.push(self.top);
        self.count = 0;
        self.sum = 0.;
        self.top = 0.;
    }

    fn resample(&mut self, end: bool) -> bool {
        self.resampled.clear();
        if end {
            self.mid_resampler.finish(&mut self.resampled);
        } else {
            self.mid_resampler.feed(&self.mid_input, &mut self.resampled);
        }
        if !Self::keep(&self.resampled, &mut self.mid) {
            return false;
        }
        let Some(side) = &mut self.side_resampler else {
            return true;
        };
        self.resampled.clear();
        if end {
            side.finish(&mut self.resampled);
        } else {
            side.feed(&self.side_input, &mut self.resampled);
        }
        Self::keep(&self.resampled, &mut self.side)
    }

    fn keep(samples: &[f32], into: &mut Vec<i16>) -> bool {
        if into.try_reserve(samples.len()).is_err() {
            return false;
        }
        into.extend(samples.iter().map(|x| (x * 32767.).round().clamp(-32768., 32767.) as i16));
        true
    }

    /// The mean full-band power of the frames of a window starting at a sample of the low-band waveform, when the stream has them.
    fn level(&self, start: isize) -> Option<f64> {
        let first = start.div_euclid(FRAME as isize);
        let frames = WINDOW / FRAME;
        if first < 0 || first as usize + frames > self.energy.len() {
            return None;
        }
        let first = first as usize;
        Some(self.energy[first..first + frames].iter().map(|&e| f64::from(e)).sum::<f64>() / frames as f64)
    }

    fn top(&self, start: isize) -> f64 {
        let first = start.div_euclid(FRAME as isize).max(0) as usize;
        let last = (first + WINDOW / FRAME).min(self.peak.len());
        f64::from(self.peak[first.min(last)..last].iter().copied().fold(0., f32::max))
    }

    /// The level from which a window counts as loud (30 dB below the loud parts of the track) and the one from which it is active.
    fn floors(&self) -> (f64, f64) {
        let mut levels: Vec<f64> = (0..self.windows())
            .filter_map(|w| self.level((w * HOP) as isize))
            .filter(|&e| e > QUIET_BAND)
            .collect();
        let high = percentile(&mut levels, 0.9);
        if !high.is_finite() {
            return (ACTIVE, ACTIVE);
        }
        ((high * 1e-3).max(QUIET_BAND), (high * 1e-4).clamp(QUIET_BAND, ACTIVE))
    }

    fn windows(&self) -> usize {
        (self.mid.len().saturating_sub(WINDOW)) / HOP + 1
    }
}

/// Long-term power per band of the left, right, mid and side signals, from blocks of the same duration at every rate, so that the
/// leakage of a strong tone into the next band does not depend on the sample rate. The blocks overlap by half under a sine window, whose
/// squares add up to one: a hit counts the same wherever it falls between the blocks of two copies at different offsets.
struct Spectrum {
    hz: f64,
    length: usize,
    fft: Arc<dyn Fft<f32>>,
    window: Vec<f32>,
    held: Vec<Complex32>,
    buf: Vec<Complex32>,
    scratch: Vec<Complex32>,
    /// The first bin of each band and the share of every bin that belongs to it: an edge lies at the same frequency at every rate.
    bands: Vec<(usize, Vec<f32>)>,
    power: Vec<[f64; 4]>,
    blocks: usize,
    /// The running sums of the mid and side power per band after every block.
    running: Vec<[[f64; 2]; BANDS]>,
}

impl Spectrum {
    fn new(rate: u32) -> Self {
        let length = (BLOCK_SECONDS * f64::from(rate)).round() as usize;
        let size = (length + 1).next_power_of_two();
        let fft = FftPlanner::new().plan_fft_forward(size);
        let hz = f64::from(rate) / size as f64;
        Self {
            hz,
            length,
            window: (0..length)
                .map(|i| (std::f32::consts::PI * (i as f32 + 0.5) / length as f32).sin())
                .collect(),
            held: Vec::with_capacity(length),
            buf: vec![Complex32::default(); size],
            scratch: vec![Complex32::default(); fft.get_inplace_scratch_len()],
            fft,
            bands: EDGES
                .windows(2)
                .map(|e| {
                    // A low rate ends before the last band does.
                    let high = (e[1] / hz).min((size / 2) as f64 - 1.);
                    let low = (e[0] / hz).min(high);
                    let first = low.round() as usize;
                    let shares = (first..=(high.round() as usize).max(first))
                        .map(|k| ((k as f64 + 0.5).min(high) - (k as f64 - 0.5).max(low)).max(0.) as f32)
                        .collect();
                    (first, shares)
                })
                .collect(),
            power: vec![[0.; 4]; BANDS],
            blocks: 0,
            running: vec![[[0.; 2]; BANDS]],
        }
    }

    fn reserve(&mut self, frames: usize) -> bool {
        self.running.try_reserve(frames / (self.length / 2) + 2).is_ok()
    }

    fn feed(&mut self, left: f32, right: f32) {
        self.held.push(Complex32::new(left, right));
        if self.held.len() < self.length {
            return;
        }
        let size = self.buf.len();
        for (i, v) in self.buf.iter_mut().enumerate() {
            *v = if i < self.length { self.held[i] * self.window[i] } else { Complex32::default() };
        }
        self.held.drain(..self.length / 2);
        self.fft.process_with_scratch(&mut self.buf, &mut self.scratch);
        // Both real channels in one transform: left and right are the even and odd parts of the spectrum.
        for (band, (first, shares)) in self.power.iter_mut().zip(&self.bands) {
            for (k, &share) in (*first..).zip(shares) {
                let (z, w) = (self.buf[k], self.buf[(size - k) % size].conj());
                let l = (z + w) * 0.5;
                let r = (z - w) * Complex32::new(0., -0.5);
                band[0] += f64::from(share * l.norm_sqr());
                band[1] += f64::from(share * r.norm_sqr());
                band[2] += f64::from(share * ((l + r) * 0.5).norm_sqr());
                band[3] += f64::from(share * ((l - r) * 0.5).norm_sqr());
            }
        }
        self.blocks += 1;
        self.running
            .push(std::array::from_fn(|k| [self.power[k][2], self.power[k][3]]));
    }

    /// The mid and side power per band between two moments in blocks.
    fn between(&self, from: f64, to: f64) -> Option<[[f64; 2]; BANDS]> {
        if from < 0. || to > (self.running.len() - 1) as f64 {
            return None;
        }
        let at = |t: f64, k: usize, c: usize| {
            let i = (t as usize).min(self.running.len() - 2);
            let (a, b) = (self.running[i][k][c], self.running[i + 1][k][c]);
            a + (b - a) * (t - i as f64)
        };
        Some(std::array::from_fn(|k| [0, 1].map(|c| at(to, k, c) - at(from, k, c))))
    }

    /// Left, right, mid and side power per band, as the mean of a block; none for a stream shorter than a block.
    fn bands(&self) -> Option<Vec<[f64; 4]>> {
        (self.blocks > 0 && self.hz > 0.).then(|| {
            self.power
                .iter()
                .map(|band| band.map(|v| v / self.blocks as f64))
                .collect()
        })
    }
}

/// The whole-track measurements, oriented from the current file to the candidate.
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct Whole {
    /// The candidate's delay against the current file in milliseconds; NaN when no alignment within the bound was found.
    pub offset_ms: f64,
    /// How much better the chosen fingerprint shift agrees than any other shift within the bound.
    pub offset_margin: f64,
    /// The waveform correlation at the chosen offset.
    pub offset_correlation: f64,
    /// The largest difference of the local offsets at the start, the middle and the end from each other and from the offset of the whole
    /// track, in milliseconds; NaN unless all three were measured reliably.
    pub drift_ms: f64,
    pub current_active_seconds: f64,
    pub candidate_active_seconds: f64,
    /// Active audio of the current file matched at the fixed offset.
    pub aligned_seconds: f64,
    /// The share of each side's active audio matched by the other side at the fixed offset.
    pub current_overlap: f64,
    pub candidate_overlap: f64,
    /// The longest run of active audio on either side without a match.
    pub mismatch_seconds: f64,
    /// Mean fingerprint bit agreement over the active audio of the side that agrees less; active audio the other side does not have agrees
    /// in nothing.
    pub mean_agreement: f64,
    /// The lowest agreement of the overlapping windows of 10 s of the track and of 10 s of active audio (so that a passage between silences
    /// counts too), and of the first and last five active seconds of each side.
    pub min_window_agreement: f64,
    /// The worst 150 ms of the low-band waveform correlation in loud audio; NaN when no loud audio has a low band.
    pub worst_wave: f64,
    /// The worst 150 ms of the level difference in loud audio, in dB after the overall gain.
    pub worst_level_db: f64,
    /// The correlation of the side signals over the whole track, weighted by their energy (see `NO_SIDE`).
    pub side_correlation: f64,
    /// The tenth percentile of the side correlation of the windows with a strong side (within 10 dB of the mid; see
    /// `NO_WIDE_SIDE`).
    pub side_low: f64,
    /// The spread (2.5th to 97.5th percentile) of the 100 ms level differences after the overall gain.
    pub level_spread_db: f64,
    /// The 2nd and 98th percentiles of the change of the crest factor (candidate minus current) in loud audio: clipping or limiting
    /// of one copy lowers its peaks against its level.
    pub crest_low_db: f64,
    pub crest_high_db: f64,
    /// The largest deviation of a band's long-term level difference from the median difference.
    pub tilt_db: f64,
    /// The largest change of a band's side-to-mid ratio (see `NO_STEREO`, as for the balance and the side of the sections).
    pub stereo_db: f64,
    /// The largest change of a band's left-to-right balance.
    pub balance_db: f64,
    /// The change of the low-band side against the mid over the whole track (see `NO_SIDE`).
    pub side_change_db: f64,
    /// The largest deviation of a 3 s section's band level from the whole-track difference of that band, for the mid and the side.
    pub section_mid_db: f64,
    pub section_side_db: f64,
    /// What the highest peaks of the current file lose in the candidate, and what those of the candidate gain over the current file,
    /// after the overall gain: a clipped candidate lowers the first, a clipped current file raises the second.
    pub peak_low_db: f64,
    pub peak_high_db: f64,
    /// The checks that do not apply to this pair (`NO_SIDE`, `NO_WIDE_SIDE`, `NO_STEREO`, `NO_WIDE_SECTION`).
    pub inapplicable: i32,
}

impl Default for Whole {
    fn default() -> Self {
        Self {
            offset_ms: f64::NAN,
            offset_margin: f64::NAN,
            offset_correlation: 0.,
            drift_ms: f64::NAN,
            current_active_seconds: 0.,
            candidate_active_seconds: 0.,
            aligned_seconds: 0.,
            current_overlap: 0.,
            candidate_overlap: 0.,
            mismatch_seconds: f64::INFINITY,
            mean_agreement: 0.,
            min_window_agreement: 0.,
            worst_wave: -1.,
            worst_level_db: f64::INFINITY,
            side_correlation: f64::NAN,
            side_low: f64::NAN,
            level_spread_db: f64::INFINITY,
            crest_low_db: f64::NAN,
            crest_high_db: f64::NAN,
            tilt_db: f64::INFINITY,
            stereo_db: f64::INFINITY,
            balance_db: f64::INFINITY,
            side_change_db: f64::NAN,
            section_mid_db: f64::INFINITY,
            section_side_db: f64::INFINITY,
            peak_low_db: f64::NAN,
            peak_high_db: f64::NAN,
            inapplicable: 0,
        }
    }
}

fn floats(data: &[i16], from: isize, length: usize) -> Vec<f32> {
    (0..length as isize)
        .map(|i| {
            let at = from + i;
            if at < 0 || at as usize >= data.len() {
                0.
            } else {
                f32::from(data[at as usize]) / 32767.
            }
        })
        .collect()
}

fn dot(a: &[f32], b: &[f32]) -> (f64, f64, f64) {
    let (mut ab, mut aa, mut bb) = (0f32, 0f32, 0f32);
    for (&x, &y) in a.iter().zip(b) {
        ab += x * y;
        aa += x * x;
        bb += y * y;
    }
    (f64::from(ab), f64::from(aa), f64::from(bb))
}

fn power(data: &[i16]) -> f64 {
    data.iter().map(|&s| f64::from(s) * f64::from(s)).sum::<f64>() / data.len().max(1) as f64
}

fn correlation(a: &[f32], b: &[f32]) -> f64 {
    let (ab, aa, bb) = dot(a, b);
    if aa > 0. && bb > 0. {
        ab / (aa * bb).sqrt()
    } else {
        0.
    }
}

fn percentile(values: &mut [f64], share: f64) -> f64 {
    if values.is_empty() {
        return f64::NAN;
    }
    values.sort_unstable_by(f64::total_cmp);
    values[((values.len() - 1) as f64 * share).round() as usize]
}

/// A stream read at a constant fractional delay: the sample at `i + shift`, interpolated with a short windowed sinc.
struct Shifted<'a> {
    data: &'a [i16],
    base: isize,
    kernel: [f32; TAPS],
}

impl<'a> Shifted<'a> {
    fn new(data: &'a [i16], shift: f64) -> Self {
        let base = shift.floor();
        let fraction = shift - base;
        let half = (TAPS / 2) as f64;
        let mut kernel = [0f32; TAPS];
        let mut total = 0.;
        for (k, tap) in kernel.iter_mut().enumerate() {
            let u = fraction + half - 1. - k as f64;
            let sinc = if u.abs() < 1e-9 {
                1.
            } else {
                (std::f64::consts::PI * u).sin() / (std::f64::consts::PI * u)
            };
            let weight = 0.5 + 0.5 * (std::f64::consts::PI * u / half).cos();
            *tap = (sinc * weight) as f32;
            total += sinc * weight;
        }
        for tap in &mut kernel {
            *tap /= total as f32;
        }
        Self {
            data,
            base: base as isize,
            kernel,
        }
    }

    fn fill(&self, start: isize, out: &mut [f32]) -> bool {
        let first = start + self.base - (TAPS / 2 - 1) as isize;
        if first < 0 || first as usize + out.len() + TAPS > self.data.len() {
            return false;
        }
        let first = first as usize;
        for (i, value) in out.iter_mut().enumerate() {
            let samples = &self.data[first + i..first + i + TAPS];
            *value = samples
                .iter()
                .zip(&self.kernel)
                .map(|(&s, &k)| f32::from(s) * k)
                .sum::<f32>()
                / 32767.;
        }
        true
    }
}

/// What one side looks like from the other at the fixed offset.
#[derive(Default)]
struct Scan {
    active: usize,
    matched: usize,
    longest: usize,
    /// NaN without three loud windows in a row to measure.
    worst_wave: f64,
    worst_level: f64,
    /// The energy-weighted sums of the side signals: products, current and candidate.
    side: [f64; 3],
    sides: Vec<f64>,
    levels: Vec<f64>,
    crests: Vec<f64>,
}

/// Looks at every 100 ms window of `x` against `y` read at `x + shift` samples.
fn scan(x: &Wave, y: &Wave, shift: f64, gain: f64, progress: &Progress) -> Result<Scan, Stopped> {
    let count = x.windows();
    let (floor, active) = x.floors();
    let mid = Shifted::new(&y.mid, shift);
    let side = Shifted::new(&y.side, shift);
    let stereo = !x.side.is_empty() && !y.side.is_empty();
    let frames = (shift / FRAME as f64).round() as isize;
    let mut result = Scan {
        worst_wave: f64::NAN,
        worst_level: f64::NAN,
        ..Scan::default()
    };
    let mut run = 0;
    let mut waves: Vec<Option<f64>> = Vec::with_capacity(count);
    let mut residuals: Vec<Option<f64>> = Vec::with_capacity(count);
    let (mut a, mut b) = (vec![0f32; WINDOW], vec![0f32; WINDOW]);
    for w in 0..count {
        if w % 256 == 0 {
            progress.check()?;
        }
        let start = (w * HOP) as isize;
        let Some(ex) = x.level(start).filter(|&e| e > active) else {
            run = 0;
            waves.push(None);
            residuals.push(None);
            continue;
        };
        result.active += 1;
        let ey = y.level(start + frames * FRAME as isize);
        let a_window = &x.mid[w * HOP..w * HOP + WINDOW];
        for (v, &s) in a.iter_mut().zip(a_window) {
            *v = f32::from(s) / 32767.;
        }
        let Some(ey) = ey.filter(|_| mid.fill(start, &mut b)) else {
            run += 1;
            result.longest = result.longest.max(run);
            waves.push(None);
            residuals.push(None);
            continue;
        };
        let residual = 10. * (ey.max(1e-12) / ex).log10() - gain;
        let (ab, aa, bb) = dot(&a, &b);
        let (pa, pb) = (aa / WINDOW as f64, bb / WINDOW as f64);
        let quiet = pa < QUIET_BAND && pb < QUIET_BAND;
        let wave = if aa > 0. && bb > 0. {
            ab / (aa * bb).sqrt()
        } else {
            0.
        };
        if ey > QUIET_BAND && residual.abs() <= 6. && (quiet || wave >= 0.7) {
            result.matched += 1;
            run = 0;
        } else {
            run += 1;
            result.longest = result.longest.max(run);
        }
        if ex >= floor {
            waves.push((!quiet).then_some(wave));
            residuals.push(Some(residual.abs()));
            result.levels.push(residual);
            let top = (x.top(start), y.top(start + frames * FRAME as isize));
            if top.0 > 0. && top.1 > 0. {
                result
                    .crests
                    .push(10. * (top.1 * top.1 / ey).log10() - 10. * (top.0 * top.0 / ex).log10());
            }
        } else {
            waves.push(None);
            residuals.push(None);
        }
        if stereo {
            let s_window = &x.side[w * HOP..(w * HOP + WINDOW).min(x.side.len())];
            if s_window.len() == WINDOW {
                let sa: Vec<f32> = s_window.iter().map(|&s| f32::from(s) / 32767.).collect();
                let mut sb = vec![0f32; WINDOW];
                if side.fill(start, &mut sb) {
                    let (sab, saa, sbb) = dot(&sa, &sb);
                    result.side[0] += sab;
                    result.side[1] += saa;
                    result.side[2] += sbb;
                    // A side within 10 dB of the mid is stereo the codec of a copy keeps; a weaker one may be mostly its noise.
                    let wide = |side: f64, middle: f64| side / WINDOW as f64 > QUIET_BAND && side > 0.1 * middle;
                    if wide(saa, aa) || wide(sbb, bb) {
                        result.sides.push(if saa > 0. && sbb > 0. {
                            sab / (saa * sbb).sqrt()
                        } else {
                            0.
                        });
                    }
                }
            }
        }
    }
    // The worst 150 ms: three windows in a row, each as bad as the best of them.
    for span in waves.windows(3) {
        if let [Some(p), Some(q), Some(r)] = span {
            result.worst_wave = result.worst_wave.min(p.max(*q).max(*r));
        }
    }
    for span in residuals.windows(3) {
        if let [Some(p), Some(q), Some(r)] = span {
            result.worst_level = result.worst_level.max(p.min(*q).min(*r));
        }
    }
    Ok(result)
}

/// What the fingerprint of one side says of the other at the one fixed shift: the mean agreement of its active words, and the lowest of
/// its windows and active edges.
fn fingerprint(words: &[u32], active: &[usize], other: &[u32], shift: isize, hop: f64) -> Option<(f64, f64)> {
    let scored: Vec<(usize, u32)> = active
        .iter()
        .filter_map(|&i| {
            let j = i as isize + shift;
            match usize::try_from(j).ok().and_then(|j| other.get(j)) {
                Some(word) => Some((i, (words[i] ^ word).count_ones())),
                // The shift is rounded to whole words, which may push the very first or last one over the edge of the other side.
                None if j == -1 || j == other.len() as isize => None,
                None => Some((i, 32)),
            }
        })
        .collect();
    if scored.is_empty() {
        return None;
    }
    let mean = |part: &[(usize, u32)]| 1. - part.iter().map(|&(_, e)| f64::from(e)).sum::<f64>() / (32. * part.len() as f64);
    let width = (10. / hop).round() as usize;
    let step = (5. / hop).round() as usize;
    let edge = step.min(scored.len());
    let mut lowest = mean(&scored[..edge]).min(mean(&scored[scored.len() - edge..]));
    let (first, last) = (scored[0].0, scored[scored.len() - 1].0);
    for start in (first..=last).step_by(step) {
        let from = scored.partition_point(|&(i, _)| i < start);
        let to = scored.partition_point(|&(i, _)| i < start + width);
        if (to - from) * 4 >= width {
            lowest = lowest.min(mean(&scored[from..to]));
        }
    }
    // Ten seconds of active audio, however much silence lies between: every active word is in one of these.
    let whole = width.min(scored.len());
    for start in (0..=scored.len() - whole).step_by(step).chain([scored.len() - whole]) {
        lowest = lowest.min(mean(&scored[start..start + whole]));
    }
    Some((mean(&scored), lowest))
}

/// The lower (or higher) of two measurements that were both needed.
fn both(a: f64, b: f64, pick: fn(f64, f64) -> f64) -> f64 {
    if a.is_nan() || b.is_nan() {
        f64::NAN
    } else {
        pick(a, b)
    }
}

/// The overall level difference (candidate minus current) of the windows both sides play.
fn gain(x: &Wave, y: &Wave, shift: f64) -> f64 {
    let frames = (shift / FRAME as f64).round() as isize;
    let (active_x, active_y) = (x.floors().1, y.floors().1);
    let mut differences: Vec<f64> = (0..x.windows())
        .filter_map(|w| {
            let start = (w * HOP) as isize;
            let ex = x.level(start)?;
            let ey = y.level(start + frames * FRAME as isize)?;
            (ex > active_x && ey > active_y).then(|| 10. * (ey / ex).log10())
        })
        .collect();
    let median = percentile(&mut differences, 0.5);
    if median.is_finite() {
        median
    } else {
        0.
    }
}

/// The most energetic stretch of `length` samples of `x` between two positions, stepping by a quarter.
fn loudest(x: &[i16], from: usize, to: usize, length: usize) -> Option<usize> {
    if to < from + length {
        return None;
    }
    (from..=to - length)
        .step_by((length / 4).max(1))
        .max_by_key(|&at| {
            x[at..at + length]
                .iter()
                .map(|&s| i64::from(s) * i64::from(s))
                .sum::<i64>()
        })
}

/// The lag of the best normalized correlation of the chunks of `x` with `y`, refined between samples, and its correlation. With an
/// expected lag, of the peaks nearly as good as the best (a held tone repeats every period) the one nearest to it is taken.
fn best_lag(
    x: &[i16],
    y: &[i16],
    chunks: &[(usize, usize)],
    from: isize,
    to: isize,
    expected: Option<f64>,
    progress: &Progress,
) -> Result<Option<(f64, f64)>, Stopped> {
    if chunks.is_empty() || to < from {
        return Ok(None);
    }
    let parts: Vec<(Vec<f32>, Vec<f32>)> = chunks
        .iter()
        .map(|&(at, length)| {
            (
                floats(x, at as isize, length),
                floats(y, at as isize + from, length + (to - from) as usize),
            )
        })
        .collect();
    let mut scores: Vec<f64> = Vec::with_capacity((to - from) as usize + 1);
    for lag in 0..=(to - from) as usize {
        if lag % 64 == 0 {
            progress.check()?;
        }
        let sum: f64 = parts.iter().map(|(a, b)| correlation(a, &b[lag..lag + a.len()])).sum();
        scores.push(sum / parts.len() as f64);
    }
    let Some((mut best, &top)) = scores.iter().enumerate().max_by(|a, b| a.1.total_cmp(b.1)) else {
        return Ok(None);
    };
    if let Some(expected) = expected {
        best = (1..scores.len().saturating_sub(1))
            .filter(|&i| scores[i] >= top - 0.02 && scores[i] >= scores[i - 1] && scores[i] >= scores[i + 1])
            .min_by(|&i, &j| {
                let distance = |k: usize| (from as f64 + k as f64 - expected).abs();
                distance(i).total_cmp(&distance(j))
            })
            .unwrap_or(best);
    }
    let score = scores[best];
    let mut lag = from as f64 + best as f64;
    if best > 0 && best + 1 < scores.len() {
        let (p, q, r) = (scores[best - 1], score, scores[best + 1]);
        let curve = p - 2. * q + r;
        if curve < 0. {
            lag += (0.5 * (p - r) / curve).clamp(-0.5, 0.5);
        }
    }
    Ok(Some((lag, score)))
}

/// Tilt, stereo width and balance: how the long-term spectrum and stereo image of the candidate differ from the current file.
fn spectra(current: &Wave, candidate: &Wave) -> (f64, f64, f64) {
    let (Some(a), Some(b)) = (current.spectrum.bands(), candidate.spectrum.bands()) else {
        return (f64::INFINITY, f64::INFINITY, f64::INFINITY);
    };
    let total = |band: &[f64; 4]| (band[0] + band[1]) * 0.5;
    let loudest = |bands: &[[f64; 4]]| bands.iter().map(total).fold(0., f64::max);
    let (top_a, top_b) = (loudest(&a), loudest(&b));
    let used: Vec<usize> = (0..a.len())
        .filter(|&k| total(&a[k]) > top_a * 1e-4 && total(&b[k]) > top_b * 1e-4)
        .collect();
    if used.len() < 3 {
        return (f64::INFINITY, f64::INFINITY, f64::INFINITY);
    }
    // Each band with its neighbours: an encoder may move a little energy between two narrow bands, an equalizer moves a whole
    // region.
    let smooth = |values: Vec<f64>| -> Vec<f64> {
        (0..values.len())
            .map(|i| {
                let part = &values[i.saturating_sub(1)..(i + 2).min(values.len())];
                part.iter().sum::<f64>() / part.len() as f64
            })
            .collect()
    };
    let mut differences = smooth(
        used.iter()
            .map(|&k| 10. * (total(&b[k]) / total(&a[k])).log10())
            .collect(),
    );
    let median = percentile(&mut differences.clone(), 0.5);
    let tilt = differences
        .iter_mut()
        .map(|d| (*d - median).abs())
        .fold(0., f64::max);
    let width = |band: &[f64; 4]| (10. * (band[3].max(1e-30) / band[2].max(1e-30)).log10()).clamp(-15., 10.);
    let balance = |band: &[f64; 4]| (10. * (band[0].max(1e-30) / band[1].max(1e-30)).log10()).clamp(-20., 20.);
    let largest = |values: Vec<f64>| smooth(values).into_iter().map(f64::abs).fold(0., f64::max);
    let stereo = largest(used.iter().map(|&k| width(&b[k]) - width(&a[k])).collect());
    let balanced = largest(used.iter().map(|&k| balance(&b[k]) - balance(&a[k])).collect());
    (tilt, stereo, balanced)
}

/// The largest change of the mid and of the side of a section against the change of the same band over the whole track: another mix or
/// equalization of a part that the whole-track averages hide. NaN for what no section has.
fn sections(current: &Wave, candidate: &Wave, shift: f64) -> (f64, f64) {
    let (x, y) = (&current.spectrum, &candidate.spectrum);
    let offset = shift / f64::from(RATE) / (BLOCK_SECONDS / 2.);
    let (Some(all_x), Some(all_y)) = (
        x.between(0., (x.running.len() - 1) as f64),
        y.between(0., (y.running.len() - 1) as f64),
    ) else {
        return (f64::NAN, f64::INFINITY);
    };
    let total = |bands: &[[f64; 2]; BANDS]| bands.iter().map(|b| b[0] + b[1]).sum::<f64>();
    let scale = total(&all_x) / total(&all_y).max(1e-30);
    let quiet = total(&all_x) / (x.running.len() - 1) as f64 * SECTION as f64 * 0.01;
    // Four stretches a little apart soften the ends of a section, so that a hit at its end does not fall out of one copy.
    let section = |stream: &Spectrum, at: f64| -> Option<[[f64; 2]; BANDS]> {
        let mut sum = [[0.; 2]; BANDS];
        for step in 0..4 {
            let from = at + f64::from(step * 2);
            let part = stream.between(from, from + (SECTION - 6) as f64)?;
            for (total, part) in sum.iter_mut().zip(&part) {
                total[0] += part[0] / 4.;
                total[1] += part[1] / 4.;
            }
        }
        Some(sum)
    };
    let mut worst = [f64::NAN; 2];
    let mut start = 0;
    while start + SECTION < x.running.len() {
        let at = start as f64;
        start += SECTION / 2;
        let (Some(a), Some(b)) = (section(x, at), section(y, at + offset)) else {
            continue;
        };
        if total(&a) < quiet && total(&b) * scale < quiet {
            continue;
        }
        let loudest = (0..BANDS)
            .map(|k| (a[k][0] + a[k][1]).max((b[k][0] + b[k][1]) * scale))
            .fold(0., f64::max);
        for c in 0..2 {
            let changes: Vec<f64> = (0..BANDS)
                .filter(|&k| {
                    let middle = a[k][0].max(b[k][0] * scale);
                    let power = a[k][c].max(b[k][c] * scale);
                    power > loudest * 0.01 && (c == 0 || power > middle * 0.1)
                })
                .map(|k| {
                    let change = |p: f64, q: f64| 10. * (q.max(1e-30) / p.max(1e-30)).log10();
                    (change(a[k][c], b[k][c]) - change(all_x[k][c], all_y[k][c])).clamp(-30., 30.)
                })
                .collect();
            for part in changes.windows(changes.len().clamp(1, 3)) {
                worst[c] = worst[c].max((part.iter().sum::<f64>() / part.len() as f64).abs());
            }
        }
    }
    (worst[0], worst[1])
}

/// The loss of the highest peaks of `x` in `y` after the overall gain, as the mean of two measures: the largest loss among the five
/// highest peaks where they are, and the largest loss between the peaks of the same rank among the twenty highest of each side. Clipping
/// shows in both, even when a single peak of the track is cut; the noise of an encoder seldom lowers the same peak in both.
fn peaks(x: &Wave, y: &Wave, shift: f64, gain: f64) -> f64 {
    let frames = (shift / FRAME as f64).round() as isize;
    let decibels = |a: f64, b: f64| 20. * (b.max(1e-6) / a.max(1e-6)).log10() - gain;
    let mut tops: Vec<(f64, f64)> = (0..x.windows())
        .step_by(WINDOW / HOP)
        .filter_map(|w| {
            let start = (w * HOP) as isize;
            let there = start + frames * FRAME as isize;
            y.level(there)?;
            // One frame more on each side, for a peak next to the edge of the window.
            let other = y.top(there - FRAME as isize).max(y.top(there + FRAME as isize));
            Some((x.top(start), other))
        })
        .collect();
    tops.sort_unstable_by(|a, b| b.0.total_cmp(&a.0));
    if tops.is_empty() {
        return f64::NAN;
    }
    let mut others: Vec<f64> = (0..y.windows())
        .step_by(WINDOW / HOP)
        .map(|w| y.top((w * HOP) as isize))
        .collect();
    others.sort_unstable_by(|a, b| b.total_cmp(a));
    let lost = |changes: &mut dyn Iterator<Item = f64>| changes.fold(f64::INFINITY, f64::min);
    let there = lost(&mut tops.iter().take(5).map(|&(a, b)| decibels(a, b)));
    let ranked = lost(&mut tops.iter().zip(&others).take(20).map(|(&(a, _), &b)| decibels(a, b)));
    (there + ranked) / 2.
}

/// Measures the current file against the candidate at one alignment found within the bound.
pub(super) fn measure(current: &Analyzer, candidate: &Analyzer, progress: &Progress) -> Result<Whole, Stopped> {
    let mut out = Whole::default();
    let (Some(x), Some(y)) = (current.wave.as_ref(), candidate.wave.as_ref()) else {
        return Ok(out);
    };
    if x.mid.len() < WINDOW || y.mid.len() < WINDOW {
        return Ok(out);
    }
    let config = Configuration::preset_test2();
    let hop = f64::from(config.item_duration_in_seconds());
    let delay = config.delay() as f64 / 22050.;
    let active = comparison::active_words(current, hop, delay);
    let active_there = comparison::active_words(candidate, hop, delay);
    let (fa, fb) = (current.fp.fingerprint(), candidate.fp.fingerprint());
    if active.is_empty() || fb.is_empty() {
        return Ok(out);
    }

    // One fingerprint shift within the bound, and how clearly it wins.
    let bound = (MOST_OFFSET_SECONDS / hop).ceil() as isize;
    let agreement = |shift: isize, words: &[usize]| -> Option<(u64, usize)> {
        let (mut errors, mut count) = (0u64, 0usize);
        for &i in words {
            let j = i as isize + shift;
            if j >= 0 && (j as usize) < fb.len() {
                errors += u64::from((fa[i] ^ fb[j as usize]).count_ones());
                count += 1;
            }
        }
        (count > 0).then_some((errors, count))
    };
    let scores: Vec<f64> = (-bound..=bound)
        .map(|shift| match agreement(shift, &active) {
            Some((errors, count)) if count * 2 >= active.len() => 1. - errors as f64 / (32. * count as f64),
            _ => 0.,
        })
        .collect();
    let (best, &best_score) = scores
        .iter()
        .enumerate()
        .max_by(|a, b| a.1.total_cmp(b.1))
        .unwrap();
    if best_score <= 0. {
        return Ok(out);
    }
    let rival = scores
        .iter()
        .enumerate()
        .filter(|(i, _)| i.abs_diff(best) >= 3)
        .map(|(_, &s)| s)
        .fold(0., f64::max);
    out.offset_margin = best_score - rival;
    let coarse = ((best as isize - bound) as f64 * hop * f64::from(RATE)).round() as isize;

    // The offset to a fraction of a sample from the waveforms of several loud seconds across the overlap.
    let overlap = (coarse.max(0) - coarse) as usize..((y.mid.len() as isize - coarse).max(0) as usize).min(x.mid.len());
    let reach = (0.2 * f64::from(RATE)) as isize;
    let second = RATE as usize;
    let parts = 8;
    let span = overlap.len() / parts;
    let chunks: Vec<(usize, usize)> = (0..parts)
        .filter_map(|p| {
            let from = (overlap.start + p * span).max(reach as usize);
            let to = (overlap.start + (p + 1) * span).min(x.mid.len().saturating_sub(reach as usize));
            loudest(&x.mid, from, to, second).map(|at| (at, second))
        })
        .collect();
    let Some((shift, correlation_at)) = best_lag(&x.mid, &y.mid, &chunks, coarse - reach, coarse + reach, None, progress)? else {
        return Ok(out);
    };
    out.offset_correlation = correlation_at;
    if correlation_at < 0.2 || shift.abs() > MOST_OFFSET_SECONDS * f64::from(RATE) {
        return Ok(out);
    }
    out.offset_ms = shift * 1000. / f64::from(RATE);

    // Local offsets at the start, the middle and the end: the same master keeps the one offset at all three. A place without a reliable
    // reading (silence, another sound, a lag at the end of the search) leaves the drift unknown.
    let third = overlap.len() / 3;
    let local = 4 * second;
    let near = (0.03 * f64::from(RATE)) as isize;
    let center = shift.round() as isize;
    let mut lags = Vec::with_capacity(3);
    for p in 0..3 {
        let from = (overlap.start + p * third).max((shift.abs() as usize) + near as usize);
        let to = (overlap.start + (p + 1) * third).min(x.mid.len());
        let Some(at) = loudest(&x.mid, from, to, local) else { break };
        match best_lag(&x.mid, &y.mid, &[(at, local)], center - near, center + near, Some(shift), progress)? {
            Some((lag, c)) if c >= 0.6 && (lag - center as f64).abs() < (near - 1) as f64 => lags.push(lag),
            _ => break,
        }
    }
    if lags.len() == 3 {
        lags.push(shift);
        let (low, high) = lags
            .iter()
            .fold((f64::INFINITY, f64::NEG_INFINITY), |(l, h), &v| (l.min(v), h.max(v)));
        out.drift_ms = (high - low) * 1000. / f64::from(RATE);
    }

    // Every window of both sides at the fixed offset.
    let level = gain(x, y, shift);
    let forward = scan(x, y, shift, level, progress)?;
    let backward = scan(y, x, -shift, -level, progress)?;
    let seconds = HOP as f64 / f64::from(RATE);
    out.current_active_seconds = forward.active as f64 * seconds;
    out.candidate_active_seconds = backward.active as f64 * seconds;
    out.aligned_seconds = forward.matched as f64 * seconds;
    out.current_overlap = forward.matched as f64 / forward.active.max(1) as f64;
    out.candidate_overlap = backward.matched as f64 / backward.active.max(1) as f64;
    let longest = forward.longest.max(backward.longest);
    out.mismatch_seconds = if longest == 0 {
        0.
    } else {
        (longest - 1) as f64 * seconds + WINDOW as f64 / f64::from(RATE)
    };
    out.worst_wave = both(forward.worst_wave, backward.worst_wave, f64::min);
    out.worst_level_db = both(forward.worst_level, backward.worst_level, f64::max);
    let [product, current_side, candidate_side] = forward.side;
    let loudest_side = [current_side, candidate_side, backward.side[1], backward.side[2]].into_iter().fold(0., f64::max);
    let mono = (x.side.is_empty(), y.side.is_empty());
    if mono == (true, true) {
        out.inapplicable |= NO_STEREO;
    }
    if mono.0 != mono.1 {
        // One copy is mono: its side was needed and is missing.
    } else if loudest_side <= QUIET_BAND * WINDOW as f64 {
        out.inapplicable |= NO_SIDE | NO_WIDE_SIDE;
    } else {
        out.side_correlation = if current_side > 0. && candidate_side > 0. {
            product / (current_side * candidate_side).sqrt()
        } else {
            0.
        };
    }
    if !out.side_correlation.is_nan() {
        let width = |wave: &Wave| 10. * (power(&wave.side).max(1e-3) / power(&wave.mid).max(1e-3)).log10();
        out.side_change_db = width(y) - width(x);
    }
    let mut sides = forward.sides;
    sides.extend(backward.sides);
    if sides.len() >= 20 {
        out.side_low = percentile(&mut sides, 0.1);
    } else if mono.0 == mono.1 {
        out.inapplicable |= NO_WIDE_SIDE;
    }
    let mut levels = forward.levels;
    out.level_spread_db = percentile(&mut levels, 0.975) - percentile(&mut levels, 0.025);
    let mut crests = forward.crests;
    out.crest_low_db = percentile(&mut crests, 0.02);
    out.crest_high_db = percentile(&mut crests, 0.98);

    // The fingerprint at the one fixed shift, from both sides.
    progress.check()?;
    let words = (shift / f64::from(RATE) / hop).round() as isize;
    let (Some((mean, lowest)), Some((mean_there, lowest_there))) = (
        fingerprint(fa, &active, fb, words, hop),
        fingerprint(fb, &active_there, fa, -words, hop),
    ) else {
        return Ok(out);
    };
    out.mean_agreement = mean.min(mean_there);
    out.min_window_agreement = lowest.min(lowest_there);
    (out.tilt_db, out.stereo_db, out.balance_db) = spectra(x, y);
    progress.check()?;
    (out.section_mid_db, out.section_side_db) = sections(x, y, shift);
    if mono.0 == mono.1 && out.section_side_db.is_nan() && !out.section_mid_db.is_nan() {
        out.inapplicable |= NO_WIDE_SECTION;
    }
    progress.check()?;
    out.peak_low_db = peaks(x, y, shift, level);
    out.peak_high_db = -peaks(y, x, -shift, -level);
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{pm_comparison_new, pm_feed, pm_finish, pm_free, Output};
    use crate::comparison::{pm_compare, Comparison};
    use std::{
        f64::consts::TAU,
        io::Write,
        mem::MaybeUninit,
        process::{Command, Stdio},
    };

    const RATE_IN: usize = 44100;

    /// Stereo notes with a panned melody, a centred "voice" and some noise for the upper bands.
    fn music(seed: u64, seconds: usize) -> Vec<f32> {
        let mut random = seed;
        let mut next = || {
            random = random.wrapping_mul(6364136223846793005).wrapping_add(1442695040888963407);
            (random >> 33) as usize
        };
        let mut pcm = Vec::with_capacity(seconds * RATE_IN * 2);
        let part = RATE_IN / 4;
        for _ in 0..seconds * 4 {
            let notes: Vec<f64> = (0..5).map(|v| (110 + next() % 500 + v * 130) as f64).collect();
            let pan: Vec<f64> = (0..5).map(|_| (next() % 100) as f64 / 100.).collect();
            for frame in 0..part {
                let t = frame as f64 / RATE_IN as f64;
                let envelope = (t / 0.008).min(1.).min((0.25 - t) / 0.012);
                let (mut left, mut right) = (0., 0.);
                for (note, p) in notes.iter().zip(&pan) {
                    let wave = (t * note * TAU).sin() + 0.3 * (t * note * 2. * TAU).sin();
                    left += wave * (1. - p);
                    right += wave * p;
                }
                let noise = ((next() % 2000) as f64 / 1000. - 1.) * 0.02;
                pcm.push(((left + noise) * envelope * 0.06) as f32);
                pcm.push(((right - noise) * envelope * 0.06) as f32);
            }
        }
        pcm
    }

    fn run(args: &[&str], input: Vec<u8>) -> Vec<u8> {
        let mut child = Command::new("ffmpeg")
            .args(args)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .spawn()
            .expect("ffmpeg is required for codec fixtures");
        let mut stdin = child.stdin.take().unwrap();
        let writer = std::thread::spawn(move || stdin.write_all(&input).unwrap());
        let output = child.wait_with_output().unwrap();
        writer.join().unwrap();
        assert!(output.status.success());
        output.stdout
    }

    fn transcode(pcm: &[f32], codec: &[&str], format: &str) -> (Vec<f32>, u32) {
        let raw: Vec<u8> = pcm.iter().flat_map(|x| x.to_le_bytes()).collect();
        let mut args = vec!["-v", "error", "-f", "f32le", "-ar", "44100", "-ac", "2", "-i", "pipe:0"];
        args.extend_from_slice(codec);
        args.extend_from_slice(&["-f", format, "pipe:1"]);
        let encoded = run(&args, raw);
        let rate = if format == "opus" || format == "ogg" { 48000 } else { 44100 };
        let rate_text = rate.to_string();
        let decoded = run(
            &["-v", "error", "-i", "pipe:0", "-ar", &rate_text, "-ac", "2", "-f", "f32le", "pipe:1"],
            encoded,
        );
        (
            decoded
                .chunks_exact(4)
                .map(|x| f32::from_le_bytes(x.try_into().unwrap()))
                .collect(),
            rate,
        )
    }

    fn measure(a: (&[f32], u32), b: (&[f32], u32)) -> Whole {
        unsafe {
            let handles: Vec<_> = [a, b]
                .into_iter()
                .map(|(pcm, rate)| {
                    let handle = pm_comparison_new(rate, 2, 1);
                    for chunk in pcm.chunks(8192) {
                        assert_eq!(pm_feed(handle, chunk.as_ptr(), chunk.len() / 2), 0);
                    }
                    let mut out = MaybeUninit::<Output>::zeroed();
                    assert_eq!(pm_finish(handle, out.as_mut_ptr()), 0);
                    handle
                })
                .collect();
            let mut out = Comparison::default();
            assert_eq!(pm_compare(handles[0], handles[1], None, std::ptr::null_mut(), &mut out), 0);
            for handle in handles {
                assert_eq!(pm_free(handle), 0);
            }
            out.whole
        }
    }

    #[test]
    fn transcodes_agree_across_the_whole_track() {
        let master = music(3, 75);
        let (mp3, mp3_rate) = transcode(&master, &["-c:a", "libmp3lame", "-b:a", "192k"], "mp3");
        let (opus, opus_rate) = transcode(&master, &["-c:a", "libopus", "-b:a", "128k"], "opus");
        let m = measure((&opus, opus_rate), (&mp3, mp3_rate));
        println!("{m:?}");
        assert!(m.offset_ms.abs() < 60., "{m:?}");
        assert!(m.drift_ms < 1., "{m:?}");
        assert!(m.current_overlap > 0.99 && m.candidate_overlap > 0.99, "{m:?}");
        assert!(m.worst_wave > 0.8, "{m:?}");
        assert!(m.tilt_db < 1. && m.stereo_db < 1.5 && m.balance_db < 1., "{m:?}");
    }

    #[test]
    fn edits_that_keep_the_fingerprint_are_measured() {
        let master = music(5, 75);
        let (current, rate) = transcode(&master, &["-c:a", "libopus", "-b:a", "128k"], "opus");
        let flac = |pcm: &[f32]| transcode(pcm, &["-c:a", "flac"], "flac");

        // One word replaced by another sound of the same loudness.
        let mut word = master.clone();
        let other = music(77, 2);
        let at = 30 * RATE_IN * 2;
        word[at..at + RATE_IN * 7 / 10].copy_from_slice(&other[..RATE_IN * 7 / 10]);
        let (pcm, r) = flac(&word);
        let m = measure((&current, rate), (&pcm, r));
        println!("word {m:?}");
        assert!(m.worst_wave < 0.5, "{m:?}");

        // A different stereo mix with the same mono sum.
        let mut mix = master.clone();
        for frame in mix.chunks_exact_mut(2) {
            let (l, r) = (frame[0], frame[1]);
            frame[0] = 0.4 * l + 0.6 * r;
            frame[1] = 0.4 * r + 0.6 * l;
        }
        let (pcm, r) = flac(&mix);
        let m = measure((&current, rate), (&pcm, r));
        println!("mix {m:?}");
        assert!(m.side_correlation < 0.5 && m.stereo_db > 6., "{m:?}");

        // Slightly faster.
        let fast: Vec<f32> = {
            let frames = master.len() / 2;
            let step = 1.005;
            (0..((frames as f64 / step) as usize - 1))
                .flat_map(|i| {
                    let p = i as f64 * step;
                    let (k, f) = (p as usize, (p - p.floor()) as f32);
                    [0, 1].map(|c| master[2 * k + c] * (1. - f) + master[2 * (k + 1) + c] * f)
                })
                .collect()
        };
        let (pcm, r) = flac(&fast);
        let m = measure((&current, rate), (&pcm, r));
        println!("fast {m:?}");
        assert!(!(m.drift_ms < 5.), "{m:?}");
    }

    #[test]
    fn a_word_after_the_recognition_window_and_a_quieter_ending_are_found() {
        let master = music(9, 150);
        let (current, rate) = transcode(&master, &["-c:a", "aac", "-b:a", "128k"], "adts");
        let flac = |pcm: &[f32]| transcode(pcm, &["-c:a", "flac"], "flac");
        let same = flac(&master);
        let m = measure((&current, rate), (&same.0, same.1));
        assert!(m.worst_wave > 0.9 && m.worst_level_db < 1. && m.mismatch_seconds <= 0.2, "{m:?}");

        let mut word = master.clone();
        let other = music(78, 1);
        let at = 140 * RATE_IN * 2;
        word[at..at + RATE_IN * 4 / 5].copy_from_slice(&other[..RATE_IN * 4 / 5]);
        let edit = flac(&word);
        let m = measure((&current, rate), (&edit.0, edit.1));
        assert!(m.worst_wave < 0.5, "{m:?}");

        let mut fade = master.clone();
        let frames = fade.len() / 2;
        for i in frames - 10 * RATE_IN..frames {
            let gain = (frames - i) as f32 / (10 * RATE_IN) as f32;
            fade[2 * i] *= gain;
            fade[2 * i + 1] *= gain;
        }
        let ending = flac(&fade);
        let m = measure((&current, rate), (&ending.0, ending.1));
        assert!(m.worst_level_db > 6. && m.level_spread_db > 2., "{m:?}");
    }

    fn raw(a: &[f32], b: &[f32]) -> Whole {
        measure((a, RATE_IN as u32), (b, RATE_IN as u32))
    }

    #[test]
    fn the_drift_needs_a_reading_at_the_start_the_middle_and_the_end() {
        let master = music(21, 75);
        assert!(raw(&master, &master).drift_ms < 0.1);
        for start in [0, 25, 50] {
            let mut edit = master.clone();
            edit[start * RATE_IN * 2..(start + 25) * RATE_IN * 2].copy_from_slice(&music(91, 25));
            let m = raw(&master, &edit);
            assert!(m.offset_ms.abs() < 1., "{m:?}");
            assert!(m.drift_ms.is_nan(), "another sound from {start} s on: {m:?}");
        }
        // The middle comes 5 ms late.
        let mut late = master.clone();
        let by = RATE_IN / 200 * 2;
        late[25 * RATE_IN * 2 + by..50 * RATE_IN * 2].copy_from_slice(&master[25 * RATE_IN * 2..50 * RATE_IN * 2 - by]);
        let m = raw(&master, &late);
        assert!((4. ..6.).contains(&m.drift_ms), "{m:?}");
    }

    #[test]
    fn active_audio_the_other_side_lacks_counts_in_the_fingerprint_agreement() {
        let master = music(23, 75);
        let cut = &master[..66 * RATE_IN * 2];
        for m in [raw(&master, cut), raw(cut, &master)] {
            assert!(m.mean_agreement < 0.92, "{m:?}");
            assert!(m.min_window_agreement < 0.1, "the end is missing: {m:?}");
        }
    }

    #[test]
    fn a_short_passage_between_silences_counts_in_the_fingerprint_agreement() {
        let mut master = vec![0f32; 200 * RATE_IN * 2];
        let sound = music(27, 60);
        // A minute of music, then two seconds of sound every fifteen.
        master[..60 * RATE_IN * 2].copy_from_slice(&sound);
        for k in 0..8 {
            let at = (70 + 15 * k) * RATE_IN * 2;
            master[at..at + 2 * RATE_IN * 2].copy_from_slice(&sound[k * 4 * RATE_IN * 2..(k * 4 + 2) * RATE_IN * 2]);
        }
        let same = raw(&master, &master);
        assert!(same.min_window_agreement > 0.99, "{same:?}");
        let mut edit = master.clone();
        let at = 115 * RATE_IN * 2;
        edit[at..at + 2 * RATE_IN * 2].copy_from_slice(&music(97, 2));
        let m = raw(&master, &edit);
        assert!(m.min_window_agreement < 0.94, "{m:?}");
    }

    #[test]
    fn checks_that_do_not_apply_are_marked() {
        let stereo = music(29, 75);
        let m = raw(&stereo, &stereo);
        assert_eq!(m.inapplicable, 0, "{m:?}");
        let middle: Vec<f32> = stereo.chunks_exact(2).flat_map(|f| [(f[0] + f[1]) / 2.; 2]).collect();
        let m = raw(&middle, &middle);
        assert_eq!(m.inapplicable, NO_SIDE | NO_WIDE_SIDE | NO_WIDE_SECTION, "{m:?}");
        assert!(m.side_correlation.is_nan() && m.side_low.is_nan() && m.section_side_db.is_nan(), "{m:?}");
        assert!(m.section_mid_db.is_finite() && m.stereo_db.is_finite(), "{m:?}");
    }
}
