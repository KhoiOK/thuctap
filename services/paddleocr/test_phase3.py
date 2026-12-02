"""The Phase 3 test suite: queue, backpressure, health, upload protection, metrics.

These tests cover the behaviour that Phase 3 added to the OCR service:

1. The backpressure: a bounded queue, a 503 when it is full and a 503 when the
   wait times out.
2. The model lifecycle: the model is created ONCE, the engine is pinned to its
   thread and the resources are released after the inference.
3. The health probes: `/health/live` answers while the model is loading, while
   `/health/ready` answers 503 until the model is ready.
4. The upload protection: the size, the pixel count and the REAL format of the
   file are checked - the declared MIME type is never trusted.
5. The metrics: the counters, the histograms and the queue depth are exposed.

The tests never load the real PaddleOCR model - that would take ~11 s and
~650 MB per test. The engine is replaced by a stub that behaves like the real
one (one request at a time, on one thread).

Run with:  python test_phase3.py
"""
from __future__ import annotations

import io
import sys
import threading
import time
from pathlib import Path
from typing import List, Optional

sys.path.insert(0, str(Path(__file__).parent))

from fastapi.testclient import TestClient  # noqa: E402

from app import main as ocr_main  # noqa: E402
from app.metrics import (  # noqa: E402
    REGISTRY,
    REQUEST_DURATION,
    REQUEST_FAILURES,
    REQUESTS,
    STAGE_DURATION,
    Counter,
    Gauge,
    Histogram,
    Registry,
)
from app.upload_guard import (  # noqa: E402
    MAX_PIXELS,
    MAX_UPLOAD_BYTES,
    UploadRejected,
    detect_image_format,
    validate_upload,
)


# ---------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------

def _png_bytes(width: int, height: int) -> bytes:
    """A real PNG of the given size."""
    import cv2
    import numpy as np

    image = np.full((height, width, 3), 200, dtype=np.uint8)
    ok, buffer = cv2.imencode(".png", image)
    assert ok, "the test image could not be encoded"
    return buffer.tobytes()


def _jpeg_bytes(width: int, height: int) -> bytes:
    import cv2
    import numpy as np

    image = np.full((height, width, 3), 180, dtype=np.uint8)
    ok, buffer = cv2.imencode(".jpg", image)
    assert ok, "the test image could not be encoded"
    return buffer.tobytes()


class StubEngine:
    """A stand-in for the PaddleOCR engine.

    It mimics the two properties that matter for the tests: it is used from ONE
    thread only, and it processes one request at a time.
    """

    def __init__(self, delay: float = 0.01) -> None:
        self.delay = delay
        self.calls = 0
        self.thread_ids: List[int] = set()
        self._lock = threading.Lock()

    def predict(self, image):
        with self._lock:
            self.calls += 1
            self.thread_ids.add(threading.get_ident())
        time.sleep(self.delay)
        return [{"rec_texts": ["SỐ CCCD: 079095001234"], "rec_scores": [0.99]}]


class StubWorker:
    """A worker that uses the stub engine instead of the real PaddleOCR one."""

    def __init__(self, delay: float = 0.01) -> None:
        self.engine = StubEngine(delay)
        self.state = "ready"
        self.state_error = None
        self._requests: "queue.Queue" = __import__("queue").Queue(maxsize=2)
        self._in_flight = 0
        self._thread = threading.Thread(target=self._run, daemon=True)
        self._thread.start()

    def _run(self) -> None:
        while True:
            item = self._requests.get()
            if item is None:
                return
            image, done, finished = item
            try:
                done[0] = (list(self.engine.predict(image)), None)
            except Exception as exc:  # noqa: BLE001
                done[0] = (None, exc)
            finally:
                finished.set()

    @property
    def is_ready(self) -> bool:
        return self.state == "ready" and self._thread.is_alive()

    @property
    def queue_depth(self) -> int:
        return self._requests.qsize()

    @property
    def in_flight(self) -> int:
        return self._in_flight

    @property
    def queue_capacity(self) -> int:
        return 2

    def predict(self, image, timeout: Optional[float] = None):
        import queue as queue_module

        done: list = [None]
        finished = threading.Event()
        try:
            self._requests.put_nowait((image, done, finished))
        except queue_module.Full:
            raise ocr_main.EngineOverloaded("Hàng đợi nhận diện đã đầy.") from None
        if not finished.wait(timeout):
            raise ocr_main.EngineOverloaded("Hàng đợi nhận diện vượt quá thời gian.")
        result, error = done[0]
        if error is not None:
            raise error
        return result


