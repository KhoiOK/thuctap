"""Isolates WHERE the memory goes during an OCR request.

The end-to-end measurement (`measure_memory.py`) shows that the RSS grows after
a request and is not released. This script splits the request into its parts and
measures the RSS after each one, so the leak is attributed to a concrete step:

    1. the raw bytes of the upload
    2. the decoded image
    3. the preprocessed image (the array that is fed to the engine)
    4. the result of the prediction (the boxes and the text)
    5. the prediction repeated (does it grow again?)

    python measure_memory_breakdown.py --image real/front.jpg

Only numbers are printed - never an image or a recognized text.
"""

from __future__ import annotations

import argparse
import gc
import sys
from pathlib import Path
from typing import Optional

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


class Tracker:
    """Records the RSS after each step and the growth of every step."""

    def __init__(self) -> None:
        self.steps: list[tuple[str, Optional[int], Optional[int]]] = []
        self._last = rss()

    def mark(self, label: str) -> None:
        gc.collect()
        current = rss()
        delta = None if (current is None or self._last is None) else current - self._last
        self.steps.append((label, current, delta))
        self._last = current

    def show(self) -> None:
        print(f"  {'step':44} {'RSS':>10}   {'delta':>10}")
        for label, current, delta in self.steps:
            current_text = "n/a" if current is None else f"{current / MB:9.1f} MB"
            delta_text = "" if delta is None else f"{delta / MB:+9.1f} MB"
            print(f"  {label:44} {current_text}   {delta_text}")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--image", default="real/front.jpg")
    parser.add_argument("--repeats", type=int, default=3)
    args = parser.parse_args()

    sys.path.insert(0, str(Path(__file__).parent))

    import numpy as np
    import cv2

    tracker = Tracker()
    tracker.mark("imports only")

    raw = Path(args.image).read_bytes()
    tracker.mark(f"the raw bytes ({len(raw) // 1024} KB)")

    buffer = np.frombuffer(raw, dtype=np.uint8)
    decoded = cv2.imdecode(buffer, cv2.IMREAD_COLOR)
    tracker.mark(f"the decoded image {decoded.shape}")

    gray = cv2.cvtColor(decoded, cv2.COLOR_BGR2GRAY)
    tracker.mark("the grayscale copy")

    clahe = cv2.createCLAHE(clipLimit=2.0, tileGridSize=(8, 8))
    enhanced = clahe.apply(gray)
    tracker.mark("the CLAHE result")

    denoised = cv2.fastNlMeansDenoising(enhanced, None, 10, 7, 21)
    tracker.mark("the denoised copy")

    bgr = cv2.cvtColor(denoised, cv2.COLOR_GRAY2BGR)
    tracker.mark("the BGR copy that is fed to the engine")

    # Everything above is the preprocessing. Release it and watch the RSS.
    del gray, enhanced, denoised, bgr, decoded
    tracker.mark("the preprocessing released")

    from app.main import get_engine, preprocess_image

    engine = get_engine()
    tracker.mark("the engine loaded")

    for index in range(args.repeats):
        image = preprocess_image(raw)
        tracker.mark(f"preprocess #{index + 1}")
        result = list(engine.predict(image))
        tracker.mark(f"predict #{index + 1} (the result is alive)")
        del result
        tracker.mark(f"predict #{index + 1} (the result released)")
        del image
        tracker.mark(f"predict #{index + 1} (the image released)")

    print()
    tracker.show()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
