use crate::Analyzer;
use rusty_chromaprint::{match_fingerprints, Configuration};
use std::panic::{catch_unwind, AssertUnwindSafe};

const SEARCH_COVERAGE: f64 = 0.70;
const BIT_ERROR_LIMIT: u32 = 10;
const NO_SHIFT: i32 = i32::MIN;

pub(super) struct Timeline {
    rate: u32,
    channels: usize,
    phase: u32,
    count: usize,
    sum: f32,
    squares: f32,
    pcm: Vec<f32>,
    power: Vec<f32>,
}
impl Timeline {
    pub(super) fn new(rate: u32, channels: usize) -> Self {
        Self {
            rate,
            channels,
            phase: 0,
            count: 0,
            sum: 0.,
            squares: 0.,
            pcm: Vec::new(),
            power: Vec::new(),
        }
    }

    pub(super) fn feed(&mut self, pcm: &[f32]) {
        for frame in pcm.chunks_exact(self.channels) {
            for &sample in frame {
                self.sum += sample;
                self.squares += sample * sample;
            }
            self.count += self.channels;
            self.phase += 1000;
            if self.phase >= self.rate {
                self.phase -= self.rate;
                self.pcm.push(self.sum / self.count as f32);
                self.power.push(self.squares / self.count as f32);
                self.count = 0;
                self.sum = 0.;
                self.squares = 0.;
            }
        }
    }

    fn active(&self, center: f64, hop: f64) -> bool {
        let start = ((center - hop / 2.) * 1000.).round().max(0.) as usize;
        let end = (((center + hop / 2.) * 1000.).round() as usize).min(self.power.len());
        end > start && self.power[start..end].iter().sum::<f32>() > 1e-5 * (end - start) as f32
    }
}

#[derive(Clone, Copy, Default)]
pub(super) struct Band {
    hz: i32,
    steep: bool,
}
impl Band {
    pub(super) fn measure(power: &[f64], hz: f64) -> Self {
        let voice = power
            [(1000. / hz).ceil() as usize..=((5000. / hz) as usize).min(power.len() - 1)]
            .iter()
            .copied()
            .fold(0., f64::max);
        if voice == 0. {
            return Self::default();
        }
        let edge = power.iter().rposition(|p| *p >= voice * 1e-6).unwrap();
        let width = (400. / hz).ceil() as usize;
        let below = &power[edge.saturating_sub(width)..=edge];
        let above = &power[edge + 1..(edge + 1 + width).min(power.len())];
        let mean = |p: &[f64]| p.iter().sum::<f64>() / p.len().max(1) as f64;
        Self {
            hz: (edge as f64 * hz).round() as i32,
            steep: edge >= width
                && above.len() == width
                && mean(below) >= 100. * mean(above)
                && mean(below) >= voice * 1e-5,
        }
    }
}

#[repr(C)]
pub struct Comparison {
    pub shifts: [i32; 3],
    pub offset_ms: i32,
    pub coverage: f64,
    pub gap_seconds: f64,
    pub score: f64,
    pub extra_active_seconds: f64,
    pub start_covered: i32,
    pub end_covered: i32,
    pub current_band: i32,
    pub candidate_band: i32,
    pub current_confidence: i32,
    pub candidate_confidence: i32,
}

impl Default for Comparison {
    fn default() -> Self {
        Self {
            shifts: [NO_SHIFT; 3],
            offset_ms: NO_SHIFT,
            coverage: 0.,
            gap_seconds: 0.,
            score: 32.,
            extra_active_seconds: 0.,
            start_covered: 0,
            end_covered: 0,
            current_band: 0,
            candidate_band: 0,
            current_confidence: 0,
            candidate_confidence: 0,
        }
    }
}

fn window_shift(
    short: &[u32],
    long: &[u32],
    active: &[usize],
    start: usize,
    end: usize,
    config: &Configuration,
) -> Option<i32> {
    let segments = match_fingerprints(&short[start..=end], long, config).ok()?;
    let segment = segments.iter().max_by_key(|s| s.items_count)?;
    let shift = segment.offset2 as i32 - (start + segment.offset1) as i32;
    let covered = active
        .iter()
        .filter(|&&i| {
            aligned_error(short, long, i, shift).is_some_and(|error| error < BIT_ERROR_LIMIT)
        })
        .count();
    (covered as f64 >= active.len() as f64 * SEARCH_COVERAGE).then_some(shift)
}

