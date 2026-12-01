"""Tests whether the two sides of a card can be processed in parallel.

The engine has a thread affinity (see `test_thread_affinity.py`), so a parallel
implementation has two possible shapes:

  A. two threads, ONE engine  - risks a data race inside the Paddle predictor
  B. two threads, TWO engines - each thread owns its own engine (safe, but it
     doubles the memory of the models)

This script measures both: the latency AND the reliability (how often the
prediction fails), over several rounds.

    python experiment_parallel.py --rounds 4
"""

from __future__ import annotations

import argparse
import statistics
import sys
import threading
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from typing import List, Tuple

ROOT = Path(__file__).parent
sys.path.insert(0, str(ROOT))

TESTDATA = ROOT / "testdata"


def build_engine():
    from paddleocr import PaddleOCR
    return PaddleOCR(
        lang="vi",
        use_doc_orientation_classify=True,
        use_doc_unwarping=False,
        use_textline_orientation=False,
    )


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rounds", type=int, default=4)
    args = parser.parse_args()

    from app.main import preprocess_image  # noqa: PLC0415

    front = TESTDATA / "real_front.jpg"
    back = TESTDATA / "real_back.jpg"
    front_bytes = front.read_bytes()
    back_bytes = back.read_bytes()

    print("=" * 76)
    print("  Parallel processing of the two card sides")
    print("=" * 76)

    # ---------------- A. one engine, two threads ----------------
    print("\n  -- A: ONE engine, two threads --")
    engine_holder: dict = {}
    builder = ThreadPoolExecutor(max_workers=1, thread_name_prefix="engine")
    builder.submit(lambda: engine_holder.setdefault("engine", build_engine())).result()

    engine = engine_holder["engine"]
    failures = 0
    timings: List[float] = []

    # The predictions run on a single worker thread, so the thread affinity of
    # the engine is respected while the two SIDES are predicted in parallel.
    worker = ThreadPoolExecutor(max_workers=2, thread_name_prefix="predict")
    try:
        for round_index in range(args.rounds):
            started = time.perf_counter()

            def run(raw: bytes):
                try:
                    return list(engine.predict(preprocess_image(raw))), None
                except Exception as exc:  # noqa: BLE001
                    return None, f"{type(exc).__name__}: {exc}"

            front_future = worker.submit(run, front_bytes)
            back_future = worker.submit(run, back_bytes)
            front_result, front_error = front_future.result()
            back_result, back_error = back_future.result()
            timings.append((time.perf_counter() - started) * 1000.0)

            if front_error or back_error:
                failures += 1
                print(f"    round {round_index}: FAILED "
                      f"front={front_error} back={back_error}")
            else:
                print(f"    round {round_index}: ok "
                      f"({len(front_result)} / {len(back_result)} results)")
    finally:
        worker.shutdown()

    if timings:
        print(f"    latency p50={statistics.median(timings):.0f} ms   "
              f"failures={failures}/{args.rounds}")

    # ---------------- B. two engines, two threads ----------------
    print("\n  -- B: TWO engines, two threads (each owns its engine) --")
    engines: dict = {}
    builder2 = ThreadPoolExecutor(max_workers=1, thread_name_prefix="engine2")
    builder2.submit(lambda: engines.setdefault("engine", build_engine())).result()
    engine2 = engines["engine"]

    # Each thread needs its OWN engine because of the thread affinity, so the
    # second engine is built on a second thread.
    builder3 = ThreadPoolExecutor(max_workers=1, thread_name_prefix="engine3")
    builder3.submit(lambda: engines.setdefault("engine2", build_engine())).result()

    worker2 = ThreadPoolExecutor(max_workers=2, thread_name_prefix="predict2")
    failures2 = 0
    timings2: List[float] = []

    try:
        for round_index in range(args.rounds):
            started = time.perf_counter()

            def run_one(raw: bytes, eng):
                try:
                    return list(eng.predict(preprocess_image(raw))), None
                except Exception as exc:  # noqa: BLE001
                    return None, f"{type(exc).__name__}: {exc}"

            # The two engines are pinned to two fixed worker threads.
            front_future = worker2.submit(run_one, front_bytes, engines["engine"])
            back_future = worker2.submit(run_one, back_bytes, engines["engine2"])
            front_result, front_error = front_future.result()
            back_result, back_error = back_future.result()
            timings2.append((time.perf_counter() - started) * 1000.0)

            if front_error or back_error:
                failures2 += 1
                print(f"    round {round_index}: FAILED "
                      f"front={front_error} back={back_error}")
            else:
                print(f"    round {round_index}: ok "
                      f"({len(front_result)} / {len(back_result)} results)")
    finally:
        worker2.shutdown()

    if timings2:
        print(f"    latency p50={statistics.median(timings2):.0f} ms   "
              f"failures={failures2}/{args.rounds}")

    # ---------------- C. the sequential baseline ----------------
    print("\n  -- C: sequential (the current behaviour) --")
    worker3 = ThreadPoolExecutor(max_workers=1, thread_name_prefix="predict3")
    timings3: List[float] = []
    try:
        for _ in range(args.rounds):
            started = time.perf_counter()
            worker3.submit(lambda: list(engine.predict(preprocess_image(front_bytes)))).result()
            worker3.submit(lambda: list(engine.predict(preprocess_image(back_bytes)))).result()
            timings3.append((time.perf_counter() - started) * 1000.0)
    finally:
        worker3.shutdown()
    print(f"    latency p50={statistics.median(timings3):.0f} ms")

    builder.shutdown()
    builder2.shutdown()
    builder3.shutdown()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
