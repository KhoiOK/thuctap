"""Reproducible benchmark for the OCR pipeline.

Measures the latency of the FULL round trip (Web -> API -> PaddleOCR) as well as
the stages inside the microservice, without logging any PII: only timings, image
dimensions and a hash-free status are reported.

Usage:
    python benchmark_ocr.py --base-url http://localhost:8100 --api-url http://localhost:5051 \
        --iterations 5 --image front.jpg --image back.jpg

    # stage-level detail (requires the service to expose the stage timings)
    python benchmark_ocr.py --stage-detail

The image paths are NEVER printed together with their content; only the file name
and the pixel dimensions are shown.
"""

from __future__ import annotations

import argparse
import json
import statistics
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path
from typing import Dict, List, Optional, Tuple

try:
    import cv2
    import numpy as np
except ImportError:  # pragma: no cover - the benchmark degrades gracefully
    cv2 = None
    np = None


# ---------------------------------------------------------------------------
# Timing helpers
# ---------------------------------------------------------------------------

class Stopwatch:
    """Collects named stage timings (milliseconds) for one run."""

    def __init__(self) -> None:
        self.stages: Dict[str, float] = {}
        self._start = time.perf_counter()

    def mark(self, name: str) -> float:
        now = time.perf_counter()
        elapsed = (now - self._start) * 1000.0
        self.stages[name] = elapsed
        self._start = now
        return elapsed

    def total_ms(self) -> float:
        return sum(self.stages.values())


def percentile(values: List[float], pct: float) -> float:
    if not values:
        return 0.0
    ordered = sorted(values)
    if len(ordered) == 1:
        return ordered[0]
    # Nearest-rank percentile (no interpolation) - it reports an observed value.
    rank = max(1, min(len(ordered), int(round(pct / 100.0 * len(ordered) + 0.5))))
    return ordered[rank - 1]


def summarize(name: str, values: List[float]) -> Dict[str, float]:
    if not values:
        return {}
    return {
        "name": name,
        "n": len(values),
        "min": round(min(values), 1),
        "p50": round(percentile(values, 50), 1),
        "p95": round(percentile(values, 95), 1),
        "max": round(max(values), 1),
        "mean": round(statistics.fmean(values), 1),
    }


# ---------------------------------------------------------------------------
# The HTTP call to the microservice
# ---------------------------------------------------------------------------

def build_multipart(front: Path, back: Optional[Path], document_type: str,
                    front_field: str = "front", back_field: str = "back"):
    """Builds a multipart/form-data body WITHOUT reading the images into memory twice."""
    boundary = "----ocrbench" + "0" * 16
    parts: List[bytes] = []

    def add_file(name: str, path: Path) -> None:
        parts.append(
            f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="{name}"; filename="{path.name}"\r\n'
            f"Content-Type: image/jpeg\r\n\r\n".encode()
        )
        with path.open("rb") as handle:
            parts.append(handle.read())
        parts.append(b"\r\n")

    def add_field(name: str, value: str) -> None:
        parts.append(
            f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="{name}"\r\n\r\n'
            f"{value}\r\n".encode()
        )

    add_file(front_field, front)
    if back is not None:
        add_file(back_field, back)
    add_field("documentType", document_type)

    parts.append(f"--{boundary}--\r\n".encode())
    return b"".join(parts), f"multipart/form-data; boundary={boundary}"


def call_microservice(base_url: str, front: Path, back: Optional[Path],
                      document_type: str, timeout: float) -> Tuple[int, float, dict]:
    """Calls /ocr/identity-document and returns (status, elapsed_ms, payload)."""
    body, content_type = build_multipart(front, back, document_type)
    request = urllib.request.Request(
        f"{base_url.rstrip('/')}/ocr/identity-document",
        data=body,
        headers={"Content-Type": content_type},
        method="POST",
    )

    started = time.perf_counter()
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            raw = response.read()
            status = response.status
    except urllib.error.HTTPError as exc:
        raw = exc.read()
        status = exc.code
    elapsed_ms = (time.perf_counter() - started) * 1000.0

    payload: dict = {}
    try:
        payload = json.loads(raw.decode("utf-8"))
    except (ValueError, UnicodeDecodeError):
        payload = {}

    return status, elapsed_ms, payload


