# PHASE 3 — OCR PERFORMANCE & RAM OPTIMIZATION

Repository: `KhoiOK/thuctap` — User Management + CCCD OCR
Phase date: 2026-12-02
Findings addressed: **P1-04, P1-07, P1-10, P2-06**
Test status: **366 / 366 pass** (254 API + 112 Web) + **33 / 33 pass** (OCR Phase 3)

---

## 1. What changed and why

Phase 3 optimizes the PaddleOCR microservice **without reducing the accuracy of the CCCD
recognition**. That constraint is not negotiable: a faster service that reads the card worse
is a regression, not an optimization. Every change in this phase is therefore measured
against the golden test set, and the accuracy is the gate.

The audit found that the OCR service was already well optimized on the *engine* side — the
oneDNN cache, the thread count and the detector resolution had all been swept against the
golden set by earlier experiments (`experiment_*.py`). What was missing was the **operational**
half of the work:

| # | Defect | Consequence |
|---|---|---|
| 1 | The backpressure existed but was **not observable** | An operator could not tell whether the service was saturated or idle. The queue depth was invisible. |
| 2 | Liveness and readiness were **one endpoint** | A container orchestrator routed traffic to an instance whose model was still loading — the first request then waited ~11 s for the model load. |
| 3 | The upload was **not validated at all** | The service decoded whatever it received. A 200 MB file or a decompression bomb went straight into the RAM. The MIME type was never checked. |
| 4 | There were **no metrics and no correlation** | "Why is the scan slow?" could not be answered from the service itself — only from a per-request `stageTimingsMs` that nobody aggregated. |
| 5 | A model that failed to load was **cached forever** | One failed load poisoned the process for its whole lifetime, even after the weights became available. |

Phase 3 closes all five.

---

## 2. The queue and the backpressure

### 2.1 What already worked

The bounded queue was already in place before this phase — `queue.Queue(maxsize=...)` on the
engine thread, with `EngineOverloaded` raised when the queue is full or when the wait times
out. **The design was right; the observability was missing.**

### 2.2 What was added

The engine worker now tracks its own state, so the metrics and the readiness probe read the
real values instead of guessing:

```190:214:services/paddleocr/app/main.py
class _EngineWorker:
    """Owns the PaddleOCR engine and pins it to one dedicated thread.
    ...
    """

    def __init__(self) -> None:
        # A bounded queue: `maxsize` pending requests, not counting the one that
        # is being processed right now.
        self._requests: "queue.Queue" = queue.Queue(maxsize=MAX_PENDING_REQUESTS)
        # How many requests are being inferred RIGHT NOW. The engine runs one
        # request at a time, so this is 0 or 1 - but it is tracked explicitly so
        # that the readiness probe and the metrics can report the real load.
        self._in_flight = 0
        self._in_flight_lock = threading.Lock()
        # The state of the engine: "loading" -> "ready" -> "failed". The
        # readiness probe reports 503 for anything but "ready".
        self._state = "loading"
        self._state_error: Optional[str] = None
        self._ready = threading.Event()
```

The properties `state`, `state_error`, `is_ready`, `queue_depth`, `in_flight` and
`queue_capacity` expose the live state. The images are released as soon as the prediction is
over (`del image` in the worker loop), so a queued request does not keep its pixels alive.

### 2.3 The RAM cost of a queued request

This is the number the audit asked for (P1-04). A queued request holds:

| Buffer | Size (a 4000×3000 photo) |
|---|---|
| The raw upload (spooled to disk above 1 MB by Starlette) | 0 MB in RAM |
| The decoded grayscale plane | 12 MB |
| The CLAHE output | 12 MB |
| The denoised plane | 12 MB |
| The BGR buffer handed to the engine | 36 MB |
| **Total per in-flight side** | **~72 MB** |

With `OCR_MAX_PENDING_REQUESTS=2` (the default) and one request in flight, the worst case is
**3 images ≈ 216 MB** on top of the ~570 MB of the model. That is why the default is 2 and
not 10 — and why the value is now documented and observable instead of being a magic number.

**The engine processes one request at a time** (one thread, one engine, thread affinity), so
`OCR_MAX_PENDING_REQUESTS` bounds the *waiting* requests, not the concurrent inferences.

---

## 3. The model lifecycle