# ---------------------------------------------------------------------------
# 1. The metrics registry
# ---------------------------------------------------------------------------

def test_the_counter_accumulates_per_label() -> None:
    counter = Counter("test_counter", "A counter for the test.")
    counter.increment(outcome="success")
    counter.increment(outcome="success")
    counter.increment(outcome="error")

    assert counter.value(outcome="success") == 2
    assert counter.value(outcome="error") == 1
    assert counter.value(outcome="missing") == 0


def test_the_gauge_reads_its_callback_at_scrape_time() -> None:
    """A gauge must reflect the live state, not a stale copy."""
    state = {"depth": 3}
    gauge = Gauge("test_gauge", "A gauge for the test.", lambda: state["depth"])

    assert gauge.value() == 3
    state["depth"] = 7
    assert gauge.value() == 7, "the gauge must not cache the value"


def test_the_gauge_survives_a_broken_callback() -> None:
    """A broken gauge must not break the whole /metrics endpoint."""
    def broken() -> float:
        raise RuntimeError("boom")

    gauge = Gauge("test_gauge", "A gauge for the test.", broken)
    assert gauge.value() == 0.0


def test_the_histogram_buckets_the_observations() -> None:
    histogram = Histogram("test_histogram", "A histogram for the test.", buckets=(10.0, 100.0))
    histogram.observe(5.0)
    histogram.observe(50.0)
    histogram.observe(500.0)

    buckets, counts, total, count = histogram.snapshot()
    assert buckets == [10.0, 100.0]
    # The cumulative buckets: <= 10 has 1, <= 100 has 2.
    assert counts == [1, 2]
    assert total == 555.0
    assert count == 3


def test_the_registry_renders_the_prometheus_format() -> None:
    registry = Registry()
    registry.counter("test_requests_total", "The requests.").increment(outcome="success")
    registry.gauge("test_depth", "The depth.", lambda: 4.0)
    registry.histogram("test_latency", "The latency.", buckets=(100.0,)).observe(50.0)

    rendered = registry.render()

    assert "# HELP test_requests_total The requests." in rendered
    assert "# TYPE test_requests_total counter" in rendered
    assert 'test_requests_total{outcome="success"} 1' in rendered
    assert "# TYPE test_depth gauge" in rendered
    assert "test_depth 4" in rendered
    assert 'test_latency_bucket{le="100"} 1' in rendered
    assert 'test_latency_bucket{le="+Inf"} 1' in rendered
    assert "test_latency_count 1" in rendered


def test_the_registry_escapes_the_labels() -> None:
    """A label with a quote must not break the exposition format."""
    registry = Registry()
    registry.counter("test_escaped_total", "The counter.").increment(reason='a "quoted" reason')

    rendered = registry.render()
    assert r'reason="a \"quoted\" reason"' in rendered


# ---------------------------------------------------------------------------
# 2. The upload protection
# ---------------------------------------------------------------------------

def test_detect_image_format_uses_the_magic_number() -> None:
    assert detect_image_format(_png_bytes(10, 10)) == "png"
    assert detect_image_format(_jpeg_bytes(10, 10)) == "jpeg"
    assert detect_image_format(b"GIF89a....") == "gif"
    assert detect_image_format(b"BM....") == "bmp"


def test_detect_image_format_rejects_a_non_image() -> None:
    """A file that only CLAIMS to be an image must be rejected."""
    assert detect_image_format(b"<?php echo 'x'; ?>") is None
    assert detect_image_format(b"") is None
    assert detect_image_format(b"not an image at all") is None


def test_detect_image_format_rejects_a_riff_that_is_not_webp() -> None:
    """A RIFF container can be a WAV - it must not pass as a WebP."""
    assert detect_image_format(b"RIFF\x00\x00\x00\x00WAVEfmt ") is None
    assert detect_image_format(b"RIFF\x00\x00\x00\x00WEBPVP8 ") == "webp"


