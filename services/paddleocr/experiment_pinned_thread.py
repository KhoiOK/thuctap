"""Verifies the SAFE way to move the OCR off the event loop.

The engine has a thread affinity: `engine.predict()` fails with
"RuntimeError: Unknown exception" when it is called from a thread other than
the one that created it (see `test_thread_affinity.py`).

That breaks the obvious approach of using a `ThreadPoolExecutor`: the pool does
not pin a task to a thread, so the engine can end up being called from the
"wrong" worker.

The safe shape is a DEDICATED single thread that
  1. creates the engine, and
  2. is the ONLY thread that ever calls the engine.

This script verifies that shape: it creates the engine inside a dedicated
thread and then submits all the predictions to that same thread.

    python experiment_pinned_thread.py --rounds 10
"""

from __future__ import annotations

import argparse
import queue
import statistics
import sys
import threading
import time
from pathlib import Path
from typing import List, Optional, Tuple

ROOT = Path(__file__).parent
sys.path.insert(0, str(ROOT))

TESTDATA = ROOT / "testdata"


class PinnedEngine:
    """Owns the engine and pins it to ONE dedicated thread.

    The engine is created on the worker thread, and every prediction is
    submitted back to that very thread. The thread affinity of the Paddle
    predictor is therefore always respected.
    """

    def __init__(self) -> None:
        self._requests: "queue.Queue[Optional[tuple]]" = queue.Queue()
        self._thread = threading.Thread(target=self._run, name="ocr-engine", daemon=True)
        self._ready = threading.Event()
        self._error: Optional[BaseException] = None
        self._thread.start()
        self._ready.wait()
        if self._error is not None:
            raise self._error

    def _run(self) -> None:
        try:
            from paddleocr import PaddleOCR

            self._engine = PaddleOCR(
                lang="vi",
                use_doc_orientation_classify=True,
                use_doc_unwarping=False,
                use_textline_orientation=False,
            )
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
                result = list(self._engine.predict(image))
                done[0] = (result, None)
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
    parser.add_argument("--rounds", type=int, default=8)
    args = parser.parse_args()

    from app.main import preprocess_image  # noqa: PLC0415

    front = TESTDATA / "real_front.jpg"
    back = TESTDATA / "real_back.jpg"
    front_bytes = front.read_bytes()
    back_bytes = back.read_bytes()

    print("=" * 76)
    print("  The engine on a pinned, dedicated thread")
    print("=" * 76)

    pinned = PinnedEngine()

    failures = 0
    sequential: List[float] = []
    for round_index in range(args.rounds):
        started = time.perf_counter()
        front_result, front_error = pinned.predict(preprocess_image(front_bytes))
        back_result, back_error = pinned.predict(preprocess_image(back_bytes))
        sequential.append((time.perf_counter() - started) * 1000.0)
        if front_error or back_error:
            failures += 1
            print(f"    round {round_index}: FAILED front={front_error} back={back_error}")
        else:
            print(f"    round {round_index}: ok "
                  f"({len(front_result)} / {len(back_result)} results)")

    print(f"\n  sequential on the pinned thread: p50={statistics.median(sequential):.0f} ms"
          f"   failures={failures}/{args.rounds}")

    # ---- can the event loop stay responsive while the engine works? ----
    print("\n  -- the event loop stays responsive --")
    import asyncio

    async def probe() -> None:
        ticks = 0
        stop = False

        def ticker() -> None:
            nonlocal ticks
            while not stop:
                ticks += 1
                time.sleep(0.01)

        thread = threading.Thread(target=ticker, daemon=True)
        thread.start()

        loop = asyncio.get_running_loop()
        started = time.perf_counter()
        result, error = await loop.run_in_executor(
            None, lambda: pinned.predict(preprocess_image(front_bytes)))
        elapsed = (time.perf_counter() - started) * 1000.0
        stop = True
        thread.join()

        print(f"    the OCR took {elapsed:.0f} ms in the executor")
        print(f"    the background ticker advanced {ticks} times "
              f"(~{ticks * 10} ms of progress)")
        print(f"    error: {error}")

    asyncio.run(probe())
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