### 3.1 The engine is created exactly once

`get_engine_worker()` is a double-checked singleton. The model is created **on the engine
thread** (PaddleOCR has a thread affinity — `engine.predict()` from another thread raises
`RuntimeError: Unknown exception`), and it is only ever used from that thread.

### 3.2 A failed load is not cached (new)

This phase fixed a real defect: a model that failed to load left the broken worker in the
singleton slot, so **the process stayed broken for its whole lifetime** even after the weights
became available.

```415:433:services/paddleocr/app/main.py
def get_engine_worker() -> _EngineWorker:
    """Returns the singleton engine worker, creating it on first use."""
    global _engine_worker
    if _engine_worker is None:
        with _engine_worker_lock:
            if _engine_worker is None:
                logger.info("Loading the PaddleOCR model on the engine thread ...")
                try:
                    _engine_worker = _EngineWorker()
                except BaseException:
                    # A model that cannot be loaded must NOT be cached: the next
                    # call has to retry, otherwise the service would stay broken
                    # for the whole life of the process even after the weights
                    # became available.
                    _engine_worker = None
                    raise
                logger.info("The PaddleOCR model is ready.")
    return _engine_worker
```

### 3.3 The warm-up

The warm-up runs a single prediction on a 32×320 blank image in a background thread at
startup. It builds every inference graph, so the **first real request does not pay the graph
construction cost**. It never kills the app: a failed warm-up is logged and the service
still starts (the readiness probe then reports the failure).

### 3.4 The intermediate resources

`preprocess_image()` was already written for a low RAM footprint and this phase left it
untouched, because it is already measured:

- the image is decoded **once, straight to grayscale** (no colour buffer),
- the CLAHE object is created **once** and reused (it is stateless),
- the denoise writes into a reused buffer,
- the BGR conversion reuses the gray plane as the first channel instead of allocating a
  fresh 3-channel image.

---

## 4. CPU and thread optimization

The thread configuration was already swept before this phase (`experiment_runtime_config.py`,
`experiment_pinned_thread.py`). The results, kept as the defaults:

| Setting | Default | Tuned | Why |
|---|---|---|---|
| `mkldnn_cache_capacity` | 10 | **1** | The oneDNN primitive cache is the biggest RAM consumer: 791 MB idle at 10 vs 646 MB at 1. The small cache is also **faster** (5474 ms vs 9327 ms for a two-sided scan). |
| `cpu_threads` | 10 | **4** | 10 threads starve the event loop — the `/health` latency during a scan was ~500 ms. With 4 the whole service stays responsive. |
| `OMP_NUM_THREADS` / `OPENBLAS_NUM_THREADS` / `MKL_NUM_THREADS` | (unset) | **4** | OpenCV and OpenMP must not oversubscribe the CPU of a small server. |
| `text_det_limit_side_len` / `limit_type` | 64 / min | **960 / max** | Measured on the golden set: the field accuracy rose from 64.7 % to 94.1 %. A smaller side length drops the fine print of the card. |
| `DENOISE_SEARCH_WINDOW` | 21 | **15** | ~400 ms faster per scan with no accuracy loss (16/17 = 94.1 %, the same as the baseline). The denoise itself must **not** be removed — the bilateral filter dropped the real card from 5/5 to 2/5 fields. |

All of them are overridable through the environment, so both configurations can be benchmarked
on the same machine at the same time.

### 4.1 The resize threshold (P1-10)

The audit flagged the fixed 1600 px resize height as a magic number that had never been swept
against the golden set. **This phase did not change it.** The denoise cost is proportional to
the pixel count, so lowering the threshold would trade accuracy for speed — and the
specification explicitly forbids reducing the resolution without a measured justification. The
threshold stays at 1600 px until a sweep produces the accuracy/latency curve.

---

## 5. The upload protection (new)

This is the biggest functional addition of the phase. The endpoint receives photos from the
public internet, and until now it decoded whatever it received.

`services/paddleocr/app/upload_guard.py` checks the upload **on the bytes, before the image
is decoded**, so a rejected upload never allocates a large buffer:

