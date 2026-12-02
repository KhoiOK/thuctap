"""The Phase 3 benchmark suite for the OCR pipeline.

The suite measures what Phase 3 has to prove (see `promts.md` §"OCR Benchmark"):

- the model load time,
- the inference time and the total processing time,
- the RAM at idle, after the warm-up and at the peak,
- the CPU load and the throughput,
- the failure rate under a burst,
- the ACCURACY per field of the CCCD (the golden test set).

The results are written as JSON so that the before/after comparison of the
report is reproducible:

    python tests/benchmarks/ocr_benchmark.py --out tests/benchmarks/results/after.json

The benchmark NEVER prints personal data: it prints timings, pixel counts and
the accuracy per field. The golden values themselves stay in the test data.

The images come from `services/paddleocr/testdata` - the synthetic cards and
the real card that the service was developed against.
"""
from __future__ import annotations

import argparse
import gc
import json
import os
import platform
import statistics
import subprocess
import sys
import threading
import time
from pathlib import Path
from typing import Dict, List, Optional, Tuple

REPO_ROOT = Path(__file__).resolve().parents[2]
OCR_ROOT = REPO_ROOT / "services" / "paddleocr"
TESTDATA = OCR_ROOT / "testdata"

sys.path.insert(0, str(OCR_ROOT))

MB = 1024.0 * 1024.0


# ---------------------------------------------------------------------------
# The environment
# ---------------------------------------------------------------------------

def _read_rss() -> Optional[int]:
    """The resident set size of this process, in bytes."""
    try:
        with open("/proc/self/status", "r", encoding="utf-8") as handle:
            for line in handle:
                if line.startswith("VmRSS:"):
                    return int(line.split()[1]) * 1024
    except OSError:
        pass

    try:
        import psutil  # type: ignore
        return psutil.Process().memory_info().rss
    except ImportError:
        pass

    try:
        import resource
        usage = resource.getrusage(resource.RUSAGE_SELF).ru_maxrss
        # ru_maxrss is in kilobytes on Linux and in bytes on macOS.
        return usage * 1024 if sys.platform == "darwin" else usage * 1024
    except ImportError:
        return None


def _cpu_times() -> Tuple[float, float]:
    """The (user, system) CPU time of this process, in seconds."""
    try:
        import resource
        usage = resource.getrusage(resource.RUSAGE_SELF)
        return usage.ru_utime, usage.ru_stime
    except ImportError:
        return 0.0, 0.0


def _environment() -> Dict[str, object]:
    """The environment of the measurement, so a result can be reproduced."""
    return {
        "platform": platform.platform(),
        "python": platform.python_version(),
        "cpuCount": os.cpu_count(),
        "mkldnnCacheCapacity": os.environ.get("OCR_MKLDNN_CACHE_CAPACITY", "1"),
        "cpuThreads": os.environ.get("OCR_CPU_THREADS", "4"),
        "detectorLimitSideLen": os.environ.get("OCR_DET_LIMIT_SIDE_LEN", "960"),
        "detectorLimitType": os.environ.get("OCR_DET_LIMIT_TYPE", "max"),
        "maxPendingRequests": os.environ.get("OCR_MAX_PENDING_REQUESTS", "2"),
        "queueTimeoutSeconds": os.environ.get("OCR_QUEUE_TIMEOUT_SECONDS", "120"),
    }


class RamSampler:
    """Samples the RSS in a background thread, so the peak is seen."""

    def __init__(self, interval: float = 0.02) -> None:
        self._interval = interval
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._run, name="ram-sampler", daemon=True)
        self._peak = _read_rss() or 0
        self._thread.start()

    def _run(self) -> None:
        while not self._stop.is_set():
            current = _read_rss()
            if current and current > self._peak:
                self._peak = current
            self._stop.wait(self._interval)

    def peak(self) -> int:
        self._stop.set()
        self._thread.join(timeout=1.0)
        return self._peak


# ---------------------------------------------------------------------------
# The accuracy measurement
# ---------------------------------------------------------------------------

