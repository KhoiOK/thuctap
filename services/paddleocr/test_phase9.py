"""The Phase 9 test suite: the quality warning of an image (F-02).

The quality of a photo of an identity document is measured BEFORE the OCR, so
that the administrator learns WHY the scan failed instead of just seeing empty
fields.

The tests cover:

1. The four measurements, on synthetic images with a KNOWN quality: a sharp
   and well-exposed card, a blurred one, a dark one, a flat one, a card that
   fills only a corner of the frame.
2. The scoring: the thresholds, the levels, and the fact that the level is a
   closed enumeration.
3. The ADVISORY nature of the measurement: a poor image never raises, and a
   broken image returns "no measurement" instead of failing the scan.
4. The response of the endpoint: the `quality` object is next to the fields,
   and it carries no personal data.

The tests never load the real PaddleOCR model - the engine is replaced by a
stub, exactly like in the Phase 3 suite.

Run with:  python -m pytest test_phase9.py -q
"""

from __future__ import annotations

import io
import sys
from pathlib import Path
from typing import List, Optional, Tuple

sys.path.insert(0, str(Path(__file__).parent))

from fastapi.testclient import TestClient  # noqa: E402

from app import main as ocr_main  # noqa: E402
from app.quality import (  # noqa: E402
    ACCEPTABLE_THRESHOLD,
    GOOD_THRESHOLD,
    LEVEL_ACCEPTABLE,
    LEVEL_GOOD,
    LEVEL_POOR,
    LEVEL_UNUSABLE,
    MIN_SHARPNESS,
    POOR_THRESHOLD,
    QUALITY_LEVELS,
    ImageQuality,
    measure_quality,
)


# ---------------------------------------------------------------------------
# The synthetic images
# ---------------------------------------------------------------------------

def _encode(image) -> bytes:
    """Encodes a numpy image as a PNG."""
    import cv2

    ok, buffer = cv2.imencode(".png", image)
    assert ok, "the test image could not be encoded"
    return buffer.tobytes()


def _sharp_card(width: int = 800, height: int = 500) -> bytes:
    """A sharp, well-exposed card that fills the frame.

    It is a white rectangle with black text-like strokes on it - the shape
    that a real card has, and the shape that gives the Laplacian a lot of
    edges to respond to.
    """
    import cv2
    import numpy as np

    image = np.full((height, width, 3), 60, dtype=np.uint8)

    # The card: a bright rectangle that covers most of the frame.
    image[20:height - 20, 40:width - 40] = 235

    # The "text": dark strokes, which are the edges the sharpness measures.
    for row in range(60, height - 60, 40):
        for column in range(80, width - 80, 60):
            image[row:row + 12, column:column + 40] = 20

    return _encode(image)


def _blurred_card(width: int = 800, height: int = 500) -> bytes:
    """The same card, blurred - the camera moved."""
    import cv2
    import numpy as np

    image = np.full((height, width, 3), 60, dtype=np.uint8)
    image[20:height - 20, 40:width - 40] = 235

    for row in range(60, height - 60, 40):
        for column in range(80, width - 80, 60):
            image[row:row + 12, column:column + 40] = 20

    # A big Gaussian kernel destroys the edges - and with them the sharpness.
    blurred = cv2.GaussianBlur(image, (41, 41), 0)

    return _encode(blurred)


def _dark_card(width: int = 800, height: int = 500) -> bytes:
    """A card that is too dark to read."""
    import cv2
    import numpy as np

    image = np.full((height, width, 3), 12, dtype=np.uint8)
    image[20:height - 20, 40:width - 40] = 45

    for row in range(60, height - 60, 40):
        for column in range(80, width - 80, 60):
            image[row:row + 12, column:column + 40] = 8

    return _encode(image)


def _flat_card(width: int = 800, height: int = 500) -> bytes:
    """A card with no contrast: every pixel is the same grey."""
    import numpy as np

    image = np.full((height, width, 3), 128, dtype=np.uint8)

    return _encode(image)


def _small_card(width: int = 800, height: int = 500) -> bytes:
    """A sharp card that occupies only a corner of the frame."""
    import cv2
    import numpy as np

    image = np.full((height, width, 3), 40, dtype=np.uint8)
    image[40:160, 40:240] = 235

    for row in range(60, 140, 40):
        for column in range(60, 220, 60):
            image[row:row + 12, column:column + 40] = 20

    return _encode(image)