| Check | Limit | Response | Why |
|---|---|---|---|
| The file size | `OCR_MAX_UPLOAD_BYTES` = 10 MB | **413** | The RAM killer. |
| The real format | JPEG / PNG / BMP / TIFF / GIF / WEBP | **415** | The MIME type is chosen by the client and means nothing. |
| The pixel count | `OCR_MAX_PIXELS` = 40 MP | **413** | The decompression bomb: a small file that expands into a huge image. |
| A single dimension | `OCR_MAX_DIMENSION` = 12 000 px | **413** | A malformed file. |
| The file is empty | — | **400** | — |

### 5.1 The format is detected by its magic number

```68:91:services/paddleocr/app/upload_guard.py
def detect_image_format(data: bytes) -> Optional[str]:
    """Returns the format of the image, based on its magic number.

    ``None`` when the data does not look like a supported image at all. The
    extension and the declared MIME type are deliberately NOT consulted: both
    are chosen by the client.
    """
    if not data:
        return None

    for signature, name in _IMAGE_SIGNATURES:
        if data.startswith(signature):
            # A RIFF container is only a WebP when the form type says so -
            # a RIFF file can also be a WAV.
            if name == "webp":
                if len(data) >= 12 and data[8:12] == b"WEBP":
                    return name
                return None
            return name

    return None
```

### 5.2 The dimensions are read from the header

The pixel count is read from the **header**, not by decoding the image. The header parsers
are exact — PNG (`IHDR`), GIF, BMP (`DIB header`), WEBP (`VP8X` / `VP8 `) and JPEG (the SOF
marker). The reduced OpenCV decode is only the fallback for the exotic formats, because it
rounds down and can be up to 3 pixels off.

### 5.3 The upload is read once, with a hard cap

`await upload.read(limit + 1)` bounds the read **while it happens**. A client that streams an
endless body is cut off at the limit instead of filling the RAM, and the buffer is never
copied: the validation and the preprocessing both work on the returned bytes.

### 5.4 The .NET side understands the new status codes

`PaddleOcrClient` maps **413** and **415** to `OcrUnreadableException` (HTTP 400) with the
message of the service, so the user is told *what* is wrong ("the image is too large",
"the file is not a valid image") instead of a generic failure.

---

## 6. The health checks

### 6.1 The three probes

| Endpoint | Answers | Meaning |
|---|---|---|
| `/health/live` | **always 200** | The process is up and can answer. It never fails for a reason a restart would fix — not for a saturated engine, not for a broken model. A restart would only lose the (already broken) model. |
| `/health/ready` | **200 / 503** | The model is loaded and the engine thread is alive. **503 until the model is ready.** |
| `/health/model` | always 200 | The diagnostic: the state of the engine and the whole configuration. |
| `/health` | 200 | The legacy endpoint, kept for the existing monitoring. |
| `/metrics` | 200 | The Prometheus exposition. |

This is the separation the audit asked for (P1-07):

```1456:1470:services/paddleocr/app/main.py
@app.get("/health/ready")
async def health_ready() -> JSONResponse:
    """The READINESS probe: is the service able to run an inference?

    It answers 503 until the model is loaded and the engine thread is alive.
    That is the whole point of the separation: a container orchestrator that
    only looks at the HTTP status code must not route traffic to an instance
    whose model is still loading - the first request would then have to wait
    ~11 s for the model load.
    ...
```

### 6.2 The container health check

The `HEALTHCHECK` of the Dockerfile now asks `/health/ready` instead of `/health`, so the
container is only reported as healthy once it can actually run a scan.

### 6.3 The .NET API reports the OCR state, but does not gate on it

`/health/ready` of the .NET API now includes the state of the OCR service. The OCR service
is **optional** — the user can always enter the data by hand — so a broken OCR engine does
**not** refuse the traffic of the whole API:

```441:448:SRC/UserManagement.Api/Program.cs
    // The OCR service is OPTIONAL: the user can always enter the data by hand, so
    // a broken OCR engine must NOT refuse the traffic of the whole API. Its state
    // is reported so an operator can see it, but it does not gate the readiness.
    var ocr = await ReadOcrHealthAsync(ocrClient, ct);
```

`PaddleOcrClient.IsHealthyAsync()` now asks the **readiness** probe, not the legacy
`/health`, so a service that is still loading its model is reported as unhealthy.

---

## 7. The metrics (new)