def _normalize(value: Optional[str]) -> str:
    """The comparison form of a field value.

    The comparison is diacritic-free and case-free, because the OCR of a
    photo drops the diacritics on a bad day and that is NOT an accuracy loss
    of the pipeline - it is the nature of the OCR.
    """
    import unicodedata

    if not value:
        return ""

    text = unicodedata.normalize("NFD", value)
    without_marks = "".join(
        character for character in text if unicodedata.category(character) != "Mn")
    without_marks = without_marks.replace("đ", "d").replace("Đ", "D")
    return " ".join("".join(
        character if character.isalnum() else " " for character in without_marks.lower()
    ).split())


def measure_accuracy() -> Dict[str, object]:
    """Measures the accuracy per field against the golden test set.

    The result is the safety net of every optimization: a change that makes the
    service faster but the recognition worse is rejected.

    The cases pair a FRONT image with its BACK image, because half of the
    fields of a CCCD are printed on the back side (the issue date, the expiry
    date). A per-image measurement would report a false loss of accuracy.
    """
    from app.main import (  # noqa: PLC0415
        BACK_LABELS,
        FRONT_LABELS,
        _build_lines,
        canonical_field_names,
        extract_lines,
        find_fields,
        find_fields_geo,
        get_engine,
        parse_mrz,
        preprocess_image,
    )

    golden_path = TESTDATA / "golden.json"
    if not golden_path.exists():
        return {"skipped": "the golden test set is not available"}

    golden = json.loads(golden_path.read_text(encoding="utf-8"))
    engine = get_engine()

    # (the label, the front image, the back image, the golden values).
    cases: List[Tuple[str, str, str, Dict[str, str]]] = [
        ("synthetic_front", "synthetic_front.jpg", "synthetic_back.jpg",
         {**golden.get("synthetic_front", {}), **golden.get("synthetic_back", {})}),
        ("synthetic_front_rot90", "synthetic_front_rot90.jpg", "synthetic_back.jpg",
         {**golden.get("synthetic_front_rot90", {}), **golden.get("synthetic_back", {})}),
        ("synthetic_front_rot15", "synthetic_front_rot15.jpg", "synthetic_back.jpg",
         {**golden.get("synthetic_front_rot15", {}), **golden.get("synthetic_back", {})}),
        ("synthetic_front_dark", "synthetic_front_dark.jpg", "synthetic_back.jpg",
         {**golden.get("synthetic_front_dark", {}), **golden.get("synthetic_back", {})}),
        ("synthetic_front_blur", "synthetic_front_blur.jpg", "synthetic_back.jpg",
         {**golden.get("synthetic_front_blur", {}), **golden.get("synthetic_back", {})}),
        ("synthetic_front_small", "synthetic_front_small.jpg", "synthetic_back.jpg",
         {**golden.get("synthetic_front_small", {}), **golden.get("synthetic_back", {})}),
        ("real", "real_front.jpg", "real_back.jpg",
         {**golden.get("real_front", {}), **golden.get("real_back", {})}),
    ]

    per_case: Dict[str, Dict[str, object]] = {}
    per_field: Dict[str, Dict[str, int]] = {}
    total_expected = 0
    total_correct = 0

    for label, front_name, back_name, expected in cases:
        front = TESTDATA / front_name
        back = TESTDATA / back_name
        if not front.exists():
            continue

        front_result = list(engine.predict(preprocess_image(front.read_bytes())))
        front_lines, _ = extract_lines(front_result)
        front_fields = find_fields_geo(_build_lines(front_result), FRONT_LABELS, "front")
        if not front_fields:
            front_fields = find_fields(front_lines, FRONT_LABELS, "front")

        back_fields: Dict = {}
        mrz: Dict = {}
        if back.exists():
            back_result = list(engine.predict(preprocess_image(back.read_bytes())))
            back_lines, _ = extract_lines(back_result)
            back_fields = find_fields_geo(_build_lines(back_result), BACK_LABELS, "back")
            if not back_fields:
                back_fields = find_fields(back_lines, BACK_LABELS, "back")
            printed = ""
            for key in ("socccd", "sochungminh", "socmnd", "so"):
                candidate = front_fields.get(key)
                if candidate and candidate.value:
                    printed = candidate.value
                    break
            mrz = parse_mrz(back_lines, printed)

        canonical = canonical_field_names({**front_fields, **back_fields})

        correct = 0
        field_results: Dict[str, bool] = {}
        for field, want in expected.items():
            got = canonical.get(field)
            got_value = got.value if got else None
            is_correct = _normalize(got_value) == _normalize(want)
            field_results[field] = is_correct
            per_field.setdefault(field, {"expected": 0, "correct": 0})
            per_field[field]["expected"] += 1
            total_expected += 1
            if is_correct:
                correct += 1
                total_correct += 1
                per_field[field]["correct"] += 1

        per_case[label] = {
            "correct": correct,
            "expected": len(expected),
            "fields": field_results,
        }

    return {
        "cases": per_case,
        "perField": per_field,
        "totalExpected": total_expected,
        "totalCorrect": total_correct,
        "accuracy": round(total_correct / total_expected, 4) if total_expected else 0.0,
    }


