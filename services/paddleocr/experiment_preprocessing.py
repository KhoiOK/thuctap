"""Compares the PREPROCESSING variants for latency AND accuracy.

The preprocessing is the second biggest cost of a scan: the denoise alone was
measured at ~337 ms per side. Every variant is measured over the whole golden
test set, so a faster filter is only accepted when the accuracy holds.

    python experiment_preprocessing.py --variant baseline
    python experiment_preprocessing.py --variant nlmeans_h7
    python experiment_preprocessing.py --variant clahe_only

The variants:

    baseline      decode -> gray -> CLAHE -> resize -> fastNlMeansDenoising(10,7,21)
    nlmeans_h7    the same denoise, but with a smaller strength (h=7)
    nlmeans_w15   the same denoise, but with a smaller search window (15 instead of 21)
    clahe_only    no denoise at all (the reference for "how much does it cost")
    bilateral     the cheap filter that was already rejected (accuracy guard)
    downscale     the denoise runs on a half-size image, the result is scaled back

The engine has a thread affinity, so it is created and used on ONE dedicated
thread.
"""

from __future__ import annotations

import argparse
import json
import queue
import statistics
import sys
import threading
import time
from pathlib import Path
from typing import Callable, Dict, List, Optional, Tuple

ROOT = Path(__file__).parent
TESTDATA = ROOT / "testdata"
sys.path.insert(0, str(ROOT))

from measure_accuracy import normalize_value  # noqa: E402


def _decode(raw: bytes):
    import cv2
    import numpy as np

    buffer = np.frombuffer(raw, dtype=np.uint8)
    image = cv2.imdecode(buffer, cv2.IMREAD_COLOR)
    if image is None:
        raise ValueError("Không đọc được ảnh.")
    return image


def preprocess_baseline(raw: bytes):
    import cv2

    image = _decode(raw)
    gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    clahe = cv2.createCLAHE(clipLimit=2.0, tileGridSize=(8, 8))
    enhanced = clahe.apply(gray)
    if enhanced.shape[0] > 1600:
        scale = 1600 / enhanced.shape[0]
        enhanced = cv2.resize(enhanced, (int(enhanced.shape[1] * scale), 1600),
                              interpolation=cv2.INTER_AREA)
    enhanced = cv2.fastNlMeansDenoising(enhanced, None, 10, 7, 21)
    return cv2.cvtColor(enhanced, cv2.COLOR_GRAY2BGR)


def preprocess_nlmeans_h7(raw: bytes):
    import cv2

    image = _decode(raw)
    gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    clahe = cv2.createCLAHE(clipLimit=2.0, tileGridSize=(8, 8))
    enhanced = clahe.apply(gray)
    if enhanced.shape[0] > 1600:
        scale = 1600 / enhanced.shape[0]
        enhanced = cv2.resize(enhanced, (int(enhanced.shape[1] * scale), 1600),
                              interpolation=cv2.INTER_AREA)
    enhanced = cv2.fastNlMeansDenoising(enhanced, None, 7, 7, 21)
    return cv2.cvtColor(enhanced, cv2.COLOR_GRAY2BGR)


def preprocess_nlmeans_w15(raw: bytes):
    import cv2

    image = _decode(raw)
    gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    clahe = cv2.createCLAHE(clipLimit=2.0, tileGridSize=(8, 8))
    enhanced = clahe.apply(gray)
    if enhanced.shape[0] > 1600:
        scale = 1600 / enhanced.shape[0]
        enhanced = cv2.resize(enhanced, (int(enhanced.shape[1] * scale), 1600),
                              interpolation=cv2.INTER_AREA)
    enhanced = cv2.fastNlMeansDenoising(enhanced, None, 10, 7, 15)
    return cv2.cvtColor(enhanced, cv2.COLOR_GRAY2BGR)


def preprocess_clahe_only(raw: bytes):
    import cv2

    image = _decode(raw)
    gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    clahe = cv2.createCLAHE(clipLimit=2.0, tileGridSize=(8, 8))
    enhanced = clahe.apply(gray)
    if enhanced.shape[0] > 1600:
        scale = 1600 / enhanced.shape[0]
        enhanced = cv2.resize(enhanced, (int(enhanced.shape[1] * scale), 1600),
                              interpolation=cv2.INTER_AREA)
    return cv2.cvtColor(enhanced, cv2.COLOR_GRAY2BGR)


def preprocess_bilateral(raw: bytes):
    import cv2

    image = _decode(raw)
    gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    clahe = cv2.createCLAHE(clipLimit=2.0, tileGridSize=(8, 8))
    enhanced = clahe.apply(gray)
    if enhanced.shape[0] > 1600:
        scale = 1600 / enhanced.shape[0]
        enhanced = cv2.resize(enhanced, (int(enhanced.shape[1] * scale), 1600),
                              interpolation=cv2.INTER_AREA)
    enhanced = cv2.bilateralFilter(enhanced, 5, 50, 50)
    return cv2.cvtColor(enhanced, cv2.COLOR_GRAY2BGR)