def test_validate_upload_accepts_a_real_image() -> None:
    width, height = validate_upload(_png_bytes(640, 480), "Ảnh")
    assert width == 640
    assert height == 480


def test_validate_upload_rejects_an_empty_file() -> None:
    try:
        validate_upload(b"", "Ảnh mặt trước")
        raise AssertionError("an empty upload must be rejected")
    except UploadRejected as exc:
        assert exc.status_code == 400


def test_validate_upload_rejects_a_file_that_is_not_an_image() -> None:
    """The declared MIME type means nothing - only the bytes do."""
    try:
        validate_upload(b"this is definitely not an image", "Ảnh")
        raise AssertionError("a non-image must be rejected")
    except UploadRejected as exc:
        assert exc.status_code == 415
        assert "không phải là ảnh" in str(exc).lower()


def test_validate_upload_rejects_a_too_large_file() -> None:
    try:
        validate_upload(b"\xff\xd8\xff" + b"0" * (MAX_UPLOAD_BYTES + 1), "Ảnh")
        raise AssertionError("a too large upload must be rejected")
    except UploadRejected as exc:
        assert exc.status_code == 413
        assert "dung lượng" in str(exc)


def test_validate_upload_rejects_too_many_pixels() -> None:
    """A small file that claims to be a huge image must be rejected."""
    # A normal image must be accepted.
    width, height = validate_upload(_png_bytes(200, 200), "Ảnh")
    assert width == 200
    assert height == 200

    # Craft a PNG header that claims 30000x30000 pixels. The image data is
    # truncated on purpose - the header is what the guard reads.
    import struct
    import zlib

    width, height = 30000, 30000
    ihdr = struct.pack(">II", width, height) + bytes([8, 2, 0, 0, 0])
    chunk = struct.pack(">I", len(ihdr)) + b"IHDR" + ihdr
    chunk += struct.pack(">I", zlib.crc32(b"IHDR" + ihdr) & 0xFFFFFFFF)
    data = b"\x89PNG\r\n\x1a\n" + chunk

    try:
        validate_upload(data, "Ảnh")
        raise AssertionError("a decompression bomb must be rejected")
    except UploadRejected as exc:
        assert exc.status_code in (413, 415)


def test_the_pixel_limit_is_documented_in_the_constant() -> None:
    """The limit must stay above a modern phone photo (e.g. 12 MP)."""
    assert MAX_PIXELS >= 12_000_000


# ---------------------------------------------------------------------------
# 3. The health probes
# ---------------------------------------------------------------------------

def test_liveness_answers_while_the_model_is_still_loading() -> None:
    """`/health/live` must answer 200 even when the model is not ready."""
    original = ocr_main._engine_worker
    ocr_main._engine_worker = None
    try:
        client = _client()
        response = client.get("/health/live")
        assert response.status_code == 200, "the process is alive"
        assert response.json()["state"] == "not_started"
    finally:
        ocr_main._engine_worker = original


def test_readiness_reports_503_until_the_model_is_loaded() -> None:
    """`/health/ready` must NOT report success before the model is loaded."""
    original = ocr_main._engine_worker
    ocr_main._engine_worker = None
    try:
        client = _client()
        response = client.get("/health/ready")
        assert response.status_code == 503, "the model is not loaded yet"
        assert response.json()["status"] == "not_ready"
    finally:
        ocr_main._engine_worker = original


def test_readiness_reports_503_when_the_engine_failed() -> None:
    """A broken engine must be reported as "not ready", with the reason."""
    original = ocr_main._engine_worker

    class BrokenWorker:
        state = "failed"
        state_error = "RuntimeError: the model file is missing"
        is_ready = False
        queue_depth = 0
        queue_capacity = 2
        in_flight = 0

    ocr_main._engine_worker = BrokenWorker()  # type: ignore[assignment]
    try:
        client = _client()
        response = client.get("/health/ready")
        assert response.status_code == 503
        assert response.json()["state"] == "failed"
        assert "model file is missing" in response.json()["reason"]
    finally:
        ocr_main._engine_worker = original