# ---------------------------------------------------------------------------
# The latency measurement
# ---------------------------------------------------------------------------

def measure_latency(front: Path, back: Optional[Path], iterations: int) -> Dict[str, object]:
    """Measures the load, the warm-up and the per-iteration latency."""
    from app.main import (  # noqa: PLC0415
        _build_lines,
        canonical_field_names,
        extract_lines,
        find_fields,
        find_fields_geo,
        get_engine,
        preprocess_image,
        BACK_LABELS,
        FRONT_LABELS,
    )

    result: Dict[str, object] = {}

    # ---- the model load ----
    load_started = time.perf_counter()
    engine = get_engine()
    load_ms = (time.perf_counter() - load_started) * 1000.0
    result["modelLoadMs"] = round(load_ms, 1)
    gc.collect()
    result["rssAfterLoadMb"] = round((_read_rss() or 0) / MB, 1)

    front_bytes = front.read_bytes()
    back_bytes = back.read_bytes() if back is not None else b""

    # ---- the warm-up (the first inference) ----
    warm_started = time.perf_counter()
    list(engine.predict(preprocess_image(front_bytes)))
    result["warmupMs"] = round((time.perf_counter() - warm_started) * 1000.0, 1)

    time.sleep(0.5)
    gc.collect()
    result["rssIdleMb"] = round((_read_rss() or 0) / MB, 1)

    # ---- the steady state ----
    per_iteration: List[Dict[str, float]] = []
    sampler = RamSampler()

    for _ in range(iterations):
        iteration_started = time.perf_counter()
        user_before, system_before = _cpu_times()

        preprocess_started = time.perf_counter()
        front_image = preprocess_image(front_bytes)
        preprocess_ms = (time.perf_counter() - preprocess_started) * 1000.0

        ocr_started = time.perf_counter()
        front_result = list(engine.predict(front_image))
        ocr_ms = (time.perf_counter() - ocr_started) * 1000.0

        back_ms = 0.0
        back_result = None
        if back_bytes:
            preprocess_started = time.perf_counter()
            back_image = preprocess_image(back_bytes)
            preprocess_ms += (time.perf_counter() - preprocess_started) * 1000.0

            ocr_started = time.perf_counter()
            back_result = list(engine.predict(back_image))
            back_ms = (time.perf_counter() - ocr_started) * 1000.0

        extract_started = time.perf_counter()
        front_lines, _ = extract_lines(front_result)
        front_geo = _build_lines(front_result)
        front_fields = find_fields_geo(front_geo, FRONT_LABELS, "front")
        if not front_fields:
            front_fields = find_fields(front_lines, FRONT_LABELS, "front")
        if back_result is not None:
            back_lines, _ = extract_lines(back_result)
            back_geo = _build_lines(back_result)
            back_fields = find_fields_geo(back_geo, BACK_LABELS, "back")
            if not back_fields:
                back_fields = find_fields(back_lines, BACK_LABELS, "back")
            canonical_field_names({**front_fields, **back_fields})
        else:
            canonical_field_names(front_fields)
        extract_ms = (time.perf_counter() - extract_started) * 1000.0

        total_ms = (time.perf_counter() - iteration_started) * 1000.0
        user_after, system_after = _cpu_times()
        cpu_ms = ((user_after - user_before) + (system_after - system_before)) * 1000.0

        per_iteration.append({
            "totalMs": total_ms,
            "preprocessMs": preprocess_ms,
            "ocrMs": ocr_ms + back_ms,
            "extractMs": extract_ms,
            "cpuMs": cpu_ms,
        })

    result["rssPeakMb"] = round(sampler.peak() / MB, 1)

    totals = [item["totalMs"] for item in per_iteration]
    cpus = [item["cpuMs"] for item in per_iteration]
    result["iterations"] = iterations
    result["latencyMs"] = {
        "min": round(min(totals), 1),
        "p50": round(statistics.median(totals), 1),
        "p95": round(_percentile(totals, 95), 1),
        "max": round(max(totals), 1),
        "mean": round(statistics.mean(totals), 1),
    }
    result["stagesMs"] = {
        "preprocessMean": round(statistics.mean([i["preprocessMs"] for i in per_iteration]), 1),
        "ocrMean": round(statistics.mean([i["ocrMs"] for i in per_iteration]), 1),
        "extractMean": round(statistics.mean([i["extractMs"] for i in per_iteration]), 1),
    }
    # The CPU time is the real cost of a scan: the wall clock includes the
    # periods where the process was waiting.
    result["cpuPerScanMs"] = round(statistics.mean(cpus), 1)
    result["throughputPerMinute"] = round(60_000.0 / statistics.mean(totals), 2)

    gc.collect()
    time.sleep(0.5)
    result["rssAfterLoadMb"] = round((_read_rss() or 0) / MB, 1)

    return result


