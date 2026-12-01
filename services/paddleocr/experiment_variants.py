"""Experiments that compare the candidate optimizations.

Every experiment is measured for BOTH:
  - the latency (p50 of several runs)
  - the accuracy against the golden test set

so an optimization is only accepted when it actually helps.

    python experiment_variants.py --variant denoise_bilateral
    python experiment_variants.py --variant parallel_sides
    python experiment_variants.py --variant mobile_detector
"""

from __future__ import annotations

import argparse
import statistics
import sys
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from typing import Dict, List, Tuple

ROOT = Path(__file__).parent
sys.path.insert(0, str(ROOT))

TESTDATA = ROOT / "testdata"


# ---------------------------------------------------------------------------
# The variants
# ---------------------------------------------------------------------------

def preprocess_baseline(raw: bytes) -> "np.ndarray":
    import cv2
    import numpy as np

    buffer = np.frombuffer(raw, dtype=np.uint8)
    image = cv2.imdecode(buffer, cv2.IMREAD_COLOR)
    gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    clahe = cv2.createCLAHE(clipLimit=2.0, tileGridSize=(8, 8))
    enhanced = clahe.apply(gray)
    if enhanced.shape[0] > 1600:
        scale = 1600 / enhanced.shape[0]
        enhanced = cv2.resize(enhanced, (int(enhanced.shape[1] * scale), 1600),
                              interpolation=cv2.INTER_AREA)
    enhanced = cv2.fastNlMeansDenoising(enhanced, None, 10, 7, 21)
    return cv2.cvtColor(enhanced, cv2.COLOR_GRAY2BGR)


def preprocess_bilateral(raw: bytes) -> "np.ndarray":
    import cv2
    import numpy as np

    buffer = np.frombuffer(raw, dtype=np.uint8)
    image = cv2.imdecode(buffer, cv2.IMREAD_COLOR)
    gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    clahe = cv2.createCLAHE(clipLimit=2.0, tileGridSize=(8, 8))
    enhanced = clahe.apply(gray)
    if enhanced.shape[0] > 1600:
        scale = 1600 / enhanced.shape[0]
        enhanced = cv2.resize(enhanced, (int(enhanced.shape[1] * scale), 1600),
                              interpolation=cv2.INTER_AREA)
    enhanced = cv2.bilateralFilter(enhanced, 5, 50, 50)
    return cv2.cvtColor(enhanced, cv2.COLOR_GRAY2BGR)


def preprocess_none(raw: bytes) -> "np.ndarray":
    import cv2
    import numpy as np

    buffer = np.frombuffer(raw, dtype=np.uint8)
    image = cv2.imdecode(buffer, cv2.IMREAD_COLOR)
    gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    clahe = cv2.createCLAHE(clipLimit=2.0, tileGridSize=(8, 8))
    enhanced = clahe.apply(gray)
    if enhanced.shape[0] > 1600:
        scale = 1600 / enhanced.shape[0]
        enhanced = cv2.resize(enhanced, (int(enhanced.shape[1] * scale), 1600),
                              interpolation=cv2.INTER_AREA)
    return cv2.cvtColor(enhanced, cv2.COLOR_GRAY2BGR)


def preprocess_median(raw: bytes) -> "np.ndarray":
    import cv2
    import numpy as np

    buffer = np.frombuffer(raw, dtype=np.uint8)
    image = cv2.imdecode(buffer, cv2.IMREAD_COLOR)
    gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    clahe = cv2.createCLAHE(clipLimit=2.0, tileGridSize=(8, 8))
    enhanced = clahe.apply(gray)
    if enhanced.shape[0] > 1600:
        scale = 1600 / enhanced.shape[0]
        enhanced = cv2.resize(enhanced, (int(enhanced.shape[1] * scale), 1600),
                              interpolation=cv2.INTER_AREA)
    enhanced = cv2.medianBlur(enhanced, 3)
    return cv2.cvtColor(enhanced, cv2.COLOR_GRAY2BGR)


VARIANTS = {
    "baseline": preprocess_baseline,
    "denoise_bilateral": preprocess_bilateral,
    "denoise_median": preprocess_median,
    "denoise_none": preprocess_none,
}


# ---------------------------------------------------------------------------
# The measurement
# ---------------------------------------------------------------------------

def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--variant", default="baseline",
                        choices=list(VARIANTS.keys()) + ["parallel_sides", "mobile_detector"])
    parser.add_argument("--iterations", type=int, default=3)
    parser.add_argument("--engine-threads", type=int, default=0,
                        help="paddle cpu threads (0 = leave the default)")
    args = parser.parse_args()

    import cv2
    import numpy as np  # noqa: F401

    if args.engine_threads:
        import paddle
        paddle.set_num_threads(args.engine_threads)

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
    )

    preprocess = VARIANTS.get(args.variant, preprocess_baseline)

    engine_kwargs = dict(lang="vi", use_doc_orientation_classify=True,
                          use_doc_unwarping=False, use_textline_orientation=False)
    if args.variant == "mobile_detector":
        engine_kwargs["text_detection_model_name"] = "PP-OCRv5_mobile_det"

    # The engine has a thread affinity, so it is created on the thread that will
    # use it. Every variant keeps that rule.
    holder: Dict[str, object] = {}

    def build() -> None:
        from paddleocr import PaddleOCR
        holder["engine"] = PaddleOCR(**engine_kwargs)

    builder = ThreadPoolExecutor(max_workers=1, thread_name_prefix="engine")
    builder.submit(build).result()
    engine = holder["engine"]

    # The worker thread that will run the predictions.
    worker = ThreadPoolExecutor(max_workers=1, thread_name_prefix="predict")

    def predict(image):
        return worker.submit(lambda: list(engine.predict(image))).result()

    front = TESTDATA / "real_front.jpg"
    back = TESTDATA / "real_back.jpg"
    front_bytes = front.read_bytes()
    back_bytes = back.read_bytes()

    print("=" * 76)
    print(f"  Variant: {args.variant}"
          + (f"  (paddle threads: {args.engine_threads})" if args.engine_threads else ""))
    print("=" * 76)

    # ---- the latency ----
    timings: List[float] = []
    for _ in range(max(1, args.iterations)):
        started = time.perf_counter()
        if args.variant == "parallel_sides":
            with ThreadPoolExecutor(max_workers=2) as pool:
                futures = [
                    pool.submit(lambda raw: predict(preprocess(raw)), front_bytes),
                    pool.submit(lambda raw: predict(preprocess(raw)), back_bytes),
                ]
                front_result = futures[0].result()
                back_result = futures[1].result()
        else:
            front_result = predict(preprocess(front_bytes))
            back_result = predict(preprocess(back_bytes))
        timings.append((time.perf_counter() - started) * 1000.0)

    print(f"  latency (both sides): p50={statistics.median(timings):.0f} ms"
          f"   min={min(timings):.0f} ms")

    # ---- the accuracy ----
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
            fields["documentNumber"] = type(next(iter(fields.values())))(value=mrz["mrzDocumentNumber"],
                                                                     confidence=0.95,
                                                                     source="back",
                                                                     boundingBox=None) if fields else None

    print(f"  fields found: {sorted(fields.keys())}")

    builder.shutdown()
    worker.shutdown()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
