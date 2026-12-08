"""A tiny, dependency-free metrics registry for the OCR service.

The service has to expose its operational state to the orchestrator and to the
dashboard, but pulling in the full Prometheus client would add weight to a
container that is already RAM-constrained (Phase 3). The metric set is fixed and
small, so a small registry is enough.

Everything here is thread-safe: the engine worker thread, the FastAPI thread
pool and the event loop all write to the same registry.

The registry NEVER holds personal data. The labels are a fixed enumeration
(``status``, ``side``, ``stage``) and the values are numbers.
"""

from __future__ import annotations

import threading
import time
from typing import Callable, Dict, Iterable, List, Optional, Tuple

# The buckets of every latency histogram, in milliseconds. They span the range
# that was measured on the reference machine: a warm two-sided scan takes ~5-8 s,
# a cold one ~12 s (the model load is not part of the histogram).
DEFAULT_BUCKETS: Tuple[float, ...] = (
    50.0, 100.0, 250.0, 500.0, 1000.0, 2000.0, 4000.0,
    8000.0, 16000.0, 32000.0, 60000.0,
)


class Counter:
    """A monotonically increasing counter, partitioned by a fixed set of labels."""

    def __init__(self, name: str, help_text: str) -> None:
        self.name = name
        self.help_text = help_text
        self._values: Dict[Tuple[str, ...], float] = {}
        self._lock = threading.Lock()

    def increment(self, amount: float = 1.0, **labels: str) -> None:
        key = _label_key(labels)
        with self._lock:
            self._values[key] = self._values.get(key, 0.0) + amount

    def value(self, **labels: str) -> float:
        key = _label_key(labels)
        with self._lock:
            return self._values.get(key, 0.0)

    def snapshot(self) -> Dict[Tuple[str, ...], float]:
        with self._lock:
            return dict(self._values)


class Gauge:
    """A value that can go up and down.

    A gauge may be a plain number that the code sets, or a callback that is
    read at scrape time. The callback form is used for the queue depth and the
    engine state: those are owned by the engine thread and must not be
    duplicated into a second variable that could drift out of sync.
    """

    def __init__(
        self,
        name: str,
        help_text: str,
        callback: Optional[Callable[[], float]] = None,
    ) -> None:
        self.name = name
        self.help_text = help_text
        self._callback = callback
        self._value = 0.0
        self._lock = threading.Lock()

    def set(self, value: float) -> None:
        with self._lock:
            self._value = float(value)

    def value(self) -> float:
        if self._callback is not None:
            try:
                return float(self._callback())
            except Exception:  # noqa: BLE001 - a broken gauge must not break /metrics
                return 0.0
        with self._lock:
            return self._value


class Histogram:
    """A cumulative histogram with a fixed set of buckets."""

    def __init__(
        self,
        name: str,
        help_text: str,
        buckets: Iterable[float] = DEFAULT_BUCKETS,
    ) -> None:
        self.name = name
        self.help_text = help_text
        self._buckets = sorted(float(bucket) for bucket in buckets)
        self._counts = [0] * len(self._buckets)
        self._sum = 0.0
        self._count = 0
        self._lock = threading.Lock()

    def observe(self, value: float) -> None:
        with self._lock:
            self._sum += float(value)
            self._count += 1
            for index, upper in enumerate(self._buckets):
                if value <= upper:
                    self._counts[index] += 1

    def snapshot(self) -> Tuple[List[float], List[int], float, int]:
        with self._lock:
            return list(self._buckets), list(self._counts), self._sum, self._count


def _label_key(labels: Dict[str, str]) -> Tuple[str, ...]:
    """The stable key of a label set (the labels are sorted by name)."""
    return tuple(sorted((str(key), str(value)) for key, value in labels.items()))


def _render_labels(key: Tuple[str, ...]) -> str:
    if not key:
        return ""
    inner = ",".join(f'{name}="{_escape(value)}"' for name, value in key)
    return "{" + inner + "}"


def _escape(value: str) -> str:
    return value.replace("\\", "\\\\").replace('"', '\\"').replace("\n", "\\n")