def call_api_preview(api_url: str, front: Path, back: Optional[Path],
                     document_type: str, timeout: float) -> Tuple[int, float, dict]:
    """Calls the API preview endpoint (API-12b) - the path the Web UI uses."""
    body, content_type = build_multipart(front, back, document_type,
                                         "frontImage", "backImage")
    request = urllib.request.Request(
        f"{api_url.rstrip('/')}/api/v1/identity-documents/ocr/preview",
        data=body,
        headers={"Content-Type": content_type},
        method="POST",
    )

    started = time.perf_counter()
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            raw = response.read()
            status = response.status
    except urllib.error.HTTPError as exc:
        raw = exc.read()
        status = exc.code
    elapsed_ms = (time.perf_counter() - started) * 1000.0

    payload: dict = {}
    try:
        payload = json.loads(raw.decode("utf-8"))
    except (ValueError, UnicodeDecodeError):
        payload = {}

    return status, elapsed_ms, payload


# ---------------------------------------------------------------------------
# Stage-level measurement (in-process, no HTTP)
# ---------------------------------------------------------------------------

def measure_stages(front: Path, back: Optional[Path], document_type: str,
                   iterations: int) -> Dict[str, List[float]]:
    """Runs the pipeline in-process to attribute the time to each stage.

    This bypasses HTTP so the numbers show where the time really goes inside the
    microservice (decode, preprocessing, OCR front, OCR back, field extraction).
    """
    sys.path.insert(0, str(Path(__file__).parent))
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

    front_bytes = front.read_bytes()
    back_bytes = back.read_bytes() if back is not None else b""

    samples: Dict[str, List[float]] = {
        "engine_load": [],
        "preprocess_front": [],
        "ocr_front": [],
        "extract_front": [],
        "preprocess_back": [],
        "ocr_back": [],
        "extract_back": [],
        "total": [],
    }

    for iteration in range(iterations):
        watch = Stopwatch()

        engine = get_engine()
        watch.mark("engine_load")

        front_image = preprocess_image(front_bytes)
        watch.mark("preprocess_front")

        result = engine.predict(front_image)
        watch.mark("ocr_front")

        front_lines, _ = extract_lines(result)
        front_geo = _build_lines(result)
        front_fields = find_fields_geo(front_geo, FRONT_LABELS, "front")
        if not front_fields:
            front_fields = find_fields(front_lines, FRONT_LABELS, "front")
        watch.mark("extract_front")

        if back_bytes:
            back_image = preprocess_image(back_bytes)
            watch.mark("preprocess_back")

            back_result = engine.predict(back_image)
            watch.mark("ocr_back")

            back_lines, _ = extract_lines(back_result)
            back_geo = _build_lines(back_result)
            back_fields = find_fields_geo(back_geo, BACK_LABELS, "back")
            if not back_fields:
                back_fields = find_fields(back_lines, BACK_LABELS, "back")
            watch.mark("extract_back")

        # A full in-process run also includes the extraction of the front fields.
        samples["total"].append(watch.total_ms())
        for name, value in watch.stages.items():
            samples.setdefault(name, []).append(value)

    return samples


# ---------------------------------------------------------------------------
# Reporting
# ---------------------------------------------------------------------------

