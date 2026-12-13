//! Streaming key and boundary measurements. Only the envelope grows with track length.
use super::{mel::Resampler, Arc, Complex32, Fft, FftPlanner, N};

const RATE: u32 = 11025;
const GATE: f64 = 1e-5; // -50 dBFS, mean square
const MAJOR: [f64; 12] = [
    6.35, 2.23, 3.48, 2.33, 4.38, 4.09, 2.52, 5.19, 2.39, 3.66, 2.29, 2.88,
];
const MINOR: [f64; 12] = [
    6.33, 2.68, 3.52, 5.38, 2.60, 3.53, 2.54, 4.75, 3.98, 2.69, 3.34, 3.17,
];

#[derive(Default, Debug)]
pub(super) struct Result {
    pub key: i32,
    pub mode: i32,
    pub confidence: f64,
    pub start: i64,
    pub end: i64,
    pub outro: i64,
}

pub(super) struct Transition {
    channels: usize,
    rate: usize,
    frames: usize,
    power: f64,
    levels: Vec<f64>,
    mono: Vec<f32>,
    resampler: Resampler,
    samples: Vec<f32>,
    fft: Arc<dyn Fft<f32>>,
    window: Vec<f32>,
    bins: Vec<(usize, usize)>,
    buf: Vec<Complex32>,
    scratch: Vec<Complex32>,
    chroma: [f64; 12],
}

impl Transition {
    pub fn new(rate: u32, channels: usize) -> Self {
        let fft = FftPlanner::new().plan_fft_forward(N);
        Self {
            channels,
            rate: rate as usize,
            frames: 0,
            power: 0.,
            levels: vec![],
            mono: vec![],
            samples: vec![],
            resampler: Resampler::new(rate, RATE, false),
            window: (0..N)
                .map(|i| 0.5 - 0.5 * (std::f32::consts::TAU * i as f32 / N as f32).cos())
                .collect(),
            bins: (1..N / 2)
                .filter_map(|i| {
                    let hz = i as f64 * RATE as f64 / N as f64;
                    let note = (69. + 12. * (hz / 440.).log2()).round() as usize;
                    (55.0..=1760.0).contains(&hz).then_some((i, note % 12))
                })
                .collect(),
            buf: vec![Complex32::default(); N],
            scratch: vec![Complex32::default(); fft.get_inplace_scratch_len()],
            fft,
            chroma: [0.; 12],
        }
    }

    pub fn feed(&mut self, pcm: &[f32]) {
        self.mono.clear();
        for frame in pcm.chunks_exact(self.channels) {
            let mut sum = 0.;
            for &x in frame {
                sum += x;
                self.power += (x * x) as f64;
            }
            self.mono.push(sum / self.channels as f32);
            self.frames += 1;
            if self.frames * 10 >= (self.levels.len() + 1) * self.rate {
                self.push_level();
            }
        }
        self.resampler.feed(&self.mono, &mut self.samples);
        self.windows();
    }

    fn push_level(&mut self) {
        let count = self.frames - (self.levels.len() * self.rate).div_ceil(10);
        self.levels
            .push(self.power / (count * self.channels) as f64);
        self.power = 0.;
    }

    fn windows(&mut self) {
        let mut offset = 0;
        while offset + N <= self.samples.len() {
            for ((v, x), w) in self
                .buf
                .iter_mut()
                .zip(&self.samples[offset..])
                .zip(&self.window)
            {
                *v = Complex32::new(x * w, 0.);
            }
            self.fft
                .process_with_scratch(&mut self.buf, &mut self.scratch);
            // Summing unnormalised power weights each chroma vector by its window energy.
            for &(i, note) in &self.bins {
                self.chroma[note] += self.buf[i].norm_sqr() as f64;
            }
            offset += N / 2;
        }
        self.samples.drain(..offset);
    }

    pub fn finish(&mut self) -> Result {
        self.resampler.finish(&mut self.samples);
        self.windows();
        if self.frames > (self.levels.len() * self.rate).div_ceil(10) {
            self.push_level();
        }
        let mut result = Result::default();
        let levels = &self.levels;
        if levels.is_empty() {
            return result;
        }
        // Gate 400 ms windows at a 100 ms hop. Refine both edges inside the
        // qualifying windows so a cut does not leave 300 ms of silence.
        let width = levels.len().min(4);
        let windows: Vec<_> = levels
            .windows(width)
            .map(|w| w.iter().sum::<f64>() / width as f64)
            .collect();
        let Some(first) = windows.iter().position(|&p| p >= GATE) else {
            return result;
        };
        let last = windows.iter().rposition(|&p| p >= GATE).unwrap();
        let start = first
            + levels[first..first + width]
                .iter()
                .position(|&p| p >= GATE)
                .unwrap();
        let end = last
            + levels[last..last + width]
                .iter()
                .rposition(|&p| p >= GATE)
                .unwrap()
            + 1;
        result.start = start as i64 * 100;
        result.end = (end as i64 * 100).min((self.frames * 1000 / self.rate) as i64);
        let envelope = &windows[first..=last];
        let mut audible: Vec<_> = envelope.iter().copied().filter(|&p| p >= GATE).collect();
        let middle = audible.len() / 2;
        let threshold = *audible.select_nth_unstable_by(middle, f64::total_cmp).1 / 10.;
        // The last window above the relative threshold ends the main part of the track.
        let i = envelope.iter().rposition(|&p| p > threshold).unwrap();
        result.outro = ((first + i + width) as i64 * 100)
            .clamp((result.end - 30000).max(result.start), result.end);
        (result.key, result.mode, result.confidence) = key(self.chroma);
        result
    }
}

