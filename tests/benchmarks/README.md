# The benchmark suite

The benchmarks of the OCR pipeline. They measure what `promts.md` (§"OCR Benchmark")
requires: the model load time, the inference time, the total processing time, the RAM at
idle / after the warm-up / at the peak, the CPU load, the throughput, the failure rate and
the **accuracy per field of the CCCD**.

## The harness

```bash
# The in-process measurement (model load, warm-up, latency, RAM, accuracy).
python tests/benchmarks/ocr_benchmark.py --iterations 5 --concurrency 6 \
    --out tests/benchmarks/results/after.json

# The round trip over HTTP, against a running service.
#   docker compose up -d paddleocr
python tests/benchmarks/ocr_benchmark.py --base-url http://localhost:8100 \
    --http-iterations 5 --out tests/benchmarks/results/http.json
```

The script prints the report and writes it as JSON, so a before/after comparison is
reproducible and reviewable.

## The data

The images come from `services/paddleocr/testdata` — the synthetic cards and the real card
the service was developed against. The expected values are in `testdata/golden.json`. The
test data is **not** committed (it is git-ignored) because the real card is a photograph of
an identity document.

To recreate it:

```bash
cd services/paddleocr
python build_testset.py       # the synthetic cards
```

## The results

| File | What it is |
|---|---|
| `results/before.json` | The baseline, measured on the commit that preceded Phase 3 (`0ac944f`), from a git worktree, on the same machine. |
| `results/after.json` | The measurement after Phase 3. |

Both files hold the same structure, so they can be diffed directly. The comparison and its
interpretation are in `docs/PHASE-3-OCR-OPTIMIZATION.md` §9.

## The accuracy

The accuracy is the **gate**, not the latency: an optimization that makes the service faster
but the recognition worse is a regression. The measurement pairs a FRONT image with its BACK
image, because half of the fields of a CCCD are printed on the back side — a per-image
measurement would report a false loss of accuracy.

The remaining misses are a property of the test data, not of the pipeline: the recognizer is
the Latin one (`latin_PP-OCRv5_mobile_rec`), which drops the diacritics of the synthetic
card, while the **real** card is read correctly.