fn aligned_error(short: &[u32], long: &[u32], index: usize, shift: i32) -> Option<u32> {
    long.get((index as i32 + shift) as usize)
        .map(|word| (short[index] ^ word).count_ones())
}

fn active_words(stream: &Analyzer, hop: f64, delay: f64) -> Vec<usize> {
    let timeline = stream.timeline.as_ref().unwrap();
    (0..stream.fp.fingerprint().len())
        .filter(|&i| timeline.active(i as f64 * hop + delay, hop))
        .collect()
}

fn compare(short: &Analyzer, long: &Analyzer, reverse: bool) -> Comparison {
    let config = Configuration::preset_test2();
    let hop = f64::from(config.item_duration_in_seconds());
    // Each word describes a window of FFT/filter history. Use the center of that history.
    let delay = config.delay() as f64 / 22050.;
    let active = active_words(short, hop, delay);
    let mut output = Comparison::default();
    if active.is_empty() {
        return output;
    }
    let short_words = short.fp.fingerprint();
    let long_words = long.fp.fingerprint();
    let width = ((30. / hop).ceil() as usize).min(active.len());
    let last = active.len() - width;
    let mut shifts = Vec::new();
    for (window, start) in [0, last / 2, last].into_iter().enumerate() {
        if let Some(shift) = window_shift(
            short_words,
            long_words,
            &active[start..start + width],
            active[start],
            active[start + width - 1],
            &config,
        ) {
            shifts.push(shift);
            output.shifts[window] = if reverse { -shift } else { shift };
        }
    }
    if shifts.is_empty() {
        return output;
    }
    shifts.sort_unstable();
    let shift = shifts[shifts.len() / 2];
    let short_time = short.timeline.as_ref().unwrap();
    let long_time = long.timeline.as_ref().unwrap();
    let coarse_ms = (shift as f64 * hop * 1000.).round() as i32;
    let aligned_start = refine(short_time, long_time, coarse_ms);
    if shifts.len() == 3 && shifts[2] - shifts[0] <= 2 {
        output.offset_ms = if reverse {
            -aligned_start
        } else {
            aligned_start
        };
    }

    let score = active
        .iter()
        .map(|&word| aligned_error(short_words, long_words, word, shift).unwrap_or(32) as f64)
        .sum::<f64>()
        / active.len() as f64;
    let radius = (hop * 500.).round() as usize;
    let positions: Vec<_> = (0..)
        .map(|index| (index as f64 + 0.5) * hop)
        .take_while(|seconds| seconds - hop / 2. < short_time.pcm.len() as f64 / 1000.)
        .filter(|&seconds| short_time.active(seconds, hop))
        .collect();
    if positions.is_empty() {
        return output;
    }
    let mut covered: Vec<_> = positions
        .iter()
        .map(|&position| {
            let word = ((position - delay) / hop).round() as usize;
            // The fingerprinter's FFT and filter history leave a margin at each edge. Measure that
            // real audio against the same physical time offset instead of dropping it from coverage.
            let error = if position >= delay && word < short_words.len() {
                aligned_error(short_words, long_words, word, shift)
            } else {
                None
            };
            error.is_none_or(|value| value < BIT_ERROR_LIMIT)
                && waveform_agrees(
                    short_time,
                    long_time,
                    (position * 1000.).round() as usize,
                    radius,
                    aligned_start,
                )
        })
        .collect();
    remove_short_matches(&mut covered, (1. / hop).ceil() as usize);
    let mut previous_match = None;
    let mut matches = 0;
    let mut gap = 0;
    let mut start_covered = true;
    let mut end_covered = true;
    let edge = ((5. / hop).ceil() as usize).min(positions.len());
    let mut short_bands = Vec::new();
    let mut long_bands = Vec::new();
    for (i, &position) in positions.iter().enumerate() {
        if covered[i] {
            if let Some(previous) = previous_match {
                gap = gap.max(i - previous - 1);
            }
            previous_match = Some(i);
            matches += 1;
            collect_bands(
                short,
                long,
                position,
                position + aligned_start as f64 / 1000.,
                &mut short_bands,
                &mut long_bands,
            );
        } else {
            start_covered &= i >= edge;
            end_covered &= i < positions.len() - edge;
        }
    }
    output.coverage = matches as f64 / positions.len() as f64;
    output.gap_seconds = gap as f64 * hop;
    output.score = score;
    output.start_covered = i32::from(start_covered);
    output.end_covered = i32::from(end_covered);
    let short_ms = short_time.pcm.len() as f64;
    output.extra_active_seconds = long_time
        .power
        .chunks(100)
        .enumerate()
        .filter(|(index, block)| {
            let center = (*index * 100 + block.len() / 2) as f64;
            (center < f64::from(aligned_start) || center >= f64::from(aligned_start) + short_ms)
                && block.iter().sum::<f32>() > 1e-5 * block.len() as f32
        })
        .map(|(_, block)| block.len() as f64 / 1000.)
        .sum();
    let (a, ac) = summarize(short, &short_bands);
    let (b, bc) = summarize(long, &long_bands);
    (
        output.current_band,
        output.candidate_band,
        output.current_confidence,
        output.candidate_confidence,
    ) = if reverse {
        (b, a, bc, ac)
    } else {
        (a, b, ac, bc)
    };
    output
}

