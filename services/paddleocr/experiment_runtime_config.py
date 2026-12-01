"""Compares the RUNTIME configurations of the OCR engine.

The engine configuration is not the only knob: PaddleOCR also takes the
inference runtime options (`cpu_threads`, `enable_mkldnn`,
`mkldnn_cache_capacity`, `device`). Those decide how much RAM the inference
caches hold and how many CPU threads are used - which is exactly what matters
on a small CPU-only server.

Every variant is measured for:
  - the latency of one side (p50 of several runs)
  - the RAM: the idle RSS after the models are loaded, and the peak RSS during
    the prediction
  - the accuracy against the golden test set (so a faster variant is only
    accepted when the accuracy holds)

    python experiment_runtime_config.py --variant baseline
    python experiment_runtime_config.py --variant mkldnn_off
    python experiment_runtime_config.py --variant threads_4

The engine has a thread affinity, so it is created and used on ONE dedicated
thread.
"""

from __future__ import annotations

import argparse
import gc
import json
import queue
import statistics
import sys
import threading
import time
from pathlib import Path
from typing import Dict, List, Optional, Tuple

ROOT = Path(__file__).parent
TESTDATA = ROOT / "testdata"
sys.path.insert(0, str(ROOT))

MB = 1024.0 * 1024.0


def rss() -> Optional[int]:
    try:
        import psutil  # type: ignore
        return psutil.Process().memory_info().rss
    except ImportError:
        pass
    try:
        with open("/proc/self/status", "r", encoding="utf-8") as handle:
            for line in handle:
                if line.startswith("VmRSS:"):
                    return int(line.split()[1]) * 1024
    except OSError:
        pass
    return None


# ---------------------------------------------------------------------------
# The variants
# ---------------------------------------------------------------------------

# The OCR model configuration is the SAME in every variant - only the RUNTIME
# options change, so any difference in the accuracy is a surprise that has to
# be investigated.
BASE_OCR = {
    "lang": "vi",
    "use_doc_orientation_classify": True,
    "use_doc_unwarping": False,
    "use_textline_orientation": False,
    "text_det_limit_side_len": 960,
    "text_det_limit_type": "max",
}

VARIANTS: Dict[str, Dict] = {
    # What the service uses today: the library defaults.
    "baseline": {},
    # One thread per core, minus two - the service must still answer /health
    # while a scan runs.
    "threads_4": {"cpu_threads": 4},
    "threads_6": {"cpu_threads": 6},
    "threads_8": {"cpu_threads": 8},
    # The plain Paddle backend instead of oneDNN: less RAM for the primitive
    # cache, but usually slower.
    "mkldnn_off": {"enable_mkldnn": False},
    # A smaller oneDNN primitive cache.
    "mkldnn_cache_1": {"mkldnn_cache_capacity": 1},
    "mkldnn_cache_3": {"mkldnn_cache_capacity": 3},
    # The combination that is worth measuring.
    "mkldnn_cache_3_threads_4": {"mkldnn_cache_capacity": 3, "cpu_threads": 4},
    "mkldnn_cache_1_threads_4": {"mkldnn_cache_capacity": 1, "cpu_threads": 4},
    "mkldnn_cache_2_threads_4": {"mkldnn_cache_capacity": 2, "cpu_threads": 4},
    "mkldnn_cache_2_threads_6": {"mkldnn_cache_capacity": 2, "cpu_threads": 6},
    "mkldnn_cache_1_threads_6": {"mkldnn_cache_capacity": 1, "cpu_threads": 6},
}


class PinnedEngine:
    """The engine, pinned to ONE dedicated thread (the predictor has a thread affinity)."""

    def __init__(self, ocr_config: Dict, runtime_config: Dict) -> None:
        self._requests: "queue.Queue" = queue.Queue()
        self._ready = threading.Event()
        self._error: Optional[BaseException] = None
        self._ocr_config = ocr_config
        self._runtime_config = runtime_config
        self._thread = threading.Thread(target=self._run, name="ocr-engine", daemon=True)
        self._thread.start()
        self._ready.wait()
        if self._error is not None:
            raise self._error

    def _run(self) -> None:
        try:
            from paddleocr import PaddleOCR
            self._engine = PaddleOCR(**self._ocr_config, **self._runtime_config)
        except BaseException as exc:  # noqa: BLE001
            self._error = exc
            self._ready.set()
            return
        self._ready.set()

        while True:
            item = self._requests.get()
            if item is None:
                return
            image, done, finished = item
            try:
                done[0] = (list(self._engine.predict(image)), None)
            except Exception as exc:  # noqa: BLE001
                done[0] = (None, exc)
            finally:
                finished.set()

    def predict(self, image) -> Tuple[Optional[list], Optional[BaseException]]:
        done: list = [None]
        finished = threading.Event()
        self._requests.put((image, done, finished))
        finished.wait()
        return done[0]