def _percentile(values: List[float], pct: float) -> float:
    if not values:
        return 0.0
    ordered = sorted(values)
    index = min(len(ordered) - 1, int(round((pct / 100.0) * len(ordered) + 0.5)) - 1)
    return ordered[max(0, index)]


# ---------------------------------------------------------------------------
# The concurrency measurement
# ---------------------------------------------------------------------------

def measure_concurrency(front: Path, back: Optional[Path], clients: int) -> Dict[str, object]:
    """Measures the behaviour under a burst of concurrent scans.

    The service must NOT let the RAM grow without a bound: the backpressure has
    to reject the requests that do not fit, and the failure rate has to be
    visible.
    """
    import numpy as np
    from app.main import EngineOverloaded, get_engine_worker  # noqa: PLC0415

    worker = get_engine_worker()
    front_bytes = front.read_bytes()
    back_bytes = back.read_bytes() if back is not None else b""

    from app.main import preprocess_image  # noqa: PLC0415

    front_image = preprocess_image(front_bytes)
    back_image = preprocess_image(back_bytes) if back_bytes else None

    results: List[str] = []
    lock = threading.Lock()
    latencies: List[float] = []

    def scan() -> None:
        started = time.perf_counter()
        try:
            worker.predict(front_image, timeout=30.0)
            if back_image is not None:
                worker.predict(back_image, timeout=30.0)
            outcome = "success"
        except EngineOverloaded:
            outcome = "rejected"
        except Exception:  # noqa: BLE001
            outcome = "error"
        with lock:
            results.append(outcome)
            latencies.append((time.perf_counter() - started) * 1000.0)

    sampler = RamSampler()
    threads = [
        threading.Thread(target=scan, daemon=True) for _ in range(clients)
    ]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join(timeout=120.0)

    succeeded = results.count("success")
    rejected = results.count("rejected")
    failed = results.count("error")

    # `queue_capacity` was added in Phase 3 - the baseline does not have it.
    capacity = getattr(worker, "queue_capacity", None)
    if capacity is None:
        capacity = getattr(worker, "_requests", None)
        capacity = getattr(capacity, "maxsize", None)

    return {
        "clients": clients,
        "succeeded": succeeded,
        "rejected": rejected,
        "failed": failed,
        "failureRate": round((rejected + failed) / clients, 4) if clients else 0.0,
        "latencyP50Ms": round(statistics.median(latencies), 1) if latencies else 0.0,
        "latencyMaxMs": round(max(latencies), 1) if latencies else 0.0,
        "rssPeakMb": round(sampler.peak() / MB, 1),
        "queueCapacity": capacity,
    }


# ---------------------------------------------------------------------------
# The HTTP benchmark (against a running service)
# ---------------------------------------------------------------------------