// Isolated matches cannot bridge an edit. Edges use the same sustained match mask as coverage.
fn remove_short_matches(mask: &mut [bool], min_run: usize) {
    for run in mask.chunk_by_mut(|left, right| left == right) {
        if run[0] && run.len() < min_run {
            run.fill(false);
        }
    }
}

fn waveform_agrees(
    short: &Timeline,
    long: &Timeline,
    center: usize,
    radius: usize,
    lag: i32,
) -> bool {
    let start = center.saturating_sub(radius);
    let end = (center + radius).min(short.pcm.len());
    let a = &short.pcm[start..end];
    // Allow small codec/resampler differences around the single refined alignment. A chroma word
    // can match by chance even when the low-frequency waveform immediately around it does not.
    (lag - 2..=lag + 2).any(|shift| {
        let begin = start as i32 + shift;
        let skip = (-begin).max(0) as usize;
        let begin = begin.max(0) as usize;
        let length = a
            .len()
            .saturating_sub(skip)
            .min(long.pcm.len().saturating_sub(begin));
        length > 0
            && length * 4 >= a.len() * 3
            && correlation(&a[skip..skip + length], &long.pcm[begin..begin + length])
                .is_some_and(|score| score >= 0.45)
    })
}

fn correlation(a: &[f32], b: &[f32]) -> Option<f32> {
    let (ab, aa, bb) = a
        .iter()
        .zip(b)
        .fold((0., 0., 0.), |(ab, aa, bb), (&a, &b)| {
            (ab + a * b, aa + a * a, bb + b * b)
        });
    (aa > 0. && bb > 0.).then(|| ab / (aa * bb).sqrt())
}

fn band_index(stream: &Analyzer, seconds: f64) -> usize {
    (seconds * stream.spectrum.rate as f64 / (stream.spectrum.band_blocks() * crate::N) as f64)
        as usize
}

fn collect_bands(
    short: &Analyzer,
    long: &Analyzer,
    a: f64,
    b: f64,
    short_bands: &mut Vec<usize>,
    long_bands: &mut Vec<usize>,
) {
    if b < 0. {
        return;
    }
    let ai = band_index(short, a);
    let bi = band_index(long, b);
    if short_bands.last() != Some(&ai) {
        short_bands.push(ai);
    }
    if long_bands.last() != Some(&bi) {
        long_bands.push(bi);
    }
}

fn summarize(stream: &Analyzer, indices: &[usize]) -> (i32, i32) {
    let bands: Vec<_> = indices
        .iter()
        .filter_map(|&i| stream.spectrum.bands.get(i))
        .filter(|band| band.hz > 0)
        .collect();
    let mut cuts: Vec<_> = bands.iter().map(|b| b.hz).collect();
    cuts.sort_unstable();
    let Some(&cut) = cuts.get(cuts.len() / 2) else {
        return (0, 0);
    };
    let steep = bands
        .iter()
        .filter(|b| b.steep && (b.hz - cut).abs() <= 400)
        .count();
    let confidence = if steep >= 3 && steep * 4 >= bands.len() * 3 {
        3
    } else if steep >= 2 && steep * 2 >= bands.len() {
        2
    } else {
        1
    };
    (cut, confidence)
}

