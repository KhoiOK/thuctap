"""Finds the detector configuration that keeps BOTH address lines.

The live test `BrowserLiveOcrTests` requires the merged address to contain
"M An" (the place of residence) as well as "Xuân Hng" (the place of origin).
A resolution sweep showed that `det=960` reads more fields overall but loses
the place of residence.

This script prints the address for each candidate configuration so the right
one can be chosen on evidence, not on a guess.

    python experiment_address.py
"""

from __future__ import annotations

import json
import queue
import sys
import threading
import time
from pathlib import Path
from typing import Dict, Optional

ROOT = Path(__file__).parent
sys.path.insert(0, str(ROOT))

TESTDATA = ROOT / "testdata"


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
    from app.main import (  # noqa: PLC0415
        BACK_LABELS,
        FRONT_LABELS,
        _build_lines,
        canonical_field_names,
        extract_lines,
        find_fields,
        find_fields_geo,
        preprocess_image,
    )

    front_bytes = (TESTDATA / "real_front.jpg").read_bytes()
    back_bytes = (TESTDATA / "real_back.jpg").read_bytes()

    candidates = [
        ("default (64, min)", {}),
        ("960, min", {"text_det_limit_side_len": 960}),
        ("960, max", {"text_det_limit_side_len": 960, "text_det_limit_type": "max"}),
        ("1280, min", {"text_det_limit_side_len": 1280}),
        ("736, min", {"text_det_limit_side_len": 736}),
        ("1920, min", {"text_det_limit_side_len": 1920}),
    ]

    print("=" * 78)
    print("  The address per detector configuration")
    print("=" * 78)

    for label, extra in candidates:
        config = {
            "lang": "vi",
            "use_doc_orientation_classify": True,
            "use_doc_unwarping": False,
            "use_textline_orientation": False,
        }
        config.update(extra)

        pinned = PinnedEngine(config)

        started = time.perf_counter()
        front_result = pinned.predict(preprocess_image(front_bytes))
        back_result = pinned.predict(preprocess_image(back_bytes))
        elapsed = (time.perf_counter() - started) * 1000.0

        front_lines, _ = extract_lines(front_result)
        front_fields = find_fields_geo(_build_lines(front_result), FRONT_LABELS, "front")
        if not front_fields:
            front_fields = find_fields(front_lines, FRONT_LABELS, "front")

        back_lines, _ = extract_lines(back_result)
        back_fields = find_fields_geo(_build_lines(back_result), BACK_LABELS, "back")
        if not back_fields:
            back_fields = find_fields(back_lines, BACK_LABELS, "back")

        fields = canonical_field_names({**front_fields, **back_fields})
        address = getattr(fields.get("address"), "value", None) or ""

        has_origin = "Xuân Hng" in address
        has_residence = "M An" in address
        marker = "OK " if (has_origin and has_residence) else "MISS"

        print(f"  [{marker}] {label:22} {elapsed:7.0f} ms   "
              f"origin={'yes' if has_origin else 'NO ':3} residence={'yes' if has_residence else 'NO'}")
        print(f"         address: {address!r}")
        print(f"         fields : {sorted(fields.keys())}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