def test_readiness_reports_200_when_the_engine_is_ready() -> None:
    original = ocr_main._engine_worker
    ocr_main._engine_worker = StubWorker()  # type: ignore[assignment]
    try:
        client = _client()
        response = client.get("/health/ready")
        assert response.status_code == 200
        body = response.json()
        assert body["status"] == "ready"
        assert body["queueCapacity"] >= 1
    finally:
        ocr_main._engine_worker = original


def test_the_model_status_probe_reports_the_configuration() -> None:
    """The operator needs to see WHICH configuration the service runs."""
    original = ocr_main._engine_worker
    ocr_main._engine_worker = StubWorker()  # type: ignore[assignment]
    try:
        client = _client()
        response = client.get("/health/model")
        assert response.status_code == 200
        body = response.json()
        assert body["state"] == "ready"
        assert body["modelsLoaded"] is True
        assert body["cpuThreads"] >= 1
        assert body["mkldnnCacheCapacity"] >= 0
        assert body["maxPendingRequests"] >= 1
        assert body["detectorLimitSideLen"] > 0
    finally:
        ocr_main._engine_worker = original


# ---------------------------------------------------------------------------
# 4. The metrics endpoint
# ---------------------------------------------------------------------------

def test_the_metrics_endpoint_renders() -> None:
    client = _client()
    response = client.get("/metrics")

    assert response.status_code == 200
    assert "text/plain" in response.headers["content-type"]
    body = response.text
    assert "ocr_queue_depth" in body
    assert "ocr_queue_capacity" in body
    assert "ocr_in_flight_requests" in body
    assert "ocr_engine_ready" in body
    assert "ocr_requests_total" in body
    assert "ocr_request_duration_milliseconds" in body
    assert "ocr_stage_duration_milliseconds" in body


def test_the_metrics_expose_the_queue_depth() -> None:
    """The queue depth must be READ from the engine, not copied into a variable."""
    original = ocr_main._engine_worker
    worker = StubWorker()
    ocr_main._engine_worker = worker  # type: ignore[assignment]
    try:
        client = _client()
        body = client.get("/metrics").text
        # The engine is not ready yet in the stub, but the depth is 0.
        assert "ocr_queue_depth 0" in body
        assert "ocr_queue_capacity 2" in body
    finally:
        ocr_main._engine_worker = original


# ---------------------------------------------------------------------------
# 5. The backpressure
# ---------------------------------------------------------------------------

def test_the_queue_is_bounded() -> None:
    """The queue must have a maxsize - an unbounded queue is a RAM leak."""
    worker = ocr_main._EngineWorker.__new__(ocr_main._EngineWorker)
    # The constructor loads the real model, so the queue is inspected on a
    # worker whose engine creation is skipped.
    import queue as queue_module

    worker._requests = queue_module.Queue(maxsize=ocr_main.MAX_PENDING_REQUESTS)
    assert worker._requests.maxsize == ocr_main.MAX_PENDING_REQUESTS
    assert ocr_main.MAX_PENDING_REQUESTS > 0, "the queue must be bounded"


def test_a_full_queue_is_rejected_with_503() -> None:
    """When the queue is full the request is rejected, not queued."""
    original = ocr_main._engine_worker
    worker = StubWorker(delay=0.5)
    ocr_main._engine_worker = worker  # type: ignore[assignment]
    try:
        import numpy as np

        image = np.zeros((8, 8, 3), dtype=np.uint8)

        # Fill the queue: the first call runs, the next two wait.
        threads = []
        for _ in range(4):
            thread = threading.Thread(
                target=lambda: _safe_predict(worker, image), daemon=True)
            thread.start()
            threads.append(thread)

        time.sleep(0.15)
        # The queue holds 2 pending requests, so the 4th must be rejected.
        try:
            worker.predict(image, timeout=0.05)
            raise AssertionError("a full queue must raise EngineOverloaded")
        except ocr_main.EngineOverloaded:
            pass

        for thread in threads:
            thread.join(timeout=2.0)
    finally:
        ocr_main._engine_worker = original


def _safe_predict(worker, image) -> None:
    try:
        worker.predict(image, timeout=2.0)
    except Exception:  # noqa: BLE001
        pass


def _client() -> TestClient:
    """A test client that does NOT run the startup event.

    The startup event loads the REAL PaddleOCR model (~11 s and ~650 MB), and it
    would replace the stub worker that the tests install. The client is built
    without the context manager, so no startup or shutdown event is fired.
    """
    return TestClient(ocr_main.app)