# ---------------------------------------------------------------------------
# The measurements
# ---------------------------------------------------------------------------

def test_a_sharp_card_measures_well() -> None:
    quality = measure_quality(_sharp_card())

    assert quality is not None, "the measurement must work on a valid image"
    assert quality.sharpness > MIN_SHARPNESS, "a sharp card must not be reported as blurry"
    assert "blurry" not in quality.issues
    assert quality.level in (LEVEL_GOOD, LEVEL_ACCEPTABLE)


def test_a_blurred_card_is_reported_as_blurry() -> None:
    quality = measure_quality(_blurred_card())

    assert quality is not None
    assert "blurry" in quality.issues, "a blurred card must be reported as blurry"
    assert quality.sharpness < MIN_SHARPNESS
    assert quality.level in (LEVEL_POOR, LEVEL_UNUSABLE), (
        "a blurred card must not be reported as good - the OCR cannot read it"
    )


def test_a_dark_card_is_reported_as_too_dark() -> None:
    quality = measure_quality(_dark_card())

    assert quality is not None
    assert "too-dark" in quality.issues
    assert quality.level in (LEVEL_POOR, LEVEL_UNUSABLE)


def test_a_flat_card_is_reported_as_low_contrast() -> None:
    quality = measure_quality(_flat_card())

    assert quality is not None
    assert "low-contrast" in quality.issues
    assert quality.contrast < 0.08


def test_a_card_in_a_corner_is_reported_as_too_small() -> None:
    quality = measure_quality(_small_card())

    assert quality is not None
    assert "card-too-small" in quality.issues, (
        "a card that occupies a corner of the frame must be reported"
    )
    assert quality.coverage < 0.25


def test_the_coverage_of_a_full_card_is_high() -> None:
    quality = measure_quality(_sharp_card())

    assert quality is not None
    assert quality.coverage > 0.5, (
        "a card that fills the frame must have a high coverage"
    )


def test_the_brightness_of_a_well_exposed_card_is_in_the_band() -> None:
    quality = measure_quality(_sharp_card())

    assert quality is not None
    assert 0.18 <= quality.brightness <= 0.92


# ---------------------------------------------------------------------------
# The scoring
# ---------------------------------------------------------------------------

def test_the_score_is_between_zero_and_one() -> None:
    for image in (_sharp_card(), _blurred_card(), _dark_card(), _flat_card(), _small_card()):
        quality = measure_quality(image)

        assert quality is not None
        assert 0.0 <= quality.score <= 1.0
        assert quality.level in QUALITY_LEVELS


def test_a_sharp_card_scores_higher_than_a_blurred_one() -> None:
    sharp = measure_quality(_sharp_card())
    blurred = measure_quality(_blurred_card())

    assert sharp is not None and blurred is not None
    assert sharp.score > blurred.score, (
        "the score must separate a photo the OCR reads from one it does not"
    )


def test_the_level_is_a_closed_enumeration() -> None:
    quality = measure_quality(_sharp_card())

    assert quality is not None
    assert quality.level in QUALITY_LEVELS
    assert len(QUALITY_LEVELS) == 4, "the level set must stay closed - it is a metric label"


def test_the_thresholds_match_the_levels() -> None:
    """The boundaries of the score are the ones of the levels."""
    from app.quality import _level_of

    assert _level_of(GOOD_THRESHOLD) == LEVEL_GOOD
    assert _level_of(ACCEPTABLE_THRESHOLD) == LEVEL_ACCEPTABLE
    assert _level_of(POOR_THRESHOLD) == LEVEL_POOR
    assert _level_of(0.0) == LEVEL_UNUSABLE
    assert _level_of(1.0) == LEVEL_GOOD


# ---------------------------------------------------------------------------
# The advisory nature
# ---------------------------------------------------------------------------

def test_a_broken_image_returns_no_measurement_instead_of_failing() -> None:
    # The bytes are not an image at all. The measurement must return None -
    # the caller then behaves as if there were no measurement. A missing
    # measurement must NEVER fail a scan.
    assert measure_quality(b"not an image at all") is None


