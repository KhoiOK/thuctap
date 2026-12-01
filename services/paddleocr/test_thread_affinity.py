"""Tests whether the PaddleOCR engine is bound to the thread that created it.

Observation that motivated this script:
  - calling `engine.predict()` repeatedly from the main thread always works
  - calling the FastAPI endpoint through Starlette's TestClient (which runs the
    `async def` handler in an anyio worker thread) fails every second call with
    "RuntimeError: Unknown exception" raised from `predictor.run()`

If that is a thread-affinity problem, then the engine must not be handed to a
different thread than the one that loaded it - which matters a lot for the
optimization plan (moving the CPU-bound work off the event loop).

    python test_thread_affinity.py
"""

from __future__ import annotations

import sys
import threading
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))

from app.main import get_engine, preprocess_image  # noqa: E402


def main() -> int:
    front = Path("real/front.jpg")
    if not front.exists():
        print("real/front.jpg is missing.", file=sys.stderr)
        return 2

    engine = get_engine()
    image = preprocess_image(front.read_bytes())

    print("=" * 72)
    print("  Engine thread affinity")
    print("=" * 72)
    print(f"  the engine was created in thread: {threading.current_thread().name!r}")

    # ---- 1. the same thread, over and over ----
    failures = 0
    for index in range(4):
        try:
            list(engine.predict(image))
        except Exception as exc:  # noqa: BLE001
            failures += 1
            print(f"  [same thread] #{index} FAILED: {type(exc).__name__}: {exc}")
    print(f"  [same thread]  {4 - failures}/4 succeeded")

    # ---- 2. a different thread, over and over ----
    failures = 0
    for index in range(4):
        result: list[str] = []

        def run() -> None:
            try:
                list(engine.predict(image))
                result.append("ok")
            except Exception as exc:  # noqa: BLE001
                result.append(f"{type(exc).__name__}: {exc}")

        thread = threading.Thread(target=run, name=f"worker-{index}")
        thread.start()
        thread.join()
        if result[0] != "ok":
            failures += 1
            print(f"  [other thread] #{index} FAILED: {result[0]}")
    print(f"  [other thread] {4 - failures}/4 succeeded")

    # ---- 3. a fixed thread pool, over and over ----
    failures = 0
    with ThreadPoolExecutor(max_workers=1, thread_name_prefix="pool") as pool:
        for index in range(4):
            try:
                list(pool.submit(lambda: list(engine.predict(image))).result())
            except Exception as exc:  # noqa: BLE001
                failures += 1
                print(f"  [thread pool] #{index} FAILED: {type(exc).__name__}: {exc}")
    print(f"  [thread pool] {4 - failures}/4 succeeded")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
