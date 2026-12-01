"""Measures the overhead of the HTTP layer around the OCR handler.

The response's `processingTimeMs` only covers the handler body. The gap between the
wall-clock time of the HTTP call and `processingTimeMs` is spent BEFORE the handler
starts (multipart form parsing by Starlette/python-multipart) and after it returns
(serializing the response).

This script reproduces that overhead with the same library, on the same payloads.

    python measure_http_overhead.py --image real/front.jpg --image real/back.jpg
"""

from __future__ import annotations

import argparse
import asyncio
import statistics
import time
from pathlib import Path
from typing import List

from starlette.formparsers import MultiPartParser


async def parse_once(front: Path, back: Path) -> float:
    """Parses the same multipart body Starlette parses for the OCR endpoint."""
    boundary = "----ocrbench" + "0" * 16
    parts: List[bytes] = []

    def add_file(name: str, path: Path) -> None:
        parts.append(
            f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="{name}"; filename="{path.name}"\r\n'
            f"Content-Type: image/jpeg\r\n\r\n".encode()
        )
        parts.append(path.read_bytes())
        parts.append(b"\r\n")

    add_file("front", front)
    add_file("back", back)
    parts.append(
        f"--{boundary}\r\n"
        f'Content-Disposition: form-data; name="documentType"\r\n\r\n'
        f"CCCD\r\n".encode()
    )
    parts.append(f"--{boundary}--\r\n".encode())
    body = b"".join(parts)

    headers = {"Content-Type": f"multipart/form-data; boundary={boundary}"}

    async def receive() -> dict:
        return {"type": "http.request", "body": body, "more_body": False}

    async def stream():
        # Starlette's request.stream() yields the raw body chunks.
        yield body

    parser = MultiPartParser(headers, stream())
    started = time.perf_counter()
    form = await parser.parse()
    elapsed = (time.perf_counter() - started) * 1000.0

    # Touch the fields so the whole form is materialized.
    total = 0
    for value in form.values():
        if hasattr(value, "file"):
            total += value.size or 0
        else:
            total += len(value)
    return elapsed


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--image", action="append", default=[])
    parser.add_argument("--iterations", type=int, default=5)
    args = parser.parse_args()

    images = [Path(p) for p in args.image]
    front = images[0]
    back = images[1] if len(images) > 1 else None

    print("=" * 72)
    print("  HTTP multipart parsing overhead")
    print("=" * 72)

    if back is None:
        print("  (only the front image was given)")
        return 0

    samples = asyncio.run(_run(front, back, args.iterations))
    ordered = sorted(samples)
    print(f"  multipart parse (both sides)   p50={statistics.median(ordered):>8.1f} ms"
          f"   min={ordered[0]:>8.1f} ms")
    return 0


async def _run(front: Path, back: Path, iterations: int) -> List[float]:
    samples: List[float] = []
    for _ in range(iterations):
        samples.append(await parse_once(front, back))
    return samples


if __name__ == "__main__":
    raise SystemExit(main())
