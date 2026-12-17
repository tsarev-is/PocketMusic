#include <stdarg.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdlib.h>

typedef struct Analyzer Analyzer;

#define PM_RESULT_V3 3

typedef struct Output {
  uint32_t version;
  double lufs;
  double peak;
  double band_hz;
  const uint8_t *fingerprint;
  uintptr_t length;
  const uint32_t *histogram;
  int32_t key;
  int32_t mode;
  double key_confidence;
  int64_t audible_start_ms;
  int64_t audible_end_ms;
  int64_t outro_start_ms;
} Output;

struct Analyzer *pm_transition_new(uint32_t rate, uint32_t channels);

struct Analyzer *pm_analyzer_new(uint32_t rate, uint32_t channels);

/* Returns 1 once the stream no longer fits the budget of a comparison (it is measured further), 0 otherwise, a negative code on an error. */
int32_t pm_feed(struct Analyzer *h, const float *pcm, uintptr_t frames);

int32_t pm_finish(struct Analyzer *h, struct Output *out);

int32_t pm_free(struct Analyzer *h);

typedef struct Whole {
  double offset_ms;
  double offset_margin;
  double offset_correlation;
  double drift_ms;
  double current_active_seconds;
  double candidate_active_seconds;
  double aligned_seconds;
  double current_overlap;
  double candidate_overlap;
  double mismatch_seconds;
  double mean_agreement;
  double min_window_agreement;
  double worst_wave;
  double worst_level_db;
  double side_correlation;
  double side_low;
  double level_spread_db;
  double crest_low_db;
  double crest_high_db;
  double tilt_db;
  double stereo_db;
  double balance_db;
  double side_change_db;
  double section_mid_db;
  double section_side_db;
  double peak_low_db;
  double peak_high_db;
  /* The checks that do not apply to the pair: 1 = no side signal, 2 = no strong side, 4 = both copies are mono. */
  int32_t inapplicable;
} Whole;

typedef struct Comparison {
  int32_t shifts[3];
  int32_t offset_ms;
  double coverage;
  double gap_seconds;
  double score;
  double extra_active_seconds;
  int32_t start_covered;
  int32_t end_covered;
  int32_t current_band;
  int32_t candidate_band;
  int32_t current_confidence;
  int32_t candidate_confidence;
  Whole whole;
} Comparison;

/* whole: also keep what the comparison of the whole track needs. */
struct Analyzer *pm_comparison_new(uint32_t rate, uint32_t channels, int32_t whole);

/* Asked all through a comparison; anything but 0 stops it, and pm_compare returns -3. May be NULL. */
typedef int32_t (*Checkpoint)(void *context);

int32_t pm_compare(const struct Analyzer *current, const struct Analyzer *candidate, Checkpoint checkpoint, void *context, struct Comparison *out);

typedef struct Mel Mel;

typedef struct MelOutput {
  const float *data;
  uintptr_t frames;
  uint32_t bands;
} MelOutput;

/* recipe: 1 = MusiCNN and Discogs-EffNet (16 kHz, 96 bands), 2 = Beat This! (22050 Hz, 128 bands). */
struct Mel *pm_mel_new(uint32_t recipe, uint32_t rate, uint32_t channels, uintptr_t limit);

/* Returns 1 when the limit of frames is reached, 0 when more is taken, a negative code on an error. */
int32_t pm_mel_feed(struct Mel *h, const float *pcm, uintptr_t frames);

int32_t pm_mel_finish(struct Mel *h, struct MelOutput *out);

int32_t pm_mel_free(struct Mel *h);
