use crate::Analyzer;
use rusty_chromaprint::{match_fingerprints, Configuration};
use std::{
    ffi::c_void,
    panic::{catch_unwind, AssertUnwindSafe},
};

const SEARCH_COVERAGE: f64 = 0.70;
const BIT_ERROR_LIMIT: u32 = 10;
const NO_SHIFT: i32 = i32::MIN;
/// The result of a comparison its caller stopped.
const STOPPED: i32 = -3;

/// How much of a stream a comparison may take. One budget of about 45 MB covers everything a stream keeps for it: about 38 KB a second with
/// the waveforms of the whole-track comparison, about 8 KB a second without them.
pub(super) const fn budget_seconds(whole: bool) -> usize {
    if whole {
        20 * 60
    } else {
        90 * 60
    }
}

/// Asked during a comparison whether it goes on; anything but 0 stops it.
pub type Checkpoint = Option<unsafe extern "C" fn(*mut c_void) -> i32>;

pub(super) struct Stopped;

pub(super) struct Progress {
    checkpoint: Checkpoint,
    context: *mut c_void,
}
impl Progress {
    pub(super) fn check(&self) -> Result<(), Stopped> {
        match self.checkpoint {
            Some(ask) if unsafe { ask(self.context) } != 0 => Err(Stopped),
            _ => Ok(()),
        }
    }
}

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

    /// Returns false when there is no memory for more.
    pub(super) fn feed(&mut self, pcm: &[f32]) -> bool {
        let more = pcm.len() / self.channels * 1000 / self.rate as usize + 2;
        if self.pcm.try_reserve(more).is_err() || self.power.try_reserve(more).is_err() {
            return false;
        }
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
        true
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
    pub whole: crate::whole::Whole,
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
            whole: crate::whole::Whole::default(),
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
    agrees_at(short, long, active, shift).then_some(shift)
}

fn agrees_at(short: &[u32], long: &[u32], active: &[usize], shift: i32) -> bool {
    agreeing(short, long, active, shift).0 as f64 >= active.len() as f64 * SEARCH_COVERAGE
}

/// How many of the words agree at a shift, and how many have a word on the other side at all.
fn agreeing(short: &[u32], long: &[u32], active: &[usize], shift: i32) -> (usize, usize) {
    active
        .iter()
        .filter_map(|&i| aligned_error(short, long, i, shift))
        .fold((0, 0), |(agree, all), error| (agree + usize::from(error < BIT_ERROR_LIMIT), all + 1))
}

/// Whether a window also agrees at another shift, judged by the part of it that has audio on the other side.
fn also_agrees_at(short: &[u32], long: &[u32], active: &[usize], shift: i32) -> bool {
    let (agree, all) = agreeing(short, long, active, shift);
    all * 4 >= active.len() && agree as f64 >= all as f64 * SEARCH_COVERAGE
}

fn aligned_error(short: &[u32], long: &[u32], index: usize, shift: i32) -> Option<u32> {
    long.get((index as i32 + shift) as usize)
        .map(|word| (short[index] ^ word).count_ones())
}

pub(super) fn active_words(stream: &Analyzer, hop: f64, delay: f64) -> Vec<usize> {
    let timeline = stream.timeline.as_ref().unwrap();
    (0..stream.fp.fingerprint().len())
        .filter(|&i| timeline.active(i as f64 * hop + delay, hop))
        .collect()
}

fn compare(short: &Analyzer, long: &Analyzer, reverse: bool, progress: &Progress) -> Result<Comparison, Stopped> {
    let config = Configuration::preset_test2();
    let hop = f64::from(config.item_duration_in_seconds());
    // Each word describes a window of FFT/filter history. Use the center of that history.
    let delay = config.delay() as f64 / 22050.;
    let active = active_words(short, hop, delay);
    let mut output = Comparison::default();
    if active.is_empty() {
        return Ok(output);
    }
    let short_words = short.fp.fingerprint();
    let long_words = long.fp.fingerprint();
    let width = ((30. / hop).ceil() as usize).min(active.len());
    let last = active.len() - width;
    let mut found = [None; 3];
    let windows = [0, last / 2, last].map(|start| &active[start..start + width]);
    for (shift, words) in found.iter_mut().zip(windows) {
        progress.check()?;
        *shift = window_shift(short_words, long_words, words, words[0], words[width - 1], &config);
    }
    // Windows found at different shifts contradict each other only when each has that one alignment. A window that also agrees where another
    // one was found, or close to where a copy belongs (a loop, a repeated part), tells neither that the copies agree nor that they differ.
    let known: Vec<i32> = found.into_iter().flatten().collect();
    let contradict = known.iter().max().zip(known.iter().min()).is_some_and(|(high, low)| high - low > 2);
    let near = (crate::whole::MOST_OFFSET_SECONDS / hop).ceil() as i32;
    let mut shifts = Vec::new();
    for (window, words) in windows.into_iter().enumerate() {
        let Some(shift) = found[window] else { continue };
        let ambiguous = contradict
            && known
                .iter()
                .copied()
                .chain(-near..=near)
                .any(|other| other.abs_diff(shift) > 2 && also_agrees_at(short_words, long_words, words, other));
        if !ambiguous {
            shifts.push(shift);
            output.shifts[window] = if reverse { -shift } else { shift };
        }
    }
    if shifts.is_empty() {
        return Ok(output);
    }
    progress.check()?;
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
        return Ok(output);
    }
    progress.check()?;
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
    Ok(output)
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