fn refine(short: &Timeline, long: &Timeline, coarse: i32) -> i32 {
    // Use several short excerpts. Normalized cross-correlation makes the search gain-independent.
    let start = (500 - coarse).max(0) as usize;
    let end = short
        .pcm
        .len()
        .min((long.pcm.len() as i32 - coarse - 500).max(0) as usize);
    if end <= start + 500 {
        return coarse;
    }
    let chunks: Vec<_> = [1, 2, 3]
        .into_iter()
        .map(|i| {
            let at = start + (end - start - 500) * i / 4;
            (at, &short.pcm[at..at + 500])
        })
        .collect();
    let mut best = (0.0, coarse);
    for shift in coarse - 500..=coarse + 500 {
        let mut sum = 0.;
        let mut count = 0;
        for &(at, a) in &chunks {
            let start = (at as i32 + shift) as usize;
            let b = &long.pcm[start..start + a.len()];
            let (ab, aa, bb) = a
                .iter()
                .zip(b)
                .fold((0., 0., 0.), |(ab, aa, bb), (&a, &b)| {
                    (ab + a * b, aa + a * a, bb + b * b)
                });
            if aa > 0. && bb > 0. {
                sum += ab / (aa * bb).sqrt();
                count += 1;
            }
        }
        if count > 0 && sum / count as f32 > best.0 {
            best = (sum / count as f32, shift);
        }
    }
    if best.0 >= 0.5 {
        best.1
    } else {
        coarse
    }
}