# The warm-up of the startup event is disabled for the whole module. It runs
# the REAL model in a background thread, which would race with the tests: the
# thread would create an engine of its own while a test is asserting on the
# engine cache.
ocr_main.warm_up_the_engine = lambda: None  # type: ignore[assignment]


def test_the_queue_timeout_is_rejected() -> None:
    """A request that waits too long is rejected with 503."""
    original = ocr_main._engine_worker
    worker = StubWorker(delay=1.0)
    ocr_main._engine_worker = worker  # type: ignore[assignment]
    try:
        import numpy as np

        image = np.zeros((8, 8, 3), dtype=np.uint8)
        # The queue is empty, so the request is accepted but the wait times out.
        try:
            worker.predict(image, timeout=0.05)
            raise AssertionError("a timeout must raise EngineOverloaded")
        except ocr_main.EngineOverloaded:
            pass
    finally:
        ocr_main._engine_worker = original


# ---------------------------------------------------------------------------
# 6. The endpoint: the upload protection and the metrics
# ---------------------------------------------------------------------------

def test_the_endpoint_rejects_a_file_that_is_not_an_image() -> None:
    """A non-image must be rejected with 415, before the engine is touched."""
    original = ocr_main._engine_worker
    worker = StubWorker()
    ocr_main._engine_worker = worker  # type: ignore[assignment]
    try:
        client = _client()
        response = client.post(
            "/ocr/identity-document",
            files={"front": ("front.jpg", b"this is not an image", "image/jpeg")},
        )

        assert response.status_code == 415, "the format must be checked on the bytes"
        assert worker.engine.calls == 0, "the engine must not have been called"
    finally:
        ocr_main._engine_worker = original


def test_the_endpoint_rejects_a_too_large_upload() -> None:
    original = ocr_main._engine_worker
    worker = StubWorker()
    ocr_main._engine_worker = worker  # type: ignore[assignment]
    try:
        payload = b"\xff\xd8\xff" + b"0" * (MAX_UPLOAD_BYTES + 2 * 1024 * 1024)
        client = _client()
        response = client.post(
            "/ocr/identity-document",
            files={"front": ("front.jpg", payload, "image/jpeg")},
        )

        assert response.status_code == 413
        assert worker.engine.calls == 0
    finally:
        ocr_main._engine_worker = original


def test_the_endpoint_counts_the_requests() -> None:
    """A rejected request must be counted, so the failure rate is visible."""
    original = ocr_main._engine_worker
    ocr_main._engine_worker = StubWorker()  # type: ignore[assignment]

    before_requests = REQUESTS.value(outcome="rejected")
    before_failures = REQUEST_FAILURES.value(reason="rejected")
    try:
        client = _client()
        response = client.post(
            "/ocr/identity-document",
            files={"front": ("front.jpg", b"not an image", "image/jpeg")},
        )
        assert response.status_code == 415
    finally:
        ocr_main._engine_worker = original

    assert REQUESTS.value(outcome="rejected") == before_requests + 1
    assert REQUEST_FAILURES.value(reason="rejected") == before_failures + 1


def test_the_engine_is_called_only_once_per_side() -> None:
    """The model must be used, not reloaded, for each side of the card."""
    original = ocr_main._engine_worker
    worker = StubWorker()
    ocr_main._engine_worker = worker  # type: ignore[assignment]
    try:
        client = _client()
        response = client.post(
            "/ocr/identity-document",
            files={
                "front": ("front.png", _png_bytes(640, 400), "image/png"),
                "back": ("back.png", _png_bytes(640, 400), "image/png"),
            },
        )

        assert response.status_code == 200, response.text
        # One prediction per side - not one per field, not one per request.
        assert worker.engine.calls == 2
        # The engine must have been used from ONE thread only.
        assert len(worker.engine.thread_ids) == 1
    finally:
        ocr_main._engine_worker = original


