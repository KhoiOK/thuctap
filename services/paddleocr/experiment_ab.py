"""A/B tests the two preprocessing changes against the golden test set.

Both changes were measured separately before they were applied together:
  - the detector resolution (960 instead of the PaddleOCR default of 64)
  - the denoise filter (bilateral instead of fastNlMeansDenoising)

This script isolates them again, so it is clear which one changes the result.

    python experiment_ab.py
"""

from __future__ import annotations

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


def make_preprocess(denoise: str):
    def preprocess(raw: bytes):
        import cv2
        import numpy as np

        buffer = np.frombuffer(raw, dtype=np.uint8)
        image = cv2.imdecode(buffer, cv2.IMREAD_COLOR)
        if image is None:
            raise ValueError("Không đọc được ảnh.")
        gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
        clahe = cv2.createCLAHE(clipLimit=2.0, tileGridSize=(8, 8))
        enhanced = clahe.apply(gray)
        if enhanced.shape[0] > 1600:
            scale = 1600 / enhanced.shape[0]
            enhanced = cv2.resize(enhanced, (int(enhanced.shape[1] * scale), 1600),
                                  interpolation=cv2.INTER_AREA)
        if denoise == "nlmeans":
            enhanced = cv2.fastNlMeansDenoising(enhanced, None, 10, 7, 21)
        elif denoise == "bilateral":
            enhanced = cv2.bilateralFilter(enhanced, 5, 50, 50)
        return cv2.cvtColor(enhanced, cv2.COLOR_GRAY2BGR)

    return preprocess


def main() -> int:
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

    combinations = [
        ("det=64 (default)  + nlmeans  ", 64, "nlmeans"),
        ("det=320           + nlmeans  ", 320, "nlmeans"),
        ("det=480           + nlmeans  ", 480, "nlmeans"),
        ("det=640           + nlmeans  ", 640, "nlmeans"),
        ("det=800           + nlmeans  ", 800, "nlmeans"),
        ("det=960           + nlmeans  ", 960, "nlmeans"),
        ("det=1280          + nlmeans  ", 1280, "nlmeans"),
        ("det=1600          + nlmeans  ", 1600, "nlmeans"),
    ]

    print("=" * 78)
    print("  A/B: detector resolution x denoise filter")
    print("=" * 78)

    for label, limit, denoise in combinations:
        config = {
            "lang": "vi",
            "use_doc_orientation_classify": True,
            "use_doc_unwarping": False,
            "use_textline_orientation": False,
            "text_det_limit_side_len": limit,
        }
        pinned = PinnedEngine(config)
        preprocess = make_preprocess(denoise)

        total_correct = 0
        total_expected = 0
        timings: List[float] = []
        case_rows = []

        for case_label, front_name, back_name in cases:
            expected: Dict[str, str] = {}
            if case_label.startswith("synthetic"):
                expected.update(golden.get(case_label, {}))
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
                if current is None or not str(current.value or "").replace(" ", "").isdigit():
                    fields["documentNumber"] = OcrField(
                        value=mrz["mrzDocumentNumber"], confidence=0.95,
                        source="back", boundingBox=None)

            case_correct = 0
            for field, wanted in expected.items():
                total_expected += 1
                actual = getattr(fields.get(field), "value", None)
                if actual is None:
                    continue
                if normalize_value(field, str(actual)) == normalize_value(field, wanted):
                    case_correct += 1
                    total_correct += 1

            case_rows.append(f"{case_label}={case_correct}/{len(expected)}")

        overall = 100.0 * total_correct / total_expected if total_expected else 0
        print(f"  {label}  accuracy={overall:5.1f}%  p50={statistics.median(timings):6.0f} ms"
              f"   {' '.join(case_rows)}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
