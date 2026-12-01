"""Measures the ACCURACY of the OCR pipeline against the golden test set.

Runs the real endpoint (or the in-process pipeline) over every image of the
test set and compares the extracted fields with `testdata/golden.json`.

This is the guard rail for every optimization: a change may only be accepted
when the accuracy does not drop.

    python measure_accuracy.py --base-url http://localhost:8100
    python measure_accuracy.py --in-process --json-out accuracy-after.json
"""

from __future__ import annotations

import argparse
import json
import statistics
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path
from typing import Dict, List, Tuple

ROOT = Path(__file__).parent
TESTDATA = ROOT / "testdata"

# The fields that matter for the business rules, and how forgiving the comparison
# is. The dates are compared loosely because the OCR sometimes drops the padding
# zeros ("5/10/2003" vs "05/10/2003").
DATE_FIELDS = {"dateOfBirth", "issueDate", "expiryDate"}


def normalize_date(value: str) -> str:
    parts = value.replace("-", "/").split("/")
    if len(parts) != 3:
        return value
    day, month, year = parts
    return f"{int(day):02d}/{int(month):02d}/{year}"


def normalize_value(field: str, value: str) -> str:
    value = value.strip()
    if field in DATE_FIELDS:
        return normalize_date(value)
    if field == "documentNumber":
        return value.replace(" ", "").replace(".", "")
    # The names are compared without diacritics and case: the OCR of a photo
    # drops or adds diacritics depending on the lighting.
    import unicodedata
    decomposed = unicodedata.normalize("NFKD", value)
    stripped = "".join(ch for ch in decomposed if not unicodedata.combining(ch))
    return " ".join(stripped.lower().split())


def value_matches(field: str, actual: str, expected: str) -> bool:
    """True when the extracted value satisfies the golden value.

    The ADDRESS is compared by parts: the OCR merges the place of origin and
    the place of residence into one field, and the exact wording of the merge
    depends on the layout that was detected - the live test
    `BrowserLiveOcrTests` checks the two parts individually too.
    """
    if field == "address":
        actual_parts = [part.strip() for part in actual.split(",") if part.strip()]
        expected_parts = [part.strip() for part in expected.split(",") if part.strip()]
        if len(actual_parts) != len(expected_parts):
            return False
        return all(
            normalize_value(field, a) == normalize_value(field, b)
            for a, b in zip(actual_parts, expected_parts)
        )
    return normalize_value(field, actual) == normalize_value(field, expected)


def build_multipart(front: Path, back: Path | None, document_type: str):
    boundary = "----acc" + "0" * 16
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