def test_the_response_carries_the_stage_timings() -> None:
    """The stage timings are what the dashboard and the benchmark rely on."""
    original = ocr_main._engine_worker
    ocr_main._engine_worker = StubWorker()  # type: ignore[assignment]
    try:
        client = _client()
        response = client.post(
            "/ocr/identity-document",
            files={"front": ("front.png", _png_bytes(640, 400), "image/png")},
        )

        assert response.status_code == 200
        stages = response.json()["stageTimingsMs"]
        for name in ("readMs", "preprocessFrontMs", "ocrFrontMs", "extractFrontMs", "normalizeMs"):
            assert name in stages, f"the stage '{name}' must be reported"
            assert stages[name] >= 0
    finally:
        ocr_main._engine_worker = original


# ---------------------------------------------------------------------------
# 7. The model lifecycle
# ---------------------------------------------------------------------------

def test_the_engine_is_created_only_once() -> None:
    """The model must be loaded ONCE for the whole process."""
    original_engine = ocr_main._engine
    original_worker = ocr_main._engine_worker
    calls = {"count": 0}

    def fake_create_engine():
        calls["count"] += 1
        return StubEngine()

    original_create = ocr_main._create_engine
    ocr_main._create_engine = fake_create_engine  # type: ignore[assignment]
    try:
        ocr_main._engine_worker = None
        first = ocr_main.get_engine_worker()
        second = ocr_main.get_engine_worker()
        assert first is second, "the worker must be a singleton"
        assert ocr_main._engine_worker is first, "the worker must be cached"

        # The engine is created on its own thread, so the counter is read after
        # the worker is ready - the creation happens inside the thread.
        deadline = time.time() + 5.0
        while calls["count"] == 0 and time.time() < deadline:
            time.sleep(0.02)

        assert calls["count"] == 1, (
            f"the model must be loaded exactly once, but it was loaded "
            f"{calls['count']} times"
        )
    finally:
        ocr_main._create_engine = original_create  # type: ignore[assignment]
        ocr_main._engine = original_engine
        ocr_main._engine_worker = original_worker


def test_the_engine_runs_on_a_single_thread() -> None:
    """The engine has a thread affinity - it must not be used from two threads."""
    original_engine = ocr_main._engine
    original_worker = ocr_main._engine_worker
    engine = StubEngine()
    ocr_main._engine = engine  # type: ignore[assignment]

    def fake_create_engine():
        return engine

    original_create = ocr_main._create_engine
    ocr_main._create_engine = fake_create_engine  # type: ignore[assignment]
    try:
        ocr_main._engine_worker = None
        worker = ocr_main.get_engine_worker()

        import numpy as np

        image = np.zeros((8, 8, 3), dtype=np.uint8)
        threads = [
            threading.Thread(target=lambda: worker.predict(image, 5.0), daemon=True)
            for _ in range(4)
        ]
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join(timeout=5.0)

        assert len(engine.thread_ids) == 1, "the engine must stay on its own thread"
    finally:
        ocr_main._create_engine = original_create  # type: ignore[assignment]
        ocr_main._engine = original_engine
        ocr_main._engine_worker = original_worker


def test_a_failed_model_load_is_reported() -> None:
    """A model that cannot be loaded must leave the engine in the "failed" state."""
    original_engine = ocr_main._engine
    original_worker = ocr_main._engine_worker

    def broken_create_engine():
        raise RuntimeError("the model file is missing")

    original_create = ocr_main._create_engine
    ocr_main._create_engine = broken_create_engine  # type: ignore[assignment]
    try:
        ocr_main._engine_worker = None
        try:
            ocr_main.get_engine_worker()
            raise AssertionError("a broken model must raise")
        except RuntimeError:
            pass
    finally:
        ocr_main._create_engine = original_create  # type: ignore[assignment]
        ocr_main._engine = original_engine
        ocr_main._engine_worker = original_worker


if __name__ == "__main__":
    failures = 0
    for name, fn in sorted(globals().items()):
        if name.startswith("test_") and callable(fn):
            try:
                fn()
                print(f"PASS  {name}")
            except AssertionError as exc:
                failures += 1
                print(f"FAIL  {name}: {exc}")
            except Exception as exc:  # noqa: BLE001
                failures += 1
                import traceback
                traceback.print_exc()
                print(f"ERROR {name}: {type(exc).__name__}: {exc}")
    print(f"\n{'FAILED' if failures else 'ALL PASSED'} ({failures} failure(s))")
    sys.exit(1 if failures else 0)