// Normalised, mean-centred dot product with each rotation of the Krumhansl-Kessler profiles.
fn key(mut chroma: [f64; 12]) -> (i32, i32, f64) {
    let mean = chroma.iter().sum::<f64>() / 12.;
    for x in &mut chroma {
        *x -= mean;
    }
    let norm = chroma.iter().map(|x| x * x).sum::<f64>().sqrt();
    if norm <= 0. || !norm.is_finite() {
        return (0, 0, 0.);
    }
    let (mut best, mut second) = (-1., -1.);
    let mut winner = (0, 0);
    for (mode, profile) in [MAJOR, MINOR].iter().enumerate() {
        let avg = profile.iter().sum::<f64>() / 12.;
        let scale = profile
            .iter()
            .map(|p| (p - avg).powi(2))
            .sum::<f64>()
            .sqrt()
            * norm;
        for tonic in 0..12 {
            let score = profile
                .iter()
                .enumerate()
                .map(|(i, p)| (p - avg) * chroma[(i + tonic) % 12])
                .sum::<f64>()
                / scale;
            if score > best {
                second = best;
                best = score;
                winner = (tonic as i32, mode as i32);
            } else if score > second {
                second = score;
            }
        }
    }
    // A margin of 0.20 is decisive. A poor match to every profile (e.g. broadband noise) has no key.
    let confidence = if best < 0.6 {
        0.
    } else {
        ((best - second) / 0.20).clamp(0., 1.)
    };
    (winner.0, winner.1, confidence)
}

#[cfg(test)]
mod tests {
    use super::*;
    fn measure(seconds: usize, mut sample: impl FnMut(usize, f64) -> f32) -> Result {
        let rate = 22050;
        let mut analyzer = Transition::new(rate as u32, 1);
        for s in 0..seconds {
            let pcm: Vec<_> = (0..rate)
                .map(|i| sample(s, i as f64 / rate as f64))
                .collect();
            for chunk in pcm.chunks(731) {
                analyzer.feed(chunk);
            }
        }
        analyzer.finish()
    }

    #[test]
    fn chords() {
        for (root, mode) in [(0, 0), (9, 1), (6, 0)] {
            let third = if mode == 0 { 4 } else { 3 };
            let chords = [
                [0, third, 7],
                [5, 5 + third, 12],
                [7, 11, 14],
                [0, third, 7],
            ];
            let r = measure(12, |s, t| {
                chords[s % 4]
                    .iter()
                    .map(|n| {
                        let hz = 220. * 2f64.powf((root + n - 9) as f64 / 12.);
                        (std::f64::consts::TAU * hz * t).sin() as f32 * 0.2
                    })
                    .sum()
            });
            assert_eq!((r.key, r.mode), (root, mode), "{r:?}");
            assert!(r.confidence >= 0.5, "{r:?}");
        }
    }

    #[test]
    fn noise() {
        let mut seed = 21u32;
        let r = measure(15, |_, _| {
            seed = seed.wrapping_mul(1664525).wrapping_add(1013904223);
            seed as f32 / u32::MAX as f32 - 0.5
        });
        assert!(r.confidence < 0.5, "{r:?}");
    }

    #[test]
    fn gate_rejects_a_quiet_floor_and_preserves_a_quiet_intro() {
        let r = measure(20, |s, _| match s {
            0..=1 | 15.. => 0.001,
            2..=4 => 0.01,
            _ => 0.2,
        });
        assert_eq!((r.start, r.end), (2000, 15000));
        let silent = measure(1, |_, _| 0.);
        assert_eq!(
            (silent.start, silent.end, silent.outro, silent.confidence),
            (0, 0, 0, 0.)
        );
    }

    #[test]
    fn boundaries() {
        let r = measure(45, |s, t| match s {
            0..=1 | 40.. => 0.,
            2..=4 => 0.01,
            5..=27 => 0.5,
            _ => 0.1 * (1. - (s as f64 + t - 28.) / 12.) as f32 + 0.005,
        });
        assert_eq!((r.start, r.end), (2000, 40000));
        assert!((28000..=28300).contains(&r.outro), "{r:?}");
        let long = measure(90, |s, _| if s < 50 { 0.5 } else { 0.01 });
        assert_eq!(long.outro, 60000);
        let cut = measure(220, |s, _| if s < 214 { 0.1 } else { 0. });
        assert_eq!((cut.start, cut.end, cut.outro), (0, 214000, 214000));
    }
}