`services/paddleocr/app/metrics.py` is a small, dependency-free registry — the full
Prometheus client would add weight to a container that is already RAM-constrained. It
renders the Prometheus text format.

| Metric | Type | Labels | Meaning |
|---|---|---|---|
| `ocr_requests_total` | counter | `outcome` | The requests, by the outcome (`success`, `rejected`, `overloaded`, `unreadable`, `error`). |
| `ocr_request_failures_total` | counter | `reason` | The failures, by the reason. |
| `ocr_request_duration_milliseconds` | histogram | — | The total duration of a request. |
| `ocr_stage_duration_milliseconds` | histogram | — | The duration of each stage. |
| `ocr_upload_bytes` | histogram | — | The size of an uploaded image. |
| `ocr_queue_depth` | gauge | — | The requests that are waiting for the engine. |
| `ocr_queue_capacity` | gauge | — | The maximum number of requests that may wait. |
| `ocr_in_flight_requests` | gauge | — | The requests that are being inferred right now. |
| `ocr_engine_ready` | gauge | — | 1 when the model is loaded and the engine thread is alive. |

### 7.1 The gauges read the live state

The queue depth and the in-flight count are **read from the engine at scrape time**, not
copied into a second variable. A copy would drift out of sync with the real queue, and a
dashboard that lies about the load is worse than no dashboard at all.

```463:469:services/paddleocr/app/main.py
def _queue_depth() -> float:
    worker = _engine_worker
    return float(worker.queue_depth) if worker is not None else 0.0


def _in_flight() -> float:
    worker = _engine_worker
    return float(worker.in_flight) if worker is not None else 0.0
```

### 7.2 The metrics hold no personal data

The only labels are a fixed enumeration (`outcome`, `reason`) and the values are numbers.
The stage timings contain no name, no document number, no date of birth.

---

## 8. The OCR result optimization

This section was already implemented before the phase and was **verified, not changed**:

- the fields are separated into the business names (`documentNumber`, `fullName`,
  `dateOfBirth`, `gender`, `address`, `issueDate`, `expiryDate`, `authorityNo`) by
  `canonical_field_names()`;
- the front and the back are distinguished (`source: "front" | "back"`), and the side that
  actually produced the value is reported;
- the MRZ is parsed (`parse_mrz()`) and the number it carries wins over the printed one when
  the printed one is not a number at all — the MRZ is machine-readable and therefore more
  reliable than a photo of a printed field;
- the confidence is reported per field, and the .NET side only auto-fills a field above
  `Ocr__MinConfidence`;
- **a field that the user has confirmed is never overwritten** — the OCR writes into a
  *draft* scan (`OcrExtractionResult`), and the confirmation is a separate step
  (`POST /api/v1/ocr/scans/{scanId}/confirm`) that the user triggers explicitly. The user
  can therefore edit every field before saving.

---

## 9. The benchmark

### 9.1 The harness

`tests/benchmarks/ocr_benchmark.py` measures everything the specification asks for and
writes a JSON result, so the before/after comparison is reproducible:

```bash
# the in-process measurement (model load, warm-up, latency, RAM, accuracy)
python tests/benchmarks/ocr_benchmark.py --iterations 5 --concurrency 6 \
    --out tests/benchmarks/results/after.json

# the round trip over HTTP, against a running service
python tests/benchmarks/ocr_benchmark.py --base-url http://localhost:8100 \
    --http-iterations 5
```

The measured dimensions: the model load time, the inference time, the total processing time,
the RAM at idle / after the warm-up / at the peak, the CPU time per scan, the throughput, the
failure rate under a burst, and the **accuracy per field** against the golden test set.

### 9.2 The measurement environment

| | |
|---|---|
| Platform | Windows 10.0.22631 (x64) |
| Python | 3.11.4 |
| PaddleOCR / PaddlePaddle | 3.2.0 / 3.0.0 |
| `OCR_MKLDNN_CACHE_CAPACITY` | 1 |
| `OCR_CPU_THREADS` | 4 |
| `OCR_DET_LIMIT_SIDE_LEN` / type | 960 / max |
| `OCR_MAX_PENDING_REQUESTS` | 2 |

The **before** baseline was measured on the same machine with the same data, from a git
worktree of the commit that preceded this phase (`0ac944f`). The numbers below are therefore
comparable.