def call_remote(base_url: str, front: Path, back: Path | None) -> Tuple[int, Dict, float]:
    body, content_type = build_multipart(front, back, "CCCD")
    request = urllib.request.Request(
        f"{base_url.rstrip('/')}/ocr/identity-document",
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
    elapsed = (time.perf_counter() - started) * 1000.0

    payload: Dict = {}
    try:
        payload = json.loads(raw.decode("utf-8"))
    except (ValueError, UnicodeDecodeError):
        payload = {}
    return status, payload, elapsed


def call_inprocess(front: Path, back: Path | None) -> Tuple[int, Dict, float]:
    """Runs the pipeline in-process, on the SAME thread that loaded the engine."""
    sys.path.insert(0, str(ROOT))
    from app.main import (  # noqa: PLC0415
        BACK_LABELS,
        FRONT_LABELS,
        _build_lines,
        canonical_field_names,
        extract_lines,
        find_fields,
        find_fields_geo,
        get_engine,
        parse_mrz,
        preprocess_image,
    )

    engine = get_engine()

    started = time.perf_counter()
    front_bytes = front.read_bytes()
    back_bytes = back.read_bytes() if back is not None else b""

    result = engine.predict(preprocess_image(front_bytes))
    front_lines, _ = extract_lines(result)
    front_fields = find_fields_geo(_build_lines(result), FRONT_LABELS, "front")
    if not front_fields:
        front_fields = find_fields(front_lines, FRONT_LABELS, "front")

    back_fields: Dict = {}
    mrz: Dict = {}
    if back_bytes:
        back_result = engine.predict(preprocess_image(back_bytes))
        back_lines, _ = extract_lines(back_result)
        back_fields = find_fields_geo(_build_lines(back_result), BACK_LABELS, "back")
        if not back_fields:
            back_fields = find_fields(back_lines, BACK_LABELS, "back")
        printed = ""
        for key in ("socccd", "sochungminh", "socmnd", "so"):
            candidate = front_fields.get(key)
            if candidate and candidate.value:
                printed = candidate.value
                break
        mrz = parse_mrz(back_lines, printed)

    fields = canonical_field_names({**front_fields, **back_fields})
    elapsed = (time.perf_counter() - started) * 1000.0

    payload = {
        "fields": {k: {"value": v.value, "confidence": v.confidence} for k, v in fields.items()},
        "mrz": mrz,
    }
    return 200, payload, elapsed


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base-url", default="http://127.0.0.1:8100")
    parser.add_argument("--in-process", action="store_true")
    parser.add_argument("--json-out", default="")
    args = parser.parse_args()

    golden_path = TESTDATA / "golden.json"
    if not golden_path.exists():
        print("Run build_testset.py first.", file=sys.stderr)
        return 2
    golden = json.loads(golden_path.read_text(encoding="utf-8"))

    # The cases: (front image, back image, the golden fields to check).
    cases = [
        ("synthetic_front", "synthetic_front.jpg", "synthetic_back.jpg"),
        ("synthetic_rot90", "synthetic_front_rot90.jpg", "synthetic_back.jpg"),
        ("synthetic_rot15", "synthetic_front_rot15.jpg", "synthetic_back.jpg"),
        ("synthetic_dark", "synthetic_front_dark.jpg", "synthetic_back.jpg"),
        ("synthetic_blur", "synthetic_front_blur.jpg", "synthetic_back.jpg"),
        ("synthetic_small", "synthetic_front_small.jpg", "synthetic_back.jpg"),
        ("real", "real_front.jpg", "real_back.jpg"),
    ]

    print("=" * 76)
    print("  OCR accuracy against the golden test set")
    print("=" * 76)

    total_expected = 0
    total_correct = 0
    per_field: Dict[str, Dict[str, int]] = {}
    timings: List[float] = []
    report: Dict[str, object] = {"cases": {}}

    for label, front_name, back_name in cases:
        front = TESTDATA / front_name
        back = TESTDATA / back_name

        expected: Dict[str, str] = {}
        if label.startswith("synthetic"):
            expected.update(golden.get(label, {}))
            expected.update(golden.get("synthetic_back", {}))
        else:
            expected.update(golden.get("real_front", {}))
            expected.update(golden.get("real_back", {}))

        if args.in_process:
            status, payload, elapsed = call_inprocess(front, back)
        else:
            status, payload, elapsed = call_remote(args.base_url, front, back)

        timings.append(elapsed)
        fields = payload.get("fields") or {}

        case_correct = 0
        details = []
        for field, wanted in expected.items():
            total_expected += 1
            per_field.setdefault(field, {"expected": 0, "correct": 0})
            per_field[field]["expected"] += 1

            actual = (fields.get(field) or {}).get("value")
            if actual is None:
                details.append(f"{field}=MISSING")
                continue

            if value_matches(field, str(actual), wanted):
                case_correct += 1
                total_correct += 1
                per_field[field]["correct"] += 1
            else:
                details.append(f"{field}={actual!r} (wanted {wanted!r})")

        status_mark = "OK " if status == 200 else f"E{status}"
        print(f"  {label:18} {status_mark} {case_correct}/{len(expected)} fields"
              f"  ({elapsed:7.0f} ms)")
        for detail in details:
            print(f"      - {detail}")

        report["cases"][label] = {
            "status": status,
            "correct": case_correct,
            "expected": len(expected),
            "elapsedMs": round(elapsed, 1),
            "details": details,
        }

    print("\n  -- per field --")
    for field, stats in sorted(per_field.items()):
        rate = 100.0 * stats["correct"] / stats["expected"] if stats["expected"] else 0
        print(f"    {field:18} {stats['correct']}/{stats['expected']}  ({rate:5.1f} %)")

    overall = 100.0 * total_correct / total_expected if total_expected else 0
    print(f"\n  OVERALL: {total_correct}/{total_expected}  ({overall:.1f} %)")
    print(f"  latency: p50={statistics.median(timings):.0f} ms  "
          f"max={max(timings):.0f} ms")

    report["overall"] = {
        "correct": total_correct,
        "expected": total_expected,
        "percent": round(overall, 2),
        "perField": per_field,
        "p50Ms": round(statistics.median(timings), 1),
        "maxMs": round(max(timings), 1),
    }

    if args.json_out:
        Path(args.json_out).write_text(json.dumps(report, indent=2, ensure_ascii=False),
                                       encoding="utf-8")
        print(f"  report written to {args.json_out}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