def image_info(path: Path) -> Dict[str, object]:
    """Only the dimensions and the file size - never the content."""
    info: Dict[str, object] = {"name": path.name, "bytes": path.stat().st_size}
    if cv2 is not None and np is not None:
        image = cv2.imread(str(path))
        if image is not None:
            info["width"] = int(image.shape[1])
            info["height"] = int(image.shape[0])
    return info


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base-url", default="http://localhost:8100")
    parser.add_argument("--api-url", default="http://localhost:5051")
    parser.add_argument("--document-type", default="CCCD")
    parser.add_argument("--iterations", type=int, default=5)
    parser.add_argument("--warmup", type=int, default=1)
    parser.add_argument("--timeout", type=float, default=180.0)
    parser.add_argument("--image", action="append", default=[],
                        help="front image (first) and back image (second)")
    parser.add_argument("--stage-detail", action="store_true",
                        help="measure the stages in-process (no HTTP)")
    parser.add_argument("--label", default="run", help="a label for the report")
    parser.add_argument("--json-out", default="", help="write the report as JSON")
    args = parser.parse_args()

    images = [Path(p) for p in args.image]
    if not images:
        print("No --image given.", file=sys.stderr)
        return 2

    front = images[0]
    back = images[1] if len(images) > 1 else None

    for path in [front] + ([back] if back else []):
        if not path.exists():
            print(f"Image not found: {path}", file=sys.stderr)
            return 2

    report: Dict[str, object] = {
        "label": args.label,
        "documentType": args.document_type,
        "iterations": args.iterations,
        "images": [image_info(front)] + ([image_info(back)] if back else []),
    }

    print("=" * 72)
    print(f"  OCR benchmark - {args.label}")
    print("=" * 72)
    print(f"  front : {front.name}  {report['images'][0]}")
    if back:
        print(f"  back  : {back.name}  {report['images'][1]}")
    print()

    # ---- warm-up (the engine load is not part of the measured latency) ----
    for _ in range(max(0, args.warmup)):
        call_microservice(args.base_url, front, back, args.document_type, args.timeout)

    # ---- the microservice round trip ----
    micro_times: List[float] = []
    engine_times: List[float] = []
    statuses: Dict[int, int] = {}
    field_counts: List[int] = []

    for _ in range(args.iterations):
        status, elapsed, payload = call_microservice(
            args.base_url, front, back, args.document_type, args.timeout)
        micro_times.append(elapsed)
        statuses[status] = statuses.get(status, 0) + 1
        engine_times.append(float(payload.get("processingTimeMs", 0) or 0))
        fields = payload.get("fields") or {}
        field_counts.append(len(fields))

    report["microservice"] = summarize("microservice", micro_times)
    report["microservice"]["statuses"] = statuses
    report["microservice"]["engineProcessingMs"] = summarize("engine", engine_times)
    report["microservice"]["fieldsFound"] = summarize("fields", [float(c) for c in field_counts])

    print("  -- microservice (:8100 /ocr/identity-document) --")
    for key, value in report["microservice"].items():
        if isinstance(value, dict):
            print(f"    {key:22} {value}")
        else:
            print(f"    {key:22} {value}")
    print()

    # ---- the API preview round trip (what the Web UI actually pays) ----
    api_times: List[float] = []
    api_statuses: Dict[int, int] = {}
    api_available = True

    for _ in range(args.iterations):
        try:
            status, elapsed, _ = call_api_preview(
                args.api_url, front, back, args.document_type, args.timeout)
        except OSError:
            # The API is not running - the microservice numbers are still valid.
            api_available = False
            break
        api_times.append(elapsed)
        api_statuses[status] = api_statuses.get(status, 0) + 1

    if api_available and api_times:
        report["apiPreview"] = summarize("apiPreview", api_times)
        report["apiPreview"]["statuses"] = api_statuses

        print("  -- API preview (:5051 /api/v1/identity-documents/ocr/preview) --")
        for key, value in report["apiPreview"].items():
            print(f"    {key:22} {value}")
        print()
    else:
        print("  (the API is not reachable - the API numbers were skipped)")
        print()

    # ---- the stage breakdown (in-process) ----
    if args.stage_detail:
        samples = measure_stages(front, back, args.document_type, max(2, args.iterations))
        report["stages"] = {name: summarize(name, values) for name, values in samples.items()}
        print("  -- stage breakdown (in-process, no HTTP) --")
        for name, values in samples.items():
            if values:
                stat = summarize(name, values)
                print(f"    {name:20} p50={stat['p50']:>8} ms   p95={stat['p95']:>8} ms")
        print()

    if args.json_out:
        Path(args.json_out).write_text(json.dumps(report, indent=2), encoding="utf-8")
        print(f"  report written to {args.json_out}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
