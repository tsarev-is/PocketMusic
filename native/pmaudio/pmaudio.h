#include <stdarg.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdlib.h>

typedef struct Analyzer Analyzer;

typedef struct Output {
  uint32_t version;
  double lufs;
  double peak;
  double band_hz;
  const uint8_t *fingerprint;
  uintptr_t length;
  const uint32_t *histogram;
} Output;

struct Analyzer *pm_analyzer_new(uint32_t rate, uint32_t channels);

int32_t pm_feed(struct Analyzer *h, const float *pcm, uintptr_t frames);

int32_t pm_finish(struct Analyzer *h, struct Output *out);

int32_t pm_free(struct Analyzer *h);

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
} Comparison;

struct Analyzer *pm_comparison_new(uint32_t rate, uint32_t channels);

int32_t pm_compare(const struct Analyzer *current, const struct Analyzer *candidate, struct Comparison *out);
