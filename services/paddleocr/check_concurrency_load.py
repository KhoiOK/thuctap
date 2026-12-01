"""Measures the behaviour of the service under CONCURRENT load.

The OCR engine processes one request at a time (one thread, one engine - see
`_EngineWorker`), so the requests queue up. The question this script answers
is: what happens to the QUEUE and to the RESPONSE TIMES when several users
scan at the same time?

For every level (1, 2, 3, 5 parallel requests) it reports:
  - the status codes (200 = served, 503 = the backpressure kicked in)
  - the latency of each request (p50, p95, max)
  - the wall-clock time of the whole burst
  - the latency of `/health` DURING the burst - the health check must stay
    responsive even when the engine is saturated

    python check_concurrency_load.py --base-url http://127.0.0.1:8100

No image, no recognized text and no document number is ever printed.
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
from typing import Dict, List, Tuple

ROOT = Path(__file__).parent


def build_multipart(front: Path, back: Path) -> Tuple[bytes, str]:
    boundary = "----load" + "0" * 16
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


def percentile(values: List[float], pct: float) -> float:
    if not values:
        return 0.0
    ordered = sorted(values)
    rank = max(1, min(len(ordered), int(round(pct / 100.0 * len(ordered) + 0.5))))
    return ordered[rank - 1]


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base-url", default="http://127.0.0.1:8100")
    parser.add_argument("--levels", default="1,2,3,5")
    parser.add_argument("--rounds", type=int, default=2)
    parser.add_argument("--json-out", default="")
    args = parser.parse_args()

    front = ROOT / "real" / "front.jpg"
    back = ROOT / "real" / "back.jpg"
    body, content_type = build_multipart(front, back)

    print("=" * 76)
    print("  Concurrency: the behaviour of the service under load")
    print("=" * 76)

    report: Dict[str, object] = {"levels": {}}

    for level in [int(part) for part in args.levels.split(",") if part.strip()]:
        for round_index in range(args.rounds):
            results: List[Dict[str, object]] = []
            health: List[float] = []
            stop_health = threading.Event()

            def run_scan() -> None:
                status, elapsed = call(args.base_url, "/ocr/identity-document", body, content_type)
                results.append({"status": status, "elapsed": elapsed})

            def poll_health() -> None:
                while not stop_health.is_set():
                    _, elapsed = call(args.base_url, "/health")
                    health.append(elapsed)
                    time.sleep(0.1)

            started = time.perf_counter()
            poller = threading.Thread(target=poll_health, daemon=True)
            poller.start()
            threads = [threading.Thread(target=run_scan) for _ in range(level)]
            for thread in threads:
                thread.start()
            for thread in threads:
                thread.join()
            wall = (time.perf_counter() - started) * 1000.0
            stop_health.set()
            poller.join(timeout=2.0)

            statuses: Dict[int, int] = {}
            latencies: List[float] = []
            for result in results:
                code = int(result["status"])
                statuses[code] = statuses.get(code, 0) + 1
                latencies.append(float(result["elapsed"]))

            health_text = (f"p50={statistics.median(health):.0f} ms"
                           if health else "n/a")
            print(f"  level {level} (round {round_index}): {statuses}   "
                  f"scan p50={percentile(latencies, 50):.0f} ms "
                  f"p95={percentile(latencies, 95):.0f} ms "
                  f"max={max(latencies) if latencies else 0:.0f} ms   "
                  f"wall={wall:.0f} ms   /health during it: {health_text}")

            report["levels"][f"{level}_{round_index}"] = {
                "statuses": {str(k): v for k, v in statuses.items()},
                "scanP50Ms": round(percentile(latencies, 50), 1),
                "scanP95Ms": round(percentile(latencies, 95), 1),
                "scanMaxMs": round(max(latencies) if latencies else 0, 1),
                "wallMs": round(wall, 1),
                "healthP50Ms": round(statistics.median(health), 1) if health else None,
                "healthMaxMs": round(max(health), 1) if health else None,
            }

    if args.json_out:
        Path(args.json_out).write_text(json.dumps(report, indent=2), encoding="utf-8")
        print(f"  report written to {args.json_out}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