def test_an_empty_image_returns_no_measurement() -> None:
    assert measure_quality(b"") is None


def test_the_result_carries_no_personal_data() -> None:
    quality = measure_quality(_sharp_card())

    assert quality is not None
    payload = quality.to_dict()

    assert set(payload.keys()) == {
        "score", "level", "issues", "sharpness", "brightness", "contrast", "coverage",
    }

    # The issues are a closed enumeration of codes, not sentences with the
    # content of the image in them.
    for issue in quality.issues:
        assert isinstance(issue, str)
        assert issue in {
            "blurry", "too-dark", "overexposed", "low-contrast", "card-too-small",
        }


def test_the_json_shape_is_serialisable() -> None:
    import json

    quality = measure_quality(_sharp_card())

    assert quality is not None
    text = json.dumps(quality.to_dict())

    assert "score" in text
    assert "level" in text


# ---------------------------------------------------------------------------
# The endpoint
# ---------------------------------------------------------------------------

class _StubEngine:
    """A stand-in for the PaddleOCR engine."""

    def __init__(self) -> None:
        self.calls = 0

    def predict(self, image):
        self.calls += 1
        return [{"rec_texts": ["SỐ CCCD: 079095001234"], "rec_scores": [0.99]}]


class _StubWorker:
    """A worker that uses the stub engine.

    The interface mirrors the real `_EngineWorker`: a SYNCHRONOUS `predict`
    that the endpoint runs in the thread pool.
    """

    def __init__(self) -> None:
        self.engine = _StubEngine()
        self.state = "ready"
        self.state_error = None

    @property
    def queue_depth(self) -> int:
        return 0

    @property
    def in_flight(self) -> int:
        return 0

    @property
    def is_ready(self) -> bool:
        return True

    def predict(self, image, timeout: Optional[float] = None):
        return self.engine.predict(image)


def _install_stub(monkeypatch) -> None:
    worker = _StubWorker()
    monkeypatch.setattr(ocr_main, "_engine_worker", worker)
    monkeypatch.setattr(ocr_main, "_models_loaded", True)


def test_the_endpoint_returns_the_quality_next_to_the_fields(monkeypatch) -> None:
    _install_stub(monkeypatch)

    client = TestClient(ocr_main.app)
    response = client.post(
        "/ocr/identity-document",
        files={"front": ("front.png", _sharp_card(), "image/png")},
        data={"documentType": "CCCD"},
    )

    assert response.status_code == 200, response.text
    payload = response.json()

    assert "quality" in payload, "the response must carry the quality of the photo"
    quality = payload["quality"]

    assert 0.0 <= quality["score"] <= 1.0
    assert quality["level"] in QUALITY_LEVELS
    assert isinstance(quality["issues"], list)


def test_a_blurred_photo_still_produces_a_result(monkeypatch) -> None:
    """The warning is ADVISORY: a bad photo never blocks the scan.

    Refusing to scan a blurry photo would be worse than scanning it badly - the
    administrator may still be able to read the card, and the user has no way
    to fix a photo that the system refuses to look at.
    """
    _install_stub(monkeypatch)

    client = TestClient(ocr_main.app)
    response = client.post(
        "/ocr/identity-document",
        files={"front": ("front.png", _blurred_card(), "image/png")},
        data={"documentType": "CCCD"},
    )

    assert response.status_code == 200, (
        "a poor quality must never block the scan - the warning is advisory"
    )

    quality = response.json()["quality"]
    assert "blurry" in quality["issues"]
    assert quality["level"] in (LEVEL_POOR, LEVEL_UNUSABLE)


def test_the_quality_of_the_response_carries_no_personal_data(monkeypatch) -> None:
    _install_stub(monkeypatch)

    client = TestClient(ocr_main.app)
    response = client.post(
        "/ocr/identity-document",
        files={"front": ("front.png", _sharp_card(), "image/png")},
        data={"documentType": "CCCD"},
    )

    payload = response.json()
    quality_text = str(payload.get("quality"))

    # The recognised text of the card is in the response - but NOT in the
    # quality object. The quality says how good the photo is, never what is
    # on it.
    assert "079095001234" not in quality_text
