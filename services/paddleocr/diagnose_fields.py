"""Diagnoses WHICH fields the pipeline finds (and which it misses).

The output deliberately shows only the field NAMES, the confidence and whether a
value was found - never the recognized text. That keeps the diagnostic free of
PII while still showing which step loses the information.

    python diagnose_fields.py --image testdata/real_front.jpg
"""

from __future__ import annotations

import argparse
import sys
import time
from pathlib import Path

ROOT = Path(__file__).parent
sys.path.insert(0, str(ROOT))


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--image", default="testdata/real_front.jpg")
    parser.add_argument("--labels", default="front", choices=["front", "back"])
    args = parser.parse_args()

    from app.main import (  # noqa: PLC0415
        BACK_LABELS,
        FRONT_LABELS,
        _build_lines,
        canonical_field_names,
        extract_lines,
        find_fields,
        find_fields_geo,
        get_engine,
        preprocess_image,
    )

    labels = FRONT_LABELS if args.labels == "front" else BACK_LABELS
    engine = get_engine()

    path = Path(args.image)
    if not path.exists():
        path = ROOT / args.image
    raw = path.read_bytes()

    started = time.perf_counter()
    image = preprocess_image(raw)
    preprocessed = (time.perf_counter() - started) * 1000.0

    started = time.perf_counter()
    result = engine.predict(image)
    predicted = (time.perf_counter() - started) * 1000.0

    lines, _ = extract_lines(result)
    geo = _build_lines(result)

    print(f"  image          : {path.name}")
    print(f"  preprocess     : {preprocessed:.0f} ms")
    print(f"  predict        : {predicted:.0f} ms")
    print(f"  text lines     : {len(lines)} (geo: {len(geo)})")

    geo_fields = find_fields_geo(geo, labels, args.labels)
    print(f"\n  -- the geometry parser found {len(geo_fields)} label(s) --")
    for key, field in geo_fields.items():
        print(f"    {key:22} confidence={field.confidence:.2f}  value={'yes' if field.value else 'NO'}")

    if not geo_fields:
        plain_fields = find_fields(lines, labels, args.labels)
        print(f"\n  -- the plain parser found {len(plain_fields)} label(s) --")
        for key, field in plain_fields.items():
            print(f"    {key:22} confidence={field.confidence:.2f}  value={'yes' if field.value else 'NO'}")

    canonical = canonical_field_names(geo_fields or find_fields(lines, labels, args.labels))
    print(f"\n  -- canonical fields ({len(canonical)}) --")
    for key, field in canonical.items():
        print(f"    {key:22} source={field.source:6} confidence={field.confidence:.2f}"
              f"  value={'yes' if field.value else 'NO'}")

    # How many of the recognized text lines are long enough to be a label?
    long_lines = sum(1 for line in lines if len(line.text) > 8)
    print(f"\n  recognized lines: {len(lines)} ({long_lines} longer than 8 characters)")

    return 0

if __name__ == "__main__":
    raise SystemExit(main())