class Registry:
    """The metric registry of the service."""

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._counters: Dict[str, Counter] = {}
        self._gauges: Dict[str, Gauge] = {}
        self._histograms: Dict[str, Histogram] = {}

    def counter(self, name: str, help_text: str) -> Counter:
        with self._lock:
            existing = self._counters.get(name)
            if existing is None:
                existing = Counter(name, help_text)
                self._counters[name] = existing
            return existing

    def gauge(
        self,
        name: str,
        help_text: str,
        callback: Optional[Callable[[], float]] = None,
    ) -> Gauge:
        with self._lock:
            existing = self._gauges.get(name)
            if existing is None:
                existing = Gauge(name, help_text, callback)
                self._gauges[name] = existing
            return existing

    def histogram(
        self,
        name: str,
        help_text: str,
        buckets: Iterable[float] = DEFAULT_BUCKETS,
    ) -> Histogram:
        with self._lock:
            existing = self._histograms.get(name)
            if existing is None:
                existing = Histogram(name, help_text, buckets)
                self._histograms[name] = existing
            return existing

    def render(self) -> str:
        """Renders the registry in the Prometheus text exposition format."""
        lines: List[str] = []

        with self._lock:
            counters = list(self._counters.values())
            gauges = list(self._gauges.values())
            histograms = list(self._histograms.values())

        for counter in counters:
            lines.append(f"# HELP {counter.name} {counter.help_text}")
            lines.append(f"# TYPE {counter.name} counter")
            snapshot = counter.snapshot()
            if not snapshot:
                lines.append(f"{counter.name} 0")
            for key, value in sorted(snapshot.items()):
                lines.append(f"{counter.name}{_render_labels(key)} {value}")

        for gauge in gauges:
            lines.append(f"# HELP {gauge.name} {gauge.help_text}")
            lines.append(f"# TYPE {gauge.name} gauge")
            lines.append(f"{gauge.name} {gauge.value():g}")

        for histogram in histograms:
            lines.append(f"# HELP {histogram.name} {histogram.help_text}")
            lines.append(f"# TYPE {histogram.name} histogram")
            buckets, counts, total, count = histogram.snapshot()
            for upper, bucket_count in zip(buckets, counts):
                lines.append(f'{histogram.name}_bucket{{le="{upper:g}"}} {bucket_count}')
            # The +Inf bucket holds every observation, so it is the total count.
            lines.append(f'{histogram.name}_bucket{{le="+Inf"}} {count}')
            lines.append(f"{histogram.name}_sum {total:g}")
            lines.append(f"{histogram.name}_count {count}")

        lines.append("")  # the format requires a trailing newline
        return "\n".join(lines)


# The registry of the service. It is created at import time so that every module
# can reach it without a circular import.
REGISTRY = Registry()

# The counters.
REQUESTS = REGISTRY.counter(
    "ocr_requests_total",
    "Total number of OCR requests, by the outcome of the request.",
)
REQUEST_FAILURES = REGISTRY.counter(
    "ocr_request_failures_total",
    "Total number of OCR requests that ended in an error, by the reason.",
)
STAGE_DURATION = REGISTRY.histogram(
    "ocr_stage_duration_milliseconds",
    "Duration of each stage of the OCR pipeline, in milliseconds.",
)
REQUEST_DURATION = REGISTRY.histogram(
    "ocr_request_duration_milliseconds",
    "Total duration of an OCR request, in milliseconds.",
)
IMAGE_BYTES = REGISTRY.histogram(
    "ocr_upload_bytes",
    "Size of an uploaded image, in bytes.",
)
# The quality of the photos, by level (Phase 9, F-02).
#
# The label is the closed enumeration of the levels - "good", "acceptable",
# "poor", "unusable" - so the metric has a bounded number of time series.
#
# This counter is a BUSINESS number, not a technical one: the ratio of poor
# scans says how well the organisation photographs the cards, and it is the
# only way to know whether the users need a better guide.
QUALITY_SCANS = REGISTRY.counter(
    "ocr_image_quality_total",
    "Total number of scans, by the quality level of the photo.",
)
QUALITY_SCORE = REGISTRY.histogram(
    "ocr_image_quality_score",
    "The quality score of the scanned photos, between 0 and 1.",
)


class Timer:
    """Measures a stage and reports it to the histogram.

    It is used as a context manager so that a stage is reported even when it
    raises - a failed stage is exactly the one an operator wants to see.
    """

    def __init__(self, stage: str, histogram: Histogram = STAGE_DURATION) -> None:
        self._stage = stage
        self._histogram = histogram
        self._started = 0.0
        self.elapsed_ms = 0.0

    def __enter__(self) -> "Timer":
        self._started = time.perf_counter()
        return self

    def __exit__(self, exc_type, exc, traceback) -> bool:
        self.elapsed_ms = (time.perf_counter() - self._started) * 1000.0
        self._histogram.observe(self.elapsed_ms)
        return False
