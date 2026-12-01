"""Tunes the text detector's input resolution.

The survey showed the detector (PP-OCRv5_server_det) costs ~1700 ms per side.
The detector's cost grows with the resolution of the image it processes, so the
question is: how low can the resolution go before the accuracy drops?

Each resolution is measured for BOTH the latency and the accuracy against the
golden test set.

    python experiment_det_resolution.py --sizes 960,736,640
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

from measure_accuracy import normalize_value  # noqa: E402


class PinnedEngine:
    """The engine, pinned to ONE dedicated thread."""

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
    parser.add_argument("--sizes", default="960,736,640")
    parser.add_argument("--json-out", default="")
    args = parser.parse_args()

    from app.main import (  # noqa: PLC0415
        BACK_LABELS,
        FRONT_LABELS,
        OcrField,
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

    sizes = [int(s) for s in args.sizes.split(",") if s.strip()]

    print("=" * 76)
    print("  Detector resolution sweep")
    print("=" * 76)

    results: Dict[str, Dict] = {}

    for size in sizes:
        config = {
            "lang": "vi",
            "use_doc_orientation_classify": True,
            "use_doc_unwarping": False,
            "use_textline_orientation": False,
            "det_limit_side_len": size,
        }
        pinned = PinnedEngine(config)

        per_field: Dict[str, Dict[str, int]] = {}
        total_correct = 0
        total_expected = 0
        timings: List[float] = []
        case_rows = []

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
                total_expected += len(expected)
                case_rows.append(f"{label}=ERROR")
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
                    fields["documentNumber"] = OcrField(
                        value=mrz["mrzDocumentNumber"], confidence=0.95,
                        source="back", boundingBox=None)

            case_correct = 0
            for field, wanted in expected.items():
                total_expected += 1
                per_field.setdefault(field, {"expected": 0, "correct": 0})
                per_field[field]["expected"] += 1

                actual = getattr(fields.get(field), "value", None)
                if actual is None:
                    continue
                if normalize_value(field, str(actual)) == normalize_value(field, wanted):
                    case_correct += 1
                    total_correct += 1
                    per_field[field]["correct"] += 1

            case_rows.append(f"{label}={case_correct}/{len(expected)}")

        overall = 100.0 * total_correct / total_expected if total_expected else 0
        p50 = statistics.median(timings)
        print(f"  det_limit_side_len={size:<5} accuracy={overall:5.1f} %"
              f"  p50={p50:7.0f} ms   {' '.join(case_rows)}")

        results[str(size)] = {
            "accuracy": round(overall, 2),
            "correct": total_correct,
            "expected": total_expected,
            "p50Ms": round(p50, 1),
            "maxMs": round(max(timings), 1),
            "perField": per_field,
            "cases": case_rows,
        }

    if args.json_out:
        Path(args.json_out).write_text(json.dumps(results, indent=2, ensure_ascii=False),
                                       encoding="utf-8")
        print(f"\n  report written to {args.json_out}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
