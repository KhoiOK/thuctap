"""Isolates the framework overhead of the OCR endpoint.

The `processingTimeMs` of the response only covers the handler body. This script
calls the endpoint in-process (via Starlette's TestClient) and compares:
  - the wall-clock time of the whole request
  - the `processingTimeMs` reported by the handler

The difference is the framework overhead: the dependency resolution, the multipart
parsing and the response serialization.

    python measure_inprocess_overhead.py --image real/front.jpg --image real/back.jpg
"""

from __future__ import annotations

import argparse
import statistics
import sys
import time
from pathlib import Path
from typing import List

sys.path.insert(0, str(Path(__file__).parent))

from fastapi.testclient import TestClient  # noqa: E402


def build_files(front: Path, back: Path | None):
    files = {
        "front": ("front.jpg", front.read_bytes(), "image/jpeg"),
    }
    if back is not None:
        files["back"] = ("back.jpg", back.read_bytes(), "image/jpeg")
    return files


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--image", action="append", default=[])
    parser.add_argument("--iterations", type=int, default=4)
    parser.add_argument("--warmup", type=int, default=1)
    args = parser.parse_args()

    images = [Path(p) for p in args.image]
    if not images:
        print("No --image given.", file=sys.stderr)
        return 2

    front = images[0]
    back = images[1] if len(images) > 1 else None

    from app.main import app  # noqa: PLC0415

    client = TestClient(app)

    print("=" * 72)
    print("  In-process endpoint overhead")
    print("=" * 72)

    for _ in range(args.warmup):
        client.post("/ocr/identity-document", files=build_files(front, back),
                    data={"documentType": "CCCD"})

    wall: List[float] = []
    handler: List[float] = []
    statuses: List[int] = []
    field_counts: List[int] = []

    for _ in range(args.iterations):
        started = time.perf_counter()
        response = client.post("/ocr/identity-document", files=build_files(front, back),
                               data={"documentType": "CCCD"})
        elapsed = (time.perf_counter() - started) * 1000.0
        wall.append(elapsed)
        statuses.append(response.status_code)
        try:
            payload = response.json()
            handler.append(float(payload.get("processingTimeMs", 0)))
            field_counts.append(len(payload.get("fields") or {}))
        except ValueError:
            handler.append(0.0)
            field_counts.append(0)

    print(f"  status codes                  {statuses}")
    print(f"  fields found                  {field_counts}")
    print(f"  wall clock (whole request)   p50={statistics.median(wall):>8.1f} ms")
    print(f"  handler (processingTimeMs)   p50={statistics.median(handler):>8.1f} ms")
    print(f"  framework overhead            p50="
          f"{statistics.median(wall) - statistics.median(handler):>8.1f} ms")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