def preprocess_downscale(raw: bytes):
    """The denoise runs on a half-size image and the result is scaled back up.

    The denoise cost grows with the number of pixels, so halving each side makes
    it ~4x cheaper. The question is whether the fine print of the card survives.
    """
    import cv2

    image = _decode(raw)
    gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    clahe = cv2.createCLAHE(clipLimit=2.0, tileGridSize=(8, 8))
    enhanced = clahe.apply(gray)
    if enhanced.shape[0] > 1600:
        scale = 1600 / enhanced.shape[0]
        enhanced = cv2.resize(enhanced, (int(enhanced.shape[1] * scale), 1600),
                              interpolation=cv2.INTER_AREA)
    small = cv2.resize(enhanced, (enhanced.shape[1] // 2, enhanced.shape[0] // 2),
                       interpolation=cv2.INTER_AREA)
    small = cv2.fastNlMeansDenoising(small, None, 10, 7, 21)
    enhanced = cv2.resize(small, (enhanced.shape[1], enhanced.shape[0]),
                          interpolation=cv2.INTER_LINEAR)
    return cv2.cvtColor(enhanced, cv2.COLOR_GRAY2BGR)


VARIANTS: Dict[str, Callable[[bytes], "np.ndarray"]] = {
    "baseline": preprocess_baseline,
    "nlmeans_h7": preprocess_nlmeans_h7,
    "nlmeans_w15": preprocess_nlmeans_w15,
    "clahe_only": preprocess_clahe_only,
    "bilateral": preprocess_bilateral,
    "downscale": preprocess_downscale,
}

ENGINE_CONFIG = {
    "lang": "vi",
    "use_doc_orientation_classify": True,
    "use_doc_unwarping": False,
    "use_textline_orientation": False,
    "text_det_limit_side_len": 960,
    "text_det_limit_type": "max",
    # The runtime configuration that won the runtime experiment.
    "mkldnn_cache_capacity": 3,
    "cpu_threads": 4,
}


class PinnedEngine:
    def __init__(self, config: Dict) -> None:
        self._requests: "queue.Queue" = queue.Queue()
        self._ready = threading.Event()
        self._error: Optional[BaseException] = None
        self._config = config
        self._thread = threading.Thread(target=self._run, name="ocr-engine", daemon=True)
        self._thread.start()
        self._ready.wait()
        if self._error is not None:
            raise self._error

    def _run(self) -> None:
        try:
            from paddleocr import PaddleOCR
            self._engine = PaddleOCR(**self._config)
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

    def predict(self, image):
        done: list = [None]
        finished = threading.Event()
        self._requests.put((image, done, finished))
        finished.wait()
        result, error = done[0]
        if error is not None:
            raise error
        return result


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--variant", default="baseline", choices=list(VARIANTS.keys()))
    parser.add_argument("--iterations", type=int, default=3)
    parser.add_argument("--json-out", default="")
    args = parser.parse_args()

    from app.main import (  # noqa: PLC0415
        BACK_LABELS,
        FRONT_LABELS,
        _build_lines,
        canonical_field_names,
        extract_lines,
        find_fields,
        find_fields_geo,
        parse_mrz,
    )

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

    preprocess = VARIANTS[args.variant]
    pinned = PinnedEngine(ENGINE_CONFIG)

    print("=" * 76)
    print(f"  Preprocessing variant: {args.variant}")
    print("=" * 76)

    # ---- the cost of the preprocessing alone ----
    raw = (TESTDATA / "real_front.jpg").read_bytes()
    preprocess_samples: List[float] = []
    for _ in range(5):
        started = time.perf_counter()
        preprocess(raw)
        preprocess_samples.append((time.perf_counter() - started) * 1000.0)
    print(f"  preprocessing alone: p50={statistics.median(preprocess_samples):8.1f} ms")

    total_correct = 0
    total_expected = 0
    per_field: Dict[str, Dict[str, int]] = {}
    timings: List[float] = []

    for label, front_name, back_name in cases:
        expected: Dict[str, str] = {}
        if label.startswith("synthetic"):
            expected.update(golden.get(label, {}))
            expected.update(golden.get("synthetic_back", {}))
        else:
            expected.update(golden.get("real_front", {}))
            expected.update(golden.get("real_back", {}))

        started = time.perf_counter()
        front_result = pinned.predict(preprocess((TESTDATA / front_name).read_bytes()))
        back_result = pinned.predict(preprocess((TESTDATA / back_name).read_bytes()))
        timings.append((time.perf_counter() - started) * 1000.0)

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

        case_correct = 0
        for field, wanted in expected.items():
            total_expected += 1
            per_field.setdefault(field, {"expected": 0, "correct": 0})
            per_field[field]["expected"] += 1
            actual = fields.get(field)
            actual = getattr(actual, "value", None)
            if actual is None:
                continue
            if normalize_value(field, str(actual)) == normalize_value(field, wanted):
                case_correct += 1
                total_correct += 1
                per_field[field]["correct"] += 1

        print(f"  {label:18} {case_correct}/{len(expected)} fields")

    overall = 100.0 * total_correct / total_expected if total_expected else 0
    print(f"\n  OVERALL: {total_correct}/{total_expected}  ({overall:.1f} %)")
    print(f"  latency (both sides): p50={statistics.median(timings):.0f} ms"
          f"   min={min(timings):.0f} ms")

    for field, stats in sorted(per_field.items()):
        rate = 100.0 * stats["correct"] / stats["expected"] if stats["expected"] else 0
        print(f"    {field:18} {stats['correct']}/{stats['expected']}  ({rate:5.1f} %)")

    if args.json_out:
        Path(args.json_out).write_text(json.dumps({
            "variant": args.variant,
            "correct": total_correct,
            "expected": total_expected,
            "percent": round(overall, 2),
            "preprocessP50Ms": round(statistics.median(preprocess_samples), 1),
            "latencyP50Ms": round(statistics.median(timings), 1),
            "perField": per_field,
        }, indent=2, ensure_ascii=False), encoding="utf-8")
        print(f"  report written to {args.json_out}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