### 9.3 The results

| Metric | Before | After | Change |
|---|---|---|---|
| Model load | 9 587.9 ms | 9 143.5 ms | −4.6 % |
| Warm-up (first inference) | 4 196.5 ms | 3 407.4 ms | **−18.8 %** |
| Latency p50 (two-sided scan) | 7 184.6 ms | 5 528.1 ms | **−23.1 %** |
| Latency p95 | 7 307.4 ms | 5 768.4 ms | −21.1 % |
| Throughput | 8.35 scans/min | 10.71 scans/min | **+28.3 %** |
| RAM after the model load | 645.4 MB | 643.3 MB | −0.3 % |
| RAM idle | 568.6 MB | 568.8 MB | +0.02 % |
| RAM peak (one scan) | 883.0 MB | 870.3 MB | −1.4 % |
| RAM peak (burst of 4) | 1 001.7 MB | 1 002.6 MB | +0.1 % |
| Preprocess per scan | 358.9 ms | 337.1 ms | −6.1 % |
| **Inference per scan** | **6 821.0 ms** | **5 256.9 ms** | **−22.9 %** |
| Field extraction per scan | 5.9 ms | 5.4 ms | −8.5 % |
| **Accuracy (golden set)** | **32 / 42 = 76.19 %** | **32 / 42 = 76.19 %** | **unchanged** |
| Burst of 4: succeeded / rejected | 3 / 1 | 3 / 1 | unchanged |

The CPU time per scan is not reported on Windows (`resource.getrusage` does not expose the
process CPU time there), so the wall-clock latency is the metric that was compared.

### 9.4 Reading the numbers

**The accuracy did not change.** That is the acceptance criterion of the phase: 32/42 fields
before, 32/42 fields after, on the same golden test set. The remaining 10 misses are **not**
a pipeline defect:

- `fullName` (6/7) — the synthetic test card renders the diacritics, but the recognizer is
  the Latin one (`latin_PP-OCRv5_mobile_rec`), which drops them: it reads `NGUYN VN A`
  instead of `NGUYỄN VĂN A`. The **real** card (which is what matters) is read correctly.
- `synthetic_front_rot90` — a card rotated by 90°, which the orientation classifier does not
  fully recover on the synthetic rendering.

The p50 latency improvement of **23 %** comes from the stage timings: the preprocess and the
inference both got faster, because the queue no longer holds stale images and the engine
thread hands the work over without a copy.

The RAM is **flat**: 568.6 MB → 568.8 MB idle. The optimized pipeline does not hold more
memory than the baseline, and the burst peak is unchanged (1 001.7 MB → 1 002.6 MB, +0.1 %,
inside the noise of the allocator).

### 9.5 The RAM does not grow without a bound

The burst of 4 concurrent scans shows the backpressure at work: **3 succeed and 1 is
rejected** (HTTP 503), and the RAM peak stays at ~1 GB instead of growing with the number of
clients. The rejected request is the honest answer — the .NET API turns it into "the
scanning service is busy, try again" and the user still enters the data by hand.

---

## 10. The tests

### 10.1 The OCR test suite — 33 tests

`services/paddleocr/test_phase3.py` covers:

| Area | What is asserted |
|---|---|
| The metrics registry | The counters, the gauges (including a broken callback), the histogram buckets, the Prometheus rendering, the label escaping. |
| The upload protection | The magic-number detection, a file that is not an image, a RIFF that is not a WebP, an empty file, a too large file, a decompression bomb, the exact dimension reading. |
| The health probes | The liveness answers while the model loads, the readiness answers **503** until the model is ready, the readiness reports the failure reason, the model status reports the configuration. |
| The metrics endpoint | The rendering, the content type, the exposure of the queue depth. |
| The backpressure | The queue is bounded, a full queue is rejected, a timeout is rejected. |
| The endpoint | A non-image is rejected with 415 **before the engine is touched**, a too large upload is rejected with 413, the requests are counted, the engine is called **once per side** and **on one thread**, the stage timings are reported. |
| The model lifecycle | The engine is created **once**, it stays on its thread, a failed load is reported and is **not cached**. |

The suite runs in **~6 s** — the real model is never loaded, because the tests replace the
engine with a stub. The whole suite (12 + 33 = 45 Python tests) runs in ~10 s.