/// Compares finished analysis handles opened for local copy verification.
#[no_mangle]
pub unsafe extern "C" fn pm_compare(
    current: *const Analyzer,
    candidate: *const Analyzer,
    output: *mut Comparison,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        let (Some(a), Some(b), Some(out)) = (current.as_ref(), candidate.as_ref(), output.as_mut())
        else {
            return -1;
        };
        let (Some(at), Some(bt)) = (&a.timeline, &b.timeline) else {
            return -1;
        };
        if !a.done || !b.done {
            return -1;
        }
        *out = if at.pcm.len() <= bt.pcm.len() {
            compare(a, b, false)
        } else {
            compare(b, a, true)
        };
        0
    }))
    .unwrap_or(-99)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{pm_comparison_new, pm_feed, pm_finish, pm_free, Output};
    use std::{
        f64::consts::TAU,
        io::Write,
        mem::MaybeUninit,
        process::{Command, Stdio},
    };

    const RATE: usize = 16000;

    fn music(seed: u64, seconds: usize) -> Vec<f32> {
        let mut random = seed;
        let mut next = || {
            random = random.wrapping_mul(6364136223846793005).wrapping_add(1);
            (random >> 33) as usize
        };
        let mut pcm = Vec::new();
        for _ in 0..seconds * 4 {
            let notes: Vec<_> = (0..5)
                .map(|voice| (95 + next() % 600 + voice * 110) as f64)
                .collect();
            for frame in 0..RATE / 4 {
                let t = frame as f64 / RATE as f64;
                let envelope = (t / 0.008).min(1.).min((0.25 - t) / 0.012);
                let tones = notes
                    .iter()
                    .map(|note| (t * note * TAU).sin() + 0.35 * (t * note * TAU * 2.).sin())
                    .sum::<f64>();
                pcm.push((tones * envelope * 0.07) as f32);
            }
        }
        pcm
    }

    fn measure(a: &[f32], b: &[f32]) -> Comparison {
        unsafe {
            let handles: Vec<_> = [a, b]
                .into_iter()
                .map(|pcm| {
                    let handle = pm_comparison_new(RATE as u32, 1);
                    for chunk in pcm.chunks(4096) {
                        assert_eq!(pm_feed(handle, chunk.as_ptr(), chunk.len()), 0);
                    }
                    let mut out = MaybeUninit::<Output>::zeroed();
                    assert_eq!(pm_finish(handle, out.as_mut_ptr()), 0);
                    assert_eq!(
                        out.assume_init().length,
                        0,
                        "comparison fingerprints stay local"
                    );
                    handle
                })
                .collect();
            let mut out = Comparison::default();
            assert_eq!(pm_compare(handles[0], handles[1], &mut out), 0);
            for handle in handles {
                assert_eq!(pm_free(handle), 0);
            }
            out
        }
    }

    fn encode_decode(pcm: &[f32], codec: &str, format: &str) -> Vec<f32> {
        let mut encoder = Command::new("ffmpeg")
            .args([
                "-v", "error", "-f", "f32le", "-ar", "16000", "-ac", "1", "-i", "pipe:0", "-c:a",
                codec, "-b:a", "128k", "-f", format, "pipe:1",
            ])
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .spawn()
            .expect("ffmpeg is required for codec fixtures");
        let mut input = encoder.stdin.take().unwrap();
        let data: Vec<_> = pcm.iter().flat_map(|x| x.to_le_bytes()).collect();
        let writer = std::thread::spawn(move || input.write_all(&data).unwrap());
        let encoded = encoder.wait_with_output().unwrap();
        writer.join().unwrap();
        assert!(encoded.status.success());
        let mut decoder = Command::new("ffmpeg")
            .args([
                "-v", "error", "-i", "pipe:0", "-ar", "16000", "-ac", "1", "-f", "f32le", "pipe:1",
            ])
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .spawn()
            .unwrap();
        let mut input = decoder.stdin.take().unwrap();
        let writer = std::thread::spawn(move || input.write_all(&encoded.stdout).unwrap());
        let decoded = decoder.wait_with_output().unwrap();
        writer.join().unwrap();
        assert!(decoded.status.success());
        decoded
            .stdout
            .chunks_exact(4)
            .map(|x| f32::from_le_bytes(x.try_into().unwrap()))
            .collect()
    }

    #[test]
    fn aligns_mp3_and_opus() {
        let pcm = music(17, 72);
        let mp3 = encode_decode(&pcm, "libmp3lame", "mp3");
        let opus = encode_decode(&pcm, "libopus", "opus");
        let m = measure(&mp3, &opus);
        assert!(
            m.shifts.into_iter().all(|shift| shift.abs() <= 1),
            "{:?}",
            m.shifts
        );
        assert!(m.coverage >= 0.98, "coverage {}", m.coverage);
    }

    #[test]
    fn signed_shift_is_refined_and_active_intro_is_measured() {
        let pcm = music(28, 72);
        let mut delayed = music(37, 3);
        delayed.extend(&pcm);
        let m = measure(&pcm, &delayed);
        assert_eq!(m.shifts, [24, 24, 24]);
        assert!((m.offset_ms - 3000).abs() <= 2, "offset {}", m.offset_ms);
        assert!(m.extra_active_seconds >= 2.9 && m.extra_active_seconds <= 3.1);
        assert!(m.coverage >= 0.95);
        assert!((measure(&delayed, &pcm).offset_ms + 3000).abs() <= 2);
    }

    #[test]
    fn measures_edit_after_the_recognition_fingerprint_ends() {
        let pcm = music(57, 145);
        let mut edit = pcm[..65 * RATE].to_vec();
        edit.extend(music(58, 80));
        let m = measure(&pcm, &edit);
        assert_eq!(m.shifts[0], 0);
        for shift in &m.shifts[1..] {
            assert!(*shift == NO_SHIFT || shift.abs() > 2, "{:?}", m.shifts);
        }
    }

    #[test]
    fn unrelated_intros_endings_and_mixes_do_not_count_as_continuous_matches() {
        for seed in 1..=4 {
            let pcm = music(seed, 72);
            let unrelated = music(seed + 500, 6);
            for (start, length) in [(0, 4), (34, 4), (30, 6), (68, 4)] {
                let mut edit = pcm.clone();
                edit[start * RATE..(start + length) * RATE]
                    .copy_from_slice(&unrelated[..length * RATE]);
                let m = measure(&pcm, &edit);
                match start {
                    0 => {
                        assert_eq!(m.start_covered, 0, "seed {seed}");
                        assert!(m.coverage < 0.95, "seed {seed}, coverage {}", m.coverage);
                    }
                    68 => {
                        assert_eq!(m.end_covered, 0, "seed {seed}");
                        assert!(m.coverage < 0.95, "seed {seed}, coverage {}", m.coverage);
                    }
                    _ => assert!(m.gap_seconds > 3., "seed {seed}, gap {}", m.gap_seconds),
                }
            }
        }
    }

    #[test]
    fn an_isolated_match_does_not_split_an_edit() {
        let mut mask = [
            true, true, true, false, false, true, false, false, true, true, true,
        ];
        remove_short_matches(&mut mask, 3);
        assert_eq!(
            mask,
            [true, true, true, false, false, false, false, false, true, true, true]
        );
    }

    #[test]
    fn reports_internal_gap_and_partial_coverage() {
        let pcm = music(45, 80);
        let mut edit = pcm.clone();
        edit[38 * RATE..42 * RATE].copy_from_slice(&music(123, 4));
        let m = measure(&pcm, &edit);
        assert!(m.coverage >= 0.90, "coverage {}", m.coverage);
        assert!(m.gap_seconds > 3., "gap {}", m.gap_seconds);

        let mut edit = pcm.clone();
        edit[34 * RATE..46 * RATE].copy_from_slice(&music(123, 12));
        let m = measure(&pcm, &edit);
        assert!(
            (0.82..0.90).contains(&m.coverage),
            "coverage {}",
            m.coverage
        );
    }
}
