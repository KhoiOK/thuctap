"""Compares the PaddleOCR engine configurations for latency AND accuracy.

The survey showed that the text detector (PP-OCRv5_server_det) costs ~1700 ms
per side - roughly 60 % of the whole OCR time - while the recognizer is cheap.
The mobile detector is the obvious candidate, but it must not cost any accuracy.

Every configuration is measured over the whole golden test set:

    python experiment_engine_variants.py --variant baseline
    python experiment_engine_variants.py --variant mobile_det

The engine runs on a pinned thread (the Paddle predictor has a thread affinity).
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
from typing import Dict, List, Optional, Tuple

ROOT = Path(__file__).parent
sys.path.insert(0, str(ROOT))

TESTDATA = ROOT / "testdata"

sys.path.insert(0, str(ROOT))
from measure_accuracy import normalize_value  # noqa: E402


ENGINE_CONFIGS: Dict[str, Dict] = {
    "baseline": {
        "lang": "vi",
        "use_doc_orientation_classify": True,
        "use_doc_unwarping": False,
        "use_textline_orientation": False,
    },
    "mobile_det": {
        "lang": "vi",
        "use_doc_orientation_classify": True,
        "use_doc_unwarping": False,
        "use_textline_orientation": False,
        "text_detection_model_name": "PP-OCRv5_mobile_det",
    },
    "mobile_det_no_orient": {
        "lang": "vi",
        "use_doc_orientation_classify": False,
        "use_doc_unwarping": False,
        "use_textline_orientation": False,
        "text_detection_model_name": "PP-OCRv5_mobile_det",
    },
    "server_det_no_orient": {
        "lang": "vi",
        "use_doc_orientation_classify": False,
        "use_doc_unwarping": False,
        "use_textline_orientation": False,
    },
}


class PinnedEngine:
    """The engine, pinned to ONE dedicated thread (see experiment_pinned_thread.py)."""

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

    def predict(self, image) -> Tuple[Optional[list], Optional[BaseException]]:
        done: list = [None]
        finished = threading.Event()
        self._requests.put((image, done, finished))
        finished.wait()
        return done[0]


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--variant", default="baseline", choices=list(ENGINE_CONFIGS.keys()))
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
        preprocess_image,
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

    print("=" * 76)
    print(f"  Engine variant: {args.variant}")
    print("=" * 76)

    pinned = PinnedEngine(ENGINE_CONFIGS[args.variant])

    per_field: Dict[str, Dict[str, int]] = {}
    total_correct = 0
    total_expected = 0
    timings: List[float] = []
    report: Dict[str, object] = {"variant": args.variant, "cases": {}}

    for label, front_name, back_name in cases:
        front = TESTDATA / front_name
        back = TESTDATA / back_name

        expected: Dict[str, str] = {}
        if label.startswith("synthetic"):
            expected.update(golden.get(label, {}))
            expected.update(golden.get("synthetic_back", {}))
        else:
            expected.update(golden.get("real_front", {}))
            expected.update(golden.get("real_back", {}))

        started = time.perf_counter()
        front_result, front_error = pinned.predict(preprocess_image(front.read_bytes()))
        back_result, back_error = pinned.predict(preprocess_image(back.read_bytes()))
        elapsed = (time.perf_counter() - started) * 1000.0
        timings.append(elapsed)

        if front_error or back_error:
            print(f"  {label:18} ERROR {front_error or back_error}")
            report["cases"][label] = {"error": str(front_error or back_error)}
            total_expected += len(expected)
            continue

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
            if current is None or not str(current.value or "").replace(" ", "").isdigit():
                from app.main import OcrField
                fields["documentNumber"] = OcrField(
                    value=mrz["mrzDocumentNumber"], confidence=0.95,
                    source="back", boundingBox=None)

        case_correct = 0
        details = []
        for field, wanted in expected.items():
            total_expected += 1
            per_field.setdefault(field, {"expected": 0, "correct": 0})
            per_field[field]["expected"] += 1

            actual = fields.get(field)
            actual = getattr(actual, "value", None)
            if actual is None:
                details.append(f"{field}=MISSING")
                continue
            if normalize_value(field, str(actual)) == normalize_value(field, wanted):
                case_correct += 1
                total_correct += 1
                per_field[field]["correct"] += 1
            else:
                details.append(f"{field}={actual!r} (wanted {wanted!r})")

        print(f"  {label:18} {case_correct}/{len(expected)} fields  ({elapsed:7.0f} ms)")
        for detail in details:
            print(f"      - {detail}")

        report["cases"][label] = {
            "correct": case_correct,
            "expected": len(expected),
            "elapsedMs": round(elapsed, 1),
            "details": details,
        }

    overall = 100.0 * total_correct / total_expected if total_expected else 0
    print("\n  -- per field --")
    for field, stats in sorted(per_field.items()):
        rate = 100.0 * stats["correct"] / stats["expected"] if stats["expected"] else 0
        print(f"    {field:18} {stats['correct']}/{stats['expected']}  ({rate:5.1f} %)")

    print(f"\n  OVERALL: {total_correct}/{total_expected}  ({overall:.1f} %)")
    print(f"  latency: p50={statistics.median(timings):.0f} ms   max={max(timings):.0f} ms")

    report["overall"] = {
        "correct": total_correct,
        "expected": total_expected,
        "percent": round(overall, 2),
        "perField": per_field,
        "p50Ms": round(statistics.median(timings), 1),
        "maxMs": round(max(timings), 1),
    }

    if args.json_out:
        Path(args.json_out).write_text(json.dumps(report, indent=2, ensure_ascii=False),
                                       encoding="utf-8")
        print(f"  report written to {args.json_out}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
