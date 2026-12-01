"""Builds the local quality test set for the OCR pipeline.

The set is made of images that the repository already owns (the synthetic card
from `make_test_cccd.py` and the two test photos in `real/`) plus DERIVED
variants (rotated, darkened, blurred, resized). No new photograph of a real
document is created and no PII is added - the golden values come from the test
code that already pins the parser to the real card's text.

The golden values are stored in `testdata/golden.json`.

    python build_testset.py
"""

from __future__ import annotations

import json
from pathlib import Path

import cv2
import numpy as np

ROOT = Path(__file__).parent
OUT = ROOT / "testdata"

# The golden values of the SYNTHETIC card (the one `make_test_cccd.py` renders).
SYNTHETIC_FRONT = {
    "documentNumber": "079095001234",
    "fullName": "NGUYỄN VĂN A",
    "dateOfBirth": "20/04/1995",
    "gender": "NAM",
    "issueDate": "10/05/2021",
}
SYNTHETIC_BACK = {
    "expiryDate": "20/04/2036",
}

# The golden values of the REAL card. They are pinned by `test_real_cccd.py`,
# which already asserts them against the parser.
REAL_FRONT = {
    "documentNumber": "048203001078",
    "dateOfBirth": "05/10/2003",
    # The OCR of the real card reads "Nam Quc tch / Nationality: Vit Nam" - the
    # .NET normalizer turns it into "Male" because it starts with "Nam".
    "gender": "Nam Quc tch / Nationality: Vit Nam",
    "expiryDate": "05/10/2028",
    # The address is the merge of the place of origin and the place of residence.
    # The live test `BrowserLiveOcrTests` asserts both parts, so the golden set
    # has to check them too. The comparison is done on the ADDRESS AS A WHOLE,
    # so it is checked by a part-by-part test in `measure_accuracy.py`.
    "address": "Xuân Hng, Xuân Trưng, Nam Đnh, M An, Ngũ Hành Son, Đà Nng",
}
REAL_BACK = {
    "issueDate": "22/04/2021",
}


def rotate(image: np.ndarray, degrees: float) -> np.ndarray:
    height, width = image.shape[:2]
    matrix = cv2.getRotationMatrix2D((width / 2, height / 2), degrees, 1.0)
    return cv2.warpAffine(image, matrix, (width, height), borderValue=(255, 255, 255))


def darken(image: np.ndarray, factor: float) -> np.ndarray:
    return np.clip(image.astype(np.float32) * factor, 0, 255).astype(np.uint8)


def blur(image: np.ndarray, kernel: int) -> np.ndarray:
    return cv2.GaussianBlur(image, (kernel, kernel), 0)


def write(path: Path, image: np.ndarray) -> None:
    cv2.imwrite(str(path), image)
    print(f"  wrote {path.name} ({image.shape[1]}x{image.shape[0]})")


def main() -> int:
    OUT.mkdir(exist_ok=True)

    synthetic_front = cv2.imread(str(ROOT / "front.jpg"))
    synthetic_back = cv2.imread(str(ROOT / "back.jpg"))
    real_front = cv2.imread(str(ROOT / "real" / "front.jpg"))
    real_back = cv2.imread(str(ROOT / "real" / "back.jpg"))

    missing = [name for name, img in [
        ("front.jpg", synthetic_front), ("back.jpg", synthetic_back),
        ("real/front.jpg", real_front), ("real/back.jpg", real_back),
    ] if img is None]
    if missing:
        print(f"Missing source images: {missing}", flush=True)
        return 1

    print("Building the test set:")

    # ---- the clear, flat synthetic card ----
    write(OUT / "synthetic_front.jpg", synthetic_front)
    write(OUT / "synthetic_back.jpg", synthetic_back)

    # ---- the rotated card (the card was photographed sideways) ----
    write(OUT / "synthetic_front_rot90.jpg", rotate(synthetic_front, 90))
    write(OUT / "synthetic_front_rot15.jpg", rotate(synthetic_front, 15))

    # ---- the dark and the blurred card ----
    write(OUT / "synthetic_front_dark.jpg", darken(synthetic_front, 0.55))
    write(OUT / "synthetic_front_blur.jpg", blur(synthetic_front, 5))

    # ---- a downscaled card (a small upload) ----
    small = cv2.resize(synthetic_front, (700, 450), interpolation=cv2.INTER_AREA)
    write(OUT / "synthetic_front_small.jpg", small)

    # ---- the real photo ----
    write(OUT / "real_front.jpg", real_front)
    write(OUT / "real_back.jpg", real_back)

    golden = {
        "synthetic_front": SYNTHETIC_FRONT,
        "synthetic_back": SYNTHETIC_BACK,
        "synthetic_front_rot90": SYNTHETIC_FRONT,
        "synthetic_front_rot15": SYNTHETIC_FRONT,
        "synthetic_front_dark": SYNTHETIC_FRONT,
        "synthetic_front_blur": SYNTHETIC_FRONT,
        "synthetic_front_small": SYNTHETIC_FRONT,
        "real_front": REAL_FRONT,
        "real_back": REAL_BACK,
    }

    (OUT / "golden.json").write_text(
        json.dumps(golden, indent=2, ensure_ascii=False), encoding="utf-8")
    print(f"\n  golden values written to {OUT / 'golden.json'}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
