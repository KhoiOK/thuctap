"""Checks that the OCR service still answers while a scan is running.

Before the optimization the OCR ran directly on the asyncio event loop, so a
scan blocked every other request of the service for several seconds - including
`/health`. The engine now runs on its own thread, so the event loop stays free.

This script starts a scan and measures the latency of `/health` WHILE the scan
is in flight.

    python check_concurrency.py --base-url http://127.0.0.1:8100
"""

from __future__ import annotations

import argparse
import json
import statistics
import threading
import time
import urllib.error
import urllib.request
from pathlib import Path
from typing import List, Tuple

ROOT = Path(__file__).parent


def build_multipart(front: Path, back: Path):
    boundary = "----conc" + "0" * 16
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
    return b"".join(parts), f"multipart/form-data; boundary={boundary}"


def call(base_url: str, path: str, body: bytes = b"", content_type: str = "",
         timeout: float = 300) -> Tuple[int, float]:
    request = urllib.request.Request(
        f"{base_url.rstrip('/')}{path}", data=body or None,
        headers={"Content-Type": content_type} if content_type else {},
        method="POST" if body else "GET")

    started = time.perf_counter()
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            response.read()
            status = response.status
    except urllib.error.HTTPError as exc:
        exc.read()
        status = exc.code
    return status, (time.perf_counter() - started) * 1000.0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base-url", default="http://127.0.0.1:8100")
    parser.add_argument("--rounds", type=int, default=3)
    args = parser.parse_args()

    front = ROOT / "real" / "front.jpg"
    back = ROOT / "real" / "back.jpg"
    body, content_type = build_multipart(front, back)

    print("=" * 72)
    print("  Concurrency: the service must stay responsive during a scan")
    print("=" * 72)

    # A baseline: the health latency with nothing running.
    idle: List[float] = []
    for _ in range(5):
        _, elapsed = call(args.base_url, "/health")
        idle.append(elapsed)
    print(f"  /health while idle:            p50={statistics.median(idle):8.1f} ms")

    # The health latency WHILE a scan runs.
    busy: List[float] = []
    for round_index in range(args.rounds):
        scan_result: dict = {}

        def run_scan() -> None:
            scan_result["status"], scan_result["elapsed"] = call(
                args.base_url, "/ocr/identity-document", body, content_type)

        scan = threading.Thread(target=run_scan)
        scan.start()

        # Give the scan a moment to reach the engine.
        time.sleep(0.4)

        samples: List[float] = []
        for _ in range(6):
            status, elapsed = call(args.base_url, "/health")
            samples.append(elapsed)
            time.sleep(0.05)
        busy.extend(samples)

        scan.join()
        print(f"  round {round_index}: the scan took {scan_result.get('elapsed', 0):.0f} ms"
              f" (status {scan_result.get('status')}),"
              f" /health during it: p50={statistics.median(samples):.1f} ms")

    print(f"\n  /health during a scan:          p50={statistics.median(busy):8.1f} ms"
          f"   max={max(busy):.1f} ms")

    # Two scans at the same time: they must be serialized by the engine thread,
    # and both must succeed.
    print("\n  -- two scans at the same time --")
    results: List[dict] = []

    def run() -> None:
        status, elapsed = call(args.base_url, "/ocr/identity-document", body, content_type)
        results.append({"status": status, "elapsed": elapsed})

    threads = [threading.Thread(target=run) for _ in range(2)]
    started = time.perf_counter()
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join()
    wall = (time.perf_counter() - started) * 1000.0

    for index, result in enumerate(results):
        print(f"    scan {index}: status={result['status']} elapsed={result['elapsed']:.0f} ms")
    print(f"    both scans together: {wall:.0f} ms")

    ok = all(result["status"] == 200 for result in results)
    print(f"\n  {'OK' if ok else 'FAILED'}: both concurrent scans returned 200.")
    return 0 if ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