/// Compares finished analysis handles opened for local copy verification. The checkpoint is asked all through the work; when it answers
/// anything but 0 the comparison ends with -3 and no result. A stream over the budget of a comparison gives a result without an alignment.
#[no_mangle]
pub unsafe extern "C" fn pm_compare(
    current: *const Analyzer,
    candidate: *const Analyzer,
    checkpoint: Checkpoint,
    context: *mut c_void,
    output: *mut Comparison,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        let (Some(a), Some(b), Some(out)) = (current.as_ref(), candidate.as_ref(), output.as_mut())
        else {
            return -1;
        };
        if a.budget.is_none() || b.budget.is_none() || !a.done || !b.done {
            return -1;
        }
        if a.exceeded || b.exceeded {
            *out = Comparison::default();
            return 0;
        }
        let (Some(at), Some(bt)) = (&a.timeline, &b.timeline) else {
            return -1;
        };
        let progress = Progress { checkpoint, context };
        let compared = if at.pcm.len() <= bt.pcm.len() {
            compare(a, b, false, &progress)
        } else {
            compare(b, a, true, &progress)
        };
        let Ok(mut result) = compared else { return STOPPED };
        let Ok(whole) = crate::whole::measure(a, b, &progress) else {
            return STOPPED;
        };
        result.whole = whole;
        *out = result;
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
                    let handle = pm_comparison_new(RATE as u32, 1, 1);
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
            assert_eq!(pm_compare(handles[0], handles[1], None, std::ptr::null_mut(), &mut out), 0);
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

    #[test]
    fn a_loop_gives_no_contradicting_alignments() {
        for seed in [3, 5, 7, 9] {
            let bar = music(seed, 4);
            let pcm = bar.repeat(20);
            let mut later = bar[RATE..].to_vec();
            later.extend(bar.repeat(19));
            for m in [measure(&pcm, &pcm), measure(&pcm, &later)] {
                let known: Vec<i32> = m.shifts.into_iter().filter(|&s| s != NO_SHIFT).collect();
                assert!(known.iter().all(|s| s.abs_diff(known[0]) <= 2), "seed {seed}: {:?}", m.shifts);
            }
        }
    }

    fn fed(whole: i32, seconds: usize) -> (*mut Analyzer, Vec<i32>) {
        const LOW: usize = 8000;
        let second: Vec<f32> = (0..LOW).map(|i| (i as f64 / LOW as f64 * 440. * TAU).sin() as f32 * 0.2).collect();
        let handle = pm_comparison_new(LOW as u32, 1, whole);
        let codes = (0..seconds).map(|_| unsafe { pm_feed(handle, second.as_ptr(), LOW) }).collect();
        (handle, codes)
    }

    #[test]
    fn a_stream_over_the_budget_is_measured_but_not_compared() {
        unsafe {
            let most = budget_seconds(true);
            let (long, codes) = fed(1, most + 5);
            assert!(codes[..most].iter().all(|&c| c == 0) && codes[most..].iter().all(|&c| c == 1));
            assert!((*long).timeline.is_none() && (*long).wave.is_none() && (*long).spectrum.bands.is_empty());
            let mut out = MaybeUninit::<Output>::zeroed();
            assert_eq!(pm_finish(long, out.as_mut_ptr()), 0);
            assert!((*out.as_ptr()).lufs.is_finite(), "the file itself is measured to its end");
            let (short, _) = fed(1, 60);
            assert_eq!(pm_finish(short, out.as_mut_ptr()), 0);
            for (a, b) in [(short, long), (long, short)] {
                let mut result = Comparison { coverage: 1., ..Comparison::default() };
                assert_eq!(pm_compare(a, b, None, std::ptr::null_mut(), &mut result), 0);
                assert_eq!(result.shifts, [NO_SHIFT; 3]);
                assert!(result.coverage == 0. && result.whole.offset_ms.is_nan());
            }
            let (basic, codes) = fed(0, most + 5);
            assert!(codes.iter().all(|&c| c == 0), "without the waveforms more fits");
            assert!((*basic).wave.is_none());
            for handle in [long, short, basic] {
                assert_eq!(pm_free(handle), 0);
            }
        }
    }

    #[test]
    fn the_checkpoint_stops_a_comparison() {
        unsafe extern "C" fn ask(context: *mut c_void) -> i32 {
            let left = &mut *context.cast::<i32>();
            *left -= 1;
            i32::from(*left < 0)
        }
        unsafe {
            let pcm = music(11, 72);
            let handles = [0, 1].map(|_| {
                let handle = pm_comparison_new(RATE as u32, 1, 1);
                for chunk in pcm.chunks(4096) {
                    assert_eq!(pm_feed(handle, chunk.as_ptr(), chunk.len()), 0);
                }
                let mut out = MaybeUninit::<Output>::zeroed();
                assert_eq!(pm_finish(handle, out.as_mut_ptr()), 0);
                handle
            });
            let compare = |left: &mut i32, out: &mut Comparison| {
                pm_compare(handles[0], handles[1], Some(ask), std::ptr::from_mut(left).cast(), out)
            };
            let mut out = Comparison::default();
            let mut left = 100_000;
            assert_eq!(compare(&mut left, &mut out), 0);
            let asked = 100_000 - left;
            assert!(asked > 30, "asked {asked} times");
            for stop in [0, 2, asked / 2, asked - 1] {
                let mut left = stop;
                assert_eq!(compare(&mut left, &mut out), STOPPED);
                assert_eq!(left, -1, "nothing more is done after the answer");
            }
            for handle in handles {
                assert_eq!(pm_free(handle), 0);
            }
        }
    }
}
