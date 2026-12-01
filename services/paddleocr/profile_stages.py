"""Fine-grained profiling of the OCR stages.

Answers: where exactly do the milliseconds go? It measures the preprocessing
sub-steps (decode, grayscale, CLAHE, resize, denoise) and the individual
PaddleOCR pipeline stages, so an optimization can target the real cost.

No PII is printed: only durations and pixel dimensions.

    python profile_stages.py --image real/front.jpg --image real/back.jpg
"""

from __future__ import annotations

import argparse
import statistics
import sys
import time
from pathlib import Path
from typing import Callable, Dict, List


def timeit(fn: Callable[[], object], iterations: int) -> List[float]:
    samples: List[float] = []
    for _ in range(iterations):
        started = time.perf_counter()
        fn()
        samples.append((time.perf_counter() - started) * 1000.0)
    return samples


def report(name: str, samples: List[float]) -> None:
    if not samples:
        return
    ordered = sorted(samples)
    p50 = statistics.median(ordered)
    p95 = ordered[max(0, min(len(ordered) - 1, int(round(0.95 * len(ordered) + 0.5)) - 1))]
    print(f"  {name:34} p50={p50:>8.1f} ms   p95={p95:>8.1f} ms   min={ordered[0]:>8.1f} ms")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--image", action="append", default=[])
    parser.add_argument("--iterations", type=int, default=5)
    args = parser.parse_args()

    images = [Path(p) for p in args.image]
    if not images:
        print("No --image given.", file=sys.stderr)
        return 2

    sys.path.insert(0, str(Path(__file__).parent))

    import cv2
    import numpy as np

    print("=" * 72)
    print("  OCR stage profiling")
    print("=" * 72)

    # ---------------- preprocessing sub-steps ----------------
    for path in images:
        raw = path.read_bytes()
        print(f"\n  -- preprocessing: {path.name} ({len(raw)} bytes) --")

        def decode() -> object:
            buffer = np.frombuffer(raw, dtype=np.uint8)
            return cv2.imdecode(buffer, cv2.IMREAD_COLOR)

        report("cv2.imdecode", timeit(decode, args.iterations))

        image = decode()
        print(f"     decoded shape: {image.shape}")

        report("cvtColor BGR2GRAY", timeit(lambda: cv2.cvtColor(image, cv2.COLOR_BGR2GRAY), args.iterations))
        gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)

        clahe = cv2.createCLAHE(clipLimit=2.0, tileGridSize=(8, 8))
        report("CLAHE.apply", timeit(lambda: clahe.apply(gray), args.iterations))
        enhanced = clahe.apply(gray)

        def resize() -> object:
            target_height = 1600
            if enhanced.shape[0] > target_height:
                scale = target_height / enhanced.shape[0]
                new_width = int(enhanced.shape[1] * scale)
                return cv2.resize(enhanced, (new_width, target_height), interpolation=cv2.INTER_AREA)
            return enhanced

        report("resize (skipped when <= 1600px)", timeit(resize, args.iterations))
        resized = resize()

        report("fastNlMeansDenoising",
               timeit(lambda: cv2.fastNlMeansDenoising(resized, None, 10, 7, 21), args.iterations))
        denoised = cv2.fastNlMeansDenoising(resized, None, 10, 7, 21)

        report("cvtColor GRAY2BGR",
               timeit(lambda: cv2.cvtColor(denoised, cv2.COLOR_GRAY2BGR), args.iterations))

        # The alternatives that could replace the denoise step.
        report("  alt: cv2.GaussianBlur(3x3)",
               timeit(lambda: cv2.GaussianBlur(resized, (3, 3), 0), args.iterations))
        report("  alt: cv2.medianBlur(3)",
               timeit(lambda: cv2.medianBlur(resized, 3), args.iterations))
        report("  alt: cv2.bilateralFilter",
               timeit(lambda: cv2.bilateralFilter(resized, 5, 50, 50), args.iterations))

    # ---------------- PaddleOCR pipeline stages ----------------
    print("\n  -- PaddleOCR engine --")
    from app.main import get_engine, preprocess_image  # noqa: PLC0415

    engine = get_engine()

    front = images[0]
    front_bytes = front.read_bytes()
    front_image = preprocess_image(front_bytes)

    print("\n  engine.predict (full pipeline) on the preprocessed front:")
    report("engine.predict(front)",
           timeit(lambda: list(engine.predict(front_image)), args.iterations))

    # Which sub-models does the pipeline run?
    pipeline = getattr(engine, "pipeline", None)
    if pipeline is not None:
        print("\n  pipeline stages:")
        for name in dir(pipeline):
            if name.startswith("_"):
                continue
            attr = getattr(pipeline, name, None)
            if hasattr(attr, "predict"):
                print(f"    - {name}: {type(attr).__name__}")

    # The orientation classifier on its own.
    for stage_name in ("doc_orientation_classify", "doc_preprocessor", "text_detector",
                       "text_recognizer", "textline_orientation"):
        stage = getattr(pipeline, stage_name, None) if pipeline is not None else None
        if stage is None:
            continue
        print(f"\n  stage '{stage_name}' ({type(stage).__name__}):")
        try:
            if stage_name == "doc_orientation_classify":
                result = stage.predict(front_image)
                report(f"  {stage_name}.predict", timeit(
                    lambda: list(stage.predict(front_image)), args.iterations))
            elif stage_name == "doc_preprocessor":
                report(f"  {stage_name}.predict", timeit(
                    lambda: list(stage.predict(front_image)), args.iterations))
            elif stage_name == "text_detector":
                report(f"  {stage_name}.predict", timeit(
                    lambda: list(stage.predict(front_image)), args.iterations))
            elif stage_name == "text_recognizer":
                det = list(pipeline.text_detector.predict(front_image))
                crops = pipeline.text_detector.postprocess(det) if hasattr(pipeline.text_detector, "postprocess") else None
                if crops is not None:
                    report(f"  {stage_name}.predict", timeit(
                        lambda: list(stage.predict(crops)), args.iterations))
            else:
                continue
        except Exception as exc:  # noqa: BLE001
            print(f"    (could not measure: {exc})")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