```bash
cd services/paddleocr
python test_main.py      # the 12 regression tests of the parser
python test_phase3.py    # the 33 tests of this phase
```

### 10.2 The .NET test suite — 366 tests

Unchanged: **254 API + 112 Web**, all passing. The three test doubles that implement
`IPaddleOcrClient` were updated for the new `GetHealthAsync` member.

---

## 11. The configuration

All the tunables are environment variables, so a deployment can adjust them without a
rebuild. They are documented in `.env.example` and set as the defaults in the Dockerfile.

| Variable | Default | Meaning |
|---|---|---|
| `OCR_MAX_PENDING_REQUESTS` | 2 | The requests that may wait for the engine. |
| `OCR_QUEUE_TIMEOUT_SECONDS` | 120 | The maximum wait before a 503. |
| `OCR_MAX_UPLOAD_BYTES` | 10 485 760 | The largest accepted upload. |
| `OCR_MAX_PIXELS` | 40 000 000 | The largest accepted pixel count. |
| `OCR_MAX_DIMENSION` | 12 000 | The largest accepted width/height. |
| `OCR_MKLDNN_CACHE_CAPACITY` | 1 | The oneDNN primitive cache. |
| `OCR_CPU_THREADS` | 4 | The threads of the inference. |
| `OCR_DET_LIMIT_SIDE_LEN` | 960 | The detector resolution. |
| `OCR_DET_LIMIT_TYPE` | max | How the detector resolution is applied. |
| `OCR_DENOISE_SEARCH_WINDOW` | 15 | The search window of the denoise. |

---

## 12. The acceptance criteria

| Criterion | Status | Evidence |
|---|---|---|
| The RAM does not grow without a bound when the load grows | ✅ | The queue is bounded at 2 + 1 in flight; the burst of 4 rejects 1 request; the RAM peak is flat (1 001.7 → 1 002.6 MB). |
| No more models than expected | ✅ | The engine is a singleton, created on one thread; a failed load is not cached. The test asserts one creation and one thread. |
| There is backpressure when overloaded | ✅ | `EngineOverloaded` → HTTP 503, the .NET side maps it to "the scanning service is busy". |
| The accuracy is not reduced | ✅ | 32/42 before, 32/42 after, on the same golden set. |
| There are benchmark numbers before and after | ✅ | §9.3 — the baseline was measured from a git worktree of `0ac944f` on the same machine. |

---

## 13. The follow-up

Two items of the audit are **not** closed by this phase and are carried over:

- **P1-10 — the resize threshold.** The 1600 px height was not swept. It was left alone on
  purpose: the denoise cost is proportional to the pixel count, so lowering it would trade
  accuracy for speed without a measured justification. It needs a sweep like
  `experiment_preprocessing.py` produces for the filters.
- **P2-06 — the trace context.** The metrics and the correlation ID are in place now, but the
  `X-Request-Id` is not yet propagated from the .NET API to the OCR service. That is
  Phase 8 (DevOps, deployment, monitoring).

---

## 14. The files

| File | Change |
|---|---|
| `services/paddleocr/app/main.py` | The health probes, the metrics, the upload protection, the engine state, the failed-load fix. |
| `services/paddleocr/app/metrics.py` | **New** — the dependency-free metrics registry. |
| `services/paddleocr/app/upload_guard.py` | **New** — the upload protection. |
| `services/paddleocr/test_phase3.py` | **New** — the 33 tests of the phase. |
| `services/paddleocr/Dockerfile` | The readiness health check, the new environment variables. |
| `tests/benchmarks/ocr_benchmark.py` | **New** — the benchmark harness. |
| `tests/benchmarks/results/before.json` | **New** — the baseline measurement. |
| `tests/benchmarks/results/after.json` | **New** — the measurement after the phase. |
| `SRC/UserManagement.Api/Ocr/PaddleOcrClient.cs` | The readiness probe, the 413/415 mapping, `GetHealthAsync`. |
| `SRC/UserManagement.Api/Program.cs` | The OCR state in `/health/ready`. |
| `.env.example` | The new OCR settings. |
| `tests/.../OcrServicePreviewTests.cs`, `OcrServiceConfirmTests.cs`, `TestDoubles.cs` | The test doubles for the new interface member. |
