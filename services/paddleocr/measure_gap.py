"""Isolates the ~2 s gap between the HTTP round trip and the handler body.

The OCR service reports `processingTimeMs` for the handler body only. The HTTP
round trip takes noticeably longer. This script varies the payload size to find
out whether that gap scales with the body (transfer / multipart parsing) or is a
constant cost (event loop, thread hand-off, response serialization).

No PII is involved - the images are the repository's own test photos.

    python measure_gap.py
"""

from __future__ import annotations

import json
import statistics
import time
import urllib.error
import urllib.request
from pathlib import Path
from typing import List, Tuple

BASE = "http://localhost:8101"


def build_body(front: Path, back: Path | None, document_type: str = "CCCD") -> Tuple[bytes, str]:
    boundary = "----gap" + "0" * 16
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
    if back is not None:
        add_file("back", back)
    parts.append(
        f"--{boundary}\r\n"
        f'Content-Disposition: form-data; name="documentType"\r\n\r\n'
        f"{document_type}\r\n".encode()
    )
    parts.append(f"--{boundary}--\r\n".encode())
    return b"".join(parts), f"multipart/form-data; boundary={boundary}"


def call(front: Path, back: Path | None, iterations: int = 3) -> Tuple[float, float, int]:
    body, content_type = build_body(front, back)
    walls: List[float] = []
    handlers: List[float] = []
    status = 0

    for _ in range(iterations):
        request = urllib.request.Request(
            f"{BASE}/ocr/identity-document",
            data=body,
            headers={"Content-Type": content_type},
            method="POST",
        )
        started = time.perf_counter()
        try:
            with urllib.request.urlopen(request, timeout=300) as response:
                raw = response.read()
                status = response.status
        except urllib.error.HTTPError as exc:
            raw = exc.read()
            status = exc.code
        walls.append((time.perf_counter() - started) * 1000.0)
        try:
            handlers.append(float(json.loads(raw).get("processingTimeMs", 0)))
        except ValueError:
            handlers.append(0.0)

    return statistics.median(walls), statistics.median(handlers), status


def main() -> int:
    front = Path("real/front.jpg")
    back = Path("real/back.jpg")

    print("=" * 72)
    print("  HTTP gap analysis")
    print("=" * 72)

    # A tiny payload - the same JPEG, but truncated to the header only, so the
    # OCR cannot read it but the transfer cost is tiny.
    tiny = Path("tiny.jpg")
    tiny.write_bytes(front.read_bytes()[:2000])

    cases = [
        ("front only (220 KB)", front, None),
        ("front + back (476 KB)", front, back),
        ("tiny front (2 KB)", tiny, None),
    ]

    for name, f, b in cases:
        wall, handler, status = call(f, b)
        print(f"  {name:26} wall={wall:>8.1f} ms  handler={handler:>8.1f} ms"
              f"  gap={wall - handler:>8.1f} ms  status={status}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
