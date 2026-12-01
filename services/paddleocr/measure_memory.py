"""Measures the MEMORY lifecycle of the OCR service.

This is the tool for the "RAM is the top priority" goal: it reports the RSS at
every step of the life cycle, so a regression in the memory behaviour is visible
before it reaches production.

    python measure_memory.py --image real/front.jpg --image real/back.jpg

The phases:

    startup       the interpreter + FastAPI + PaddlePaddle imported, no model
    loaded        the engine is built (the models are in RAM)
    idle          a while after the last request (the allocator has settled)
    peak          the highest RSS observed while a request was processed
    per-request   the RSS growth caused by ONE request (peak - idle)

Only numbers are printed - never an image, a name or a document number.

On Linux the RSS is read from /proc/self/status; elsewhere `psutil` is used when
it is installed, and the resource module is the fallback.
"""

from __future__ import annotations

import argparse
import gc
import statistics
import sys
import time
from pathlib import Path
from typing import List, Optional

MB = 1024.0 * 1024.0


def _read_proc_status() -> Optional[int]:
    try:
        with open("/proc/self/status", "r", encoding="utf-8") as handle:
            for line in handle:
                if line.startswith("VmRSS:"):
                    return int(line.split()[1]) * 1024
    except OSError:
        return None
    return None


def _read_psutil() -> Optional[int]:
    try:
        import psutil  # type: ignore
    except ImportError:
        return None
    return psutil.Process().memory_info().rss


def _read_resource() -> Optional[int]:
    try:
        import resource
    except ImportError:
        return None
    # ru_maxrss is the PEAK, in kilobytes on Linux and in bytes on macOS.
    usage = resource.getrusage(resource.RUSAGE_SELF).ru_maxrss
    return usage * 1024 if sys.platform == "darwin" else usage * 1024


def rss_bytes() -> Optional[int]:
    """The current resident set size, or None when it cannot be read."""
    value = _read_proc_status()
    if value is not None:
        return value
    value = _read_psutil()
    if value is not None:
        return value
    return _read_resource()


def peak_rss_bytes() -> Optional[int]:
    """The highest RSS this process ever reached."""
    try:
        import resource
    except ImportError:
        return None
    usage = resource.getrusage(resource.RUSAGE_SELF).ru_maxrss
    return usage * 1024 if sys.platform == "darwin" else usage * 1024


def mb(value: Optional[int]) -> str:
    return "n/a" if value is None else f"{value / MB:8.1f}"


def report(label: str, value: Optional[int]) -> None:
    print(f"  {label:38} {mb(value)} MB")


class RamSampler:
    """Samples the RSS in a background thread, so the peak of a request is seen."""

    def __init__(self, interval: float = 0.02) -> None:
        import threading
        self._interval = interval
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._run, name="ram-sampler", daemon=True)
        self._peak = rss_bytes() or 0
        self._thread.start()

    def _run(self) -> None:
        while not self._stop.is_set():
            current = rss_bytes()
            if current and current > self._peak:
                self._peak = current
            self._stop.wait(self._interval)

    def peak(self) -> int:
        self._stop.set()
        self._thread.join(timeout=1.0)
        return self._peak

    def reset_peak(self) -> None:
        self._peak = rss_bytes() or 0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--image", action="append", default=[])
    parser.add_argument("--iterations", type=int, default=3)
    args = parser.parse_args()

    images = [Path(p) for p in args.image]
    if not images:
        print("No --image given.", file=sys.stderr)
        return 2

    print("=" * 72)
    print("  OCR memory lifecycle")
    print("=" * 72)

    report("startup (interpreter only)", rss_bytes())

    # ---- import the heavy libraries, but build no model yet ----
    import numpy as np  # noqa: F401
    import cv2  # noqa: F401
    import paddle  # noqa: F401
    report("after numpy/opencv/paddle import", rss_bytes())

    sys.path.insert(0, str(Path(__file__).parent))
    from app.main import preprocess_image  # noqa: PLC0415

    gc.collect()
    report("after the app module import", rss_bytes())

    # ---- build the engine ----
    load_started = time.perf_counter()
    from app.main import get_engine
    engine = get_engine()
    load_ms = (time.perf_counter() - load_started) * 1000.0
    gc.collect()
    loaded = rss_bytes()
    report("loaded (the models are in RAM)", loaded)
    print(f"  {'model load time':38} {load_ms / 1000:8.1f} s")

    # ---- the idle baseline ----
    time.sleep(1.0)
    gc.collect()
    idle = rss_bytes()
    report("idle (no request running)", idle)

    # ---- one request ----
    raw = images[0].read_bytes()
    image = preprocess_image(raw)

    sampler = RamSampler()
    result = list(engine.predict(image))
    peak = sampler.peak()
    report("peak (during one prediction)", peak)
    del result
    gc.collect()
    time.sleep(0.5)
    after = rss_bytes()
    report("after the request (settled)", after)

    print(f"\n  {'RAM cost of ONE request':38} {mb((peak or 0) - (idle or 0))} MB")
    print(f"  {'RAM cost of the models':38} {mb((loaded or 0) - (idle or 0) + (idle or 0) - (idle or 0))} MB")

    # ---- the steady state under a load ----
    sampler = RamSampler()
    for path in images:
        image = preprocess_image(path.read_bytes())
        list(engine.predict(image))
    load_peak = sampler.peak()
    report("peak (all the images)", load_peak)
    gc.collect()
    time.sleep(0.5)
    report("idle after the load", rss_bytes())

    print()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
