"""Measures the individual PaddleOCR sub-models inside the pipeline.

The whole `engine.predict()` costs ~2.7 s per side. This script attributes that
time to the sub-models (orientation classifier, text detector, text recognizer)
so an optimization can target the model that actually costs the time.

Only durations are printed - no image content, no recognized text.

    python profile_pipeline.py --image real/front.jpg
"""

from __future__ import annotations

import argparse
import statistics
import sys
import time
from pathlib import Path
from typing import List


def measure(fn, iterations: int) -> List[float]:
    samples: List[float] = []
    for _ in range(iterations):
        started = time.perf_counter()
        fn()
        samples.append((time.perf_counter() - started) * 1000.0)
    return samples


def show(name: str, samples: List[float]) -> None:
    if not samples:
        print(f"  {name:44} (no samples)")
        return
    ordered = sorted(samples)
    print(f"  {name:44} p50={statistics.median(ordered):>8.1f} ms   min={ordered[0]:>8.1f} ms")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--image", default="real/front.jpg")
    parser.add_argument("--iterations", type=int, default=4)
    args = parser.parse_args()

    sys.path.insert(0, str(Path(__file__).parent))
    from app.main import get_engine, preprocess_image  # noqa: PLC0415

    engine = get_engine()
    outer = engine.paddlex_pipeline
    pipeline = outer._pipeline

    print("=" * 72)
    print("  PaddleOCR pipeline stage breakdown")
    print("=" * 72)

    raw = Path(args.image).read_bytes()
    image = preprocess_image(raw)

    print("\n  -- whole pipeline --")
    show("engine.predict(image)", measure(lambda: list(engine.predict(image)), args.iterations))

    # ---- the document preprocessor (orientation + optional unwarping) ----
    doc_pp = pipeline.doc_preprocessor_pipeline
    inner = getattr(doc_pp, "_pipeline", doc_pp)
    print("\n  -- document preprocessor --")
    for key in ("use_doc_orientation_classify", "use_doc_unwarping"):
        print(f"    {key:34} {getattr(inner, key, '(n/a)')}")

    orient_model = getattr(inner, "doc_ori_classify_model", None)
    if orient_model is None:
        orient_model = getattr(inner, "orientation_classify_model", None)
    if orient_model is not None:
        print(f"    orientation model              {type(orient_model).__name__}")

    # ---- the text detector ----
    detector = pipeline.text_det_model
    print("\n  -- text detector --")
    show("text_det_model.predict", measure(lambda: list(detector.predict(image)), args.iterations))
    det = list(detector.predict(image))
    print(f"     -> {len(det)} detection result(s)")

    # ---- the text recognizer ----
    recognizer = pipeline.text_rec_model
    print("\n  -- text recognizer --")
    try:
        crops = detector.postprocess(det)
        print(f"     -> {len(crops)} text crops")
        show("text_rec_model.predict(crops)",
             measure(lambda: list(recognizer.predict(crops)), args.iterations))
    except Exception as exc:  # noqa: BLE001
        print(f"     (could not build the crops: {exc})")

    # ---- the orientation classifier on its own ----
    for name in ("doc_ori_classify_model", "orientation_classify_model"):
        model = getattr(inner, name, None)
        if model is None:
            continue
        print(f"\n  -- {name} --")
        try:
            show(f"{name}.predict",
                 measure(lambda: list(model.predict(image)), args.iterations))
        except Exception as exc:  # noqa: BLE001
            print(f"     (could not measure: {exc})")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