def measure_http(base_url: str, front: Path, back: Optional[Path], iterations: int) -> Dict[str, object]:
    """Measures the round trip over HTTP against a running service.

    It is the number that matters for the user: the in-process measurement does
    not include the HTTP overhead nor the queueing.
    """
    import urllib.error
    import urllib.request

    url = f"{base_url.rstrip('/')}/ocr/identity-document"
    boundary = "----phase3benchmark"

    def build_body() -> bytes:
        parts: List[bytes] = []
        for name, path in (("front", front), ("back", back)):
            if path is None:
                continue
            data = path.read_bytes()
            parts.append(
                f"--{boundary}\r\n".encode()
                + f'Content-Disposition: form-data; name="{name}"; '
                + f'filename="{path.name}"\r\n'.encode()
                + b"Content-Type: image/jpeg\r\n\r\n"
                + data
                + b"\r\n")
        parts.append(f"--{boundary}--\r\n".encode())
        return b"".join(parts)

    body = build_body()
    latencies: List[float] = []
    statuses: Dict[str, int] = {}

    for _ in range(iterations):
        request = urllib.request.Request(
            url,
            data=body,
            method="POST",
            headers={"Content-Type": f"multipart/form-data; boundary={boundary}"},
        )
        started = time.perf_counter()
        try:
            with urllib.request.urlopen(request, timeout=180) as response:
                response.read()
                code = str(response.status)
        except urllib.error.HTTPError as exc:
            exc.read()
            code = str(exc.code)
        except Exception as exc:  # noqa: BLE001
            code = f"error:{type(exc).__name__}"
        latencies.append((time.perf_counter() - started) * 1000.0)
        statuses[code] = statuses.get(code, 0) + 1

    return {
        "url": url,
        "iterations": iterations,
        "statuses": statuses,
        "latencyMs": {
            "min": round(min(latencies), 1),
            "p50": round(statistics.median(latencies), 1),
            "p95": round(_percentile(latencies, 95), 1),
            "max": round(max(latencies), 1),
            "mean": round(statistics.mean(latencies), 1),
        },
        "throughputPerMinute": round(60_000.0 / statistics.mean(latencies), 2),
    }


# ---------------------------------------------------------------------------
# The entry point
# ---------------------------------------------------------------------------

def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--front", default=str(TESTDATA / "real_front.jpg"))
    parser.add_argument("--back", default=str(TESTDATA / "real_back.jpg"))
    parser.add_argument("--iterations", type=int, default=5)
    parser.add_argument("--concurrency", type=int, default=6)
    parser.add_argument("--base-url", default=None,
                        help="the URL of a running service, for the HTTP benchmark")
    parser.add_argument("--http-iterations", type=int, default=3)
    parser.add_argument("--out", default=None, help="where the JSON result is written")
    parser.add_argument("--skip-accuracy", action="store_true")
    args = parser.parse_args()

    front = Path(args.front)
    back = Path(args.back) if args.back else None

    if not front.exists():
        print(f"The image '{front}' does not exist.", file=sys.stderr)
        return 2

    report: Dict[str, object] = {
        "environment": _environment(),
        "startedAt": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
    }

    print("=" * 72)
    print("  OCR benchmark (Phase 3)")
    print("=" * 72)

    print("\n[1/4] the latency and the RAM ...")
    report["latency"] = measure_latency(front, back, args.iterations)

    print("[2/4] the behaviour under a burst ...")
    report["concurrency"] = measure_concurrency(front, back, args.concurrency)

    if not args.skip_accuracy:
        print("[3/4] the accuracy against the golden test set ...")
        report["accuracy"] = measure_accuracy()
    else:
        report["accuracy"] = {"skipped": True}
        print("[3/4] the accuracy was skipped.")

    if args.base_url:
        print("[4/4] the round trip over HTTP ...")
        report["http"] = measure_http(args.base_url, front, back, args.http_iterations)
    else:
        report["http"] = {"skipped": "no --base-url was given"}
        print("[4/4] the HTTP benchmark was skipped (no --base-url).")

    print("\n" + "=" * 72)
    print("  The result")
    print("=" * 72)
    print(json.dumps(report, indent=2, ensure_ascii=False))

    if args.out:
        out_path = Path(args.out)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(
            json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
        print(f"\nThe result was written to {out_path}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