def measure_accuracy(pinned: PinnedEngine) -> Dict[str, object]:
    """The field accuracy against the golden test set."""
    from app.main import (  # noqa: PLC0415
        BACK_LABELS,
        FRONT_LABELS,
        _build_lines,
        canonical_field_names,
        extract_lines,
        find_fields,
        find_fields_geo,
        parse_mrz,
        preprocess_image,
    )
    from measure_accuracy import normalize_value  # noqa: PLC0415

    golden = json.loads((TESTDATA / "golden.json").read_text(encoding="utf-8"))
    cases = [
        ("synthetic_front", "synthetic_front.jpg", "synthetic_back.jpg"),
        ("synthetic_rot90", "synthetic_front_rot90.jpg", "synthetic_back.jpg"),
        ("synthetic_rot15", "synthetic_front_rot15.jpg", "synthetic_back.jpg"),
        ("synthetic_dark", "synthetic_front_dark.jpg", "synthetic_back.jpg"),
        ("synthetic_blur", "synthetic_front_blur.jpg", "synthetic_back.jpg"),
        ("synthetic_small", "synthetic_front_small.jpg", "synthetic_back.jpg"),
        ("real", "real_front.jpg", "real_back.jpg"),
    ]

    total_correct = 0
    total_expected = 0
    per_field: Dict[str, Dict[str, int]] = {}

    for label, front_name, back_name in cases:
        expected: Dict[str, str] = {}
        if label.startswith("synthetic"):
            expected.update(golden.get(label, {}))
            expected.update(golden.get("synthetic_back", {}))
        else:
            expected.update(golden.get("real_front", {}))
            expected.update(golden.get("real_back", {}))

        front_result, error = pinned.predict(preprocess_image((TESTDATA / front_name).read_bytes()))
        if error:
            return {"error": str(error)}
        back_result, error = pinned.predict(preprocess_image((TESTDATA / back_name).read_bytes()))
        if error:
            return {"error": str(error)}

        front_lines, _ = extract_lines(front_result)
        front_fields = find_fields_geo(_build_lines(front_result), FRONT_LABELS, "front")
        if not front_fields:
            front_fields = find_fields(front_lines, FRONT_LABELS, "front")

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

        fields = canonical_field_names({**front_fields, **back_fields})
        if mrz.get("mrzDocumentNumber"):
            current = fields.get("documentNumber")
            if current is None:
                from app.main import OcrField
                fields["documentNumber"] = OcrField(
                    value=mrz["mrzDocumentNumber"], confidence=0.95,
                    source="back", boundingBox=None)

        for field, wanted in expected.items():
            total_expected += 1
            per_field.setdefault(field, {"expected": 0, "correct": 0})
            per_field[field]["expected"] += 1
            actual = fields.get(field)
            actual = getattr(actual, "value", None)
            if actual is None:
                continue
            if normalize_value(field, str(actual)) == normalize_value(field, wanted):
                total_correct += 1
                per_field[field]["correct"] += 1

    return {
        "correct": total_correct,
        "expected": total_expected,
        "percent": round(100.0 * total_correct / total_expected, 2) if total_expected else 0,
        "perField": per_field,
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--variant", default="baseline", choices=list(VARIANTS.keys()))
    parser.add_argument("--iterations", type=int, default=4)
    parser.add_argument("--skip-accuracy", action="store_true")
    parser.add_argument("--json-out", default="")
    args = parser.parse_args()

    runtime = VARIANTS[args.variant]

    print("=" * 76)
    print(f"  Runtime configuration: {args.variant}"
          + (f"  {runtime}" if runtime else "  (the library defaults)"))
    print("=" * 76)

    from app.main import preprocess_image  # noqa: PLC0415

    gc.collect()
    before = rss()

    load_started = time.perf_counter()
    pinned = PinnedEngine(BASE_OCR, runtime)
    load_ms = (time.perf_counter() - load_started) * 1000.0
    gc.collect()
    loaded = rss()

    print(f"  model load           {load_ms / 1000:8.1f} s")
    print(f"  RSS after the load   {((loaded or 0) - (before or 0)) / MB:8.1f} MB")

    # ---- the latency and the peak RAM ----
    front_bytes = (TESTDATA / "real_front.jpg").read_bytes()
    back_bytes = (TESTDATA / "real_back.jpg").read_bytes()

    timings: List[float] = []
    peak = loaded or 0
    for _ in range(args.iterations):
        started = time.perf_counter()
        front_result, error = pinned.predict(preprocess_image(front_bytes))
        if error:
            print(f"  ERROR: {error}")
            return 1
        current = rss() or 0
        peak = max(peak, current)
        back_result, error = pinned.predict(preprocess_image(back_bytes))
        if error:
            print(f"  ERROR: {error}")
            return 1
        peak = max(peak, rss() or 0)
        timings.append((time.perf_counter() - started) * 1000.0)
        del front_result, back_result
        gc.collect()

    gc.collect()
    idle = rss()

    print(f"  latency (both sides) p50={statistics.median(timings):8.0f} ms"
          f"   min={min(timings):8.0f} ms")
    print(f"  RSS idle             {((idle or 0) / MB):8.1f} MB")
    print(f"  RSS peak             {((peak or 0) / MB):8.1f} MB")
    print(f"  RSS per request      {((peak or 0) - (idle or 0)) / MB:8.1f} MB")

    report: Dict[str, object] = {
        "variant": args.variant,
        "runtime": runtime,
        "loadMs": round(load_ms, 1),
        "rssLoadedMb": round((loaded or 0) / MB, 1),
        "rssIdleMb": round((idle or 0) / MB, 1),
        "rssPeakMb": round((peak or 0) / MB, 1),
        "latencyP50Ms": round(statistics.median(timings), 1),
        "latencyMinMs": round(min(timings), 1),
    }

    if not args.skip_accuracy:
        accuracy = measure_accuracy(pinned)
        report["accuracy"] = accuracy
        if "error" in accuracy:
            print(f"  accuracy             ERROR {accuracy['error']}")
        else:
            print(f"  accuracy             {accuracy['correct']}/{accuracy['expected']}"
                  f"  ({accuracy['percent']} %)")

    if args.json_out:
        Path(args.json_out).write_text(json.dumps(report, indent=2, ensure_ascii=False),
                                       encoding="utf-8")
        print(f"  report written to {args.json_out}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
