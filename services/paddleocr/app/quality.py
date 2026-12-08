"""The quality of an identity document photo (Phase 9, F-02).

The upload guard of Phase 3 rejects what is *technically* unusable - a file
that is too large, a pixel count that is a decompression bomb, a format the
decoder does not understand. But a photo of a card that is **blurry, dark,
glazed, cut off at the edge or taken at an angle** passes every technical
check and produces garbage OCR. The administrator finds out only when the
extracted fields are empty, which is after the wait, and with no explanation
of *why*.

This module measures the photo BEFORE the OCR and says what is wrong with it.

**Four components**, each cheap to compute and each with a clear meaning:

============  ==========================================  ==================
Component     How it is computed                           What it catches
============  ==========================================  ==================
Sharpness     the variance of the Laplacian of a gray     a blurred photo
Brightness    the mean of the grayscale histogram         too dark / blown out
Contrast      the standard deviation of the histogram     a flat, washed-out photo
Coverage      the area of the card in the frame           a card in a corner
============  ==========================================  ==================

**The score is advisory, never a gate.** A poor image does NOT block the
OCR: the administrator may still be able to read the card, and refusing to
scan would be worse than scanning badly. An unrecoverable error is an error;
a quality problem is a hint.

**Why here and not in the .NET API.** The API never sees the pixels - it
streams the file to Cloudinary and forwards it to the OCR service. The service
already decodes the image, so the cost of the four measurements is one extra
grayscale downscale - a few milliseconds on an image that takes seconds to OCR.

**Nothing here holds personal data.** The result is a score, a level and a
short list of issue codes. The image itself is never part of the result.
"""

from __future__ import annotations

from typing import Dict, List, Optional

# The quality levels. It is a CLOSED enumeration on purpose: it becomes a
# metric label and a badge class without any new plumbing, and a closed set
# cannot grow into an unbounded cardinality.
LEVEL_GOOD = "good"
LEVEL_ACCEPTABLE = "acceptable"
LEVEL_POOR = "poor"
LEVEL_UNUSABLE = "unusable"

QUALITY_LEVELS = (LEVEL_GOOD, LEVEL_ACCEPTABLE, LEVEL_POOR, LEVEL_UNUSABLE)

# The thresholds of the score. They are the boundaries of the levels.
#
#   >= 0.75  good        - the OCR will read it
#   >= 0.50  acceptable  - the OCR will read most of it
#   >= 0.25  poor        - the OCR will struggle, and the user should retake it
#   <  0.25  unusable    - the OCR has no chance
GOOD_THRESHOLD = 0.75
ACCEPTABLE_THRESHOLD = 0.50
POOR_THRESHOLD = 0.25

# The thresholds of the individual components.
#
# The sharpness threshold is the one that matters. The measure is the variance
# of the Laplacian, normalised by 1000: a real photo of a card lands around
# 1.0-3.0, and a blurred one below 0.05. The threshold was calibrated on the
# reference images of the test suite (see test_phase9.py).
MIN_SHARPNESS = 0.05
MIN_CONTRAST = 0.08

# The brightness band. Outside it, the photo is too dark to read or blown out.
MIN_BRIGHTNESS = 0.18
MAX_BRIGHTNESS = 0.92

# The coverage: the fraction of the frame the card must fill. A card that
# occupies less than a quarter of the frame is either far away or only a
# corner of it was photographed.
MIN_COVERAGE = 0.25

# The size of the working copy. The measurements do not need the full
# resolution - they need a consistent, cheap-to-compute image.
WORKING_WIDTH = 640


class ImageQuality:
    """The result of the measurement.

    It holds a score between 0 and 1, a level, and the list of the issues
    that were found. The issue codes are a closed enumeration too, so the
    frontend can map them to a message.
    """

    __slots__ = ("score", "level", "issues", "sharpness", "brightness", "contrast", "coverage")

    def __init__(
        self,
        score: float,
        level: str,
        issues: List[str],
        sharpness: float,
        brightness: float,
        contrast: float,
        coverage: float,
    ) -> None:
        self.score = score
        self.level = level
        self.issues = issues
        self.sharpness = sharpness
        self.brightness = brightness
        self.contrast = contrast
        self.coverage = coverage

    def to_dict(self) -> Dict[str, object]:
        """The JSON shape of the result."""
        return {
            "score": round(self.score, 3),
            "level": self.level,
            "issues": list(self.issues),
            "sharpness": round(self.sharpness, 3),
            "brightness": round(self.brightness, 3),
            "contrast": round(self.contrast, 3),
            "coverage": round(self.coverage, 3),
        }

    def __repr__(self) -> str:  # pragma: no cover - the debugging aid
        return f"ImageQuality(score={self.score:.2f}, level={self.level}, issues={self.issues})"


def _resize_to_width(gray: "object", width: int) -> "object":
    """Resizes a grayscale image so that its width is the given one.

    The height follows the aspect ratio.
    """
    import cv2

    height, current_width = gray.shape[:2]

    if current_width <= 0 or height <= 0:
        return gray

    if current_width <= width:
        # Already small enough - the measurement does not need it bigger.
        return gray

    scale = width / float(current_width)
    new_height = max(1, int(height * scale))

    # The interpolation matters: on a DOWNSCALE, INTER_AREA averages the
    # pixels of the source area, which removes the noise. INTER_LINEAR would
    # keep it, and the sharpness measurement would then read the noise of the
    # sensor instead of the blur of the photo.
    return cv2.resize(gray, (width, new_height), interpolation=cv2.INTER_AREA)


def measure_sharpness(gray: "object") -> float:
    """Measures the sharpness of a grayscale image.

    The measure is the variance of the Laplacian: the Laplacian is a
    high-pass filter, so it responds to the EDGES of the image, and the
    variance of its response is large when there are many sharp edges and
    small when the image is blurred.

    The value is normalised by 1000 so that a real photo of a card lands
    around 1.0-3.0 and a blurred one around 0.01 - the number is meaningful
    outside of this function too.
    """
    import cv2

    laplacian = cv2.Laplacian(gray, cv2.CV_64F)

    return min(10.0, float(laplacian.var()) / 1000.0)


def measure_brightness(gray: "object") -> float:
    """The mean brightness of a grayscale image, between 0 and 1."""
    import numpy as np

    return float(np.mean(gray)) / 255.0


def measure_contrast(gray: "object") -> float:
    """The contrast of a grayscale image, between 0 and 1.

    It is the standard deviation of the pixel values, normalised the same way
    as the brightness. A flat photo has a low standard deviation: every pixel
    is the same grey, and the OCR has nothing to separate the ink from the
    paper.
    """
    import numpy as np

    return min(1.0, float(np.std(gray)) / 255.0 * 3.0)


def measure_coverage(gray: "object") -> float:
    """The fraction of the frame that the card occupies.

    The card is a rectangle that lies INSIDE the frame, and the background
    (the desk, the table, the scanner lid) touches the edges of the photo.
    That is the discriminator, and it is the only one that works on a real
    photo: taking the LARGEST region would always return the background,
    because on a photo of a card on a desk the background is by far the
    biggest region.

    The measurement therefore:

    1. splits the image in two with Otsu's threshold (the automatic threshold
       of OpenCV - it finds the value that separates the two populations of
       pixels, which is exactly the card and the background);
    2. splits each side into its CONNECTED components;
    3. discards the components that touch ALL FOUR edges of the frame - those
       are the background;
    4. among the remaining ones, keeps the most RECTANGULAR and the largest;
    5. divides its area by the area of the frame.

    When no such component exists - a scan that fills the whole frame - the
    card fills the frame too, and the coverage is 1.
    """
    import cv2

    height, width = gray.shape[:2]
    total_area = float(height * width)

    if total_area <= 0:
        return 0.0

    # Otsu returns the threshold that maximises the between-class variance.
    _, binary = cv2.threshold(gray, 0, 255, cv2.THRESH_BINARY + cv2.THRESH_OTSU)

    best_area = 0.0

    for mask in (binary, cv2.bitwise_not(binary)):
        # The morph close fills the small holes of the text, so that the region
        # of the card is one blob and not a hundred small ones.
        kernel = cv2.getStructuringElement(cv2.MORPH_RECT, (9, 9))
        closed = cv2.morphologyEx(mask, cv2.MORPH_CLOSE, kernel)

        contours, _ = cv2.findContours(closed, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)

        for contour in contours:
            area = float(cv2.contourArea(contour))

            if area <= 0:
                continue

            x, y, box_width, box_height = cv2.boundingRect(contour)

            if box_width <= 0 or box_height <= 0:
                continue

            # The component touches the frame on this side?
            touches_left = x <= 1
            touches_right = x + box_width >= width - 1
            touches_top = y <= 1
            touches_bottom = y + box_height >= height - 1

            if touches_left and touches_right and touches_top and touches_bottom:
                # The background of the photo - it is the frame of the photo.
                continue

            # The rectangle test: the card is a filled rectangle, so its area
            # fills its own bounding box. A blob of text does not.
            fill_ratio = area / float(box_width * box_height)

            if fill_ratio < 0.7:
                continue

            best_area = max(best_area, area)

    if best_area <= 0:
        # No card inside the frame - the photo IS the card.
        return 1.0

    return min(1.0, best_area / total_area)


def measure_quality(raw: bytes) -> Optional[ImageQuality]:
    """Measures the quality of an image and returns the result.

    Returns ``None`` when the image cannot be decoded - the caller then
    behaves as if there were no measurement, because a missing measurement
    must never fail a scan.
    """
    try:
        import cv2
        import numpy as np

        buffer = np.frombuffer(raw, dtype=np.uint8)
        gray = cv2.imdecode(buffer, cv2.IMREAD_GRAYSCALE)

        if gray is None:
            return None

        working = _resize_to_width(gray, WORKING_WIDTH)

        sharpness = measure_sharpness(working)
        brightness = measure_brightness(working)
        contrast = measure_contrast(working)
        coverage = measure_coverage(working)

        return _build_result(sharpness, brightness, contrast, coverage)
    except Exception:  # noqa: BLE001 - a measurement must never fail a scan
        return None


# The score cap of each issue. A component that FAILS its threshold caps the
# score: a perfectly exposed, well-framed but BLURRY photo must not score
# "acceptable", because the OCR cannot read a blurred photo at all.
#
# The cap is the top of the band the issue deserves:
#   blurry        -> poor        (the OCR struggles)
#   too-dark      -> poor        (the OCR struggles)
#   overexposed   -> poor        (the OCR struggles)
#   low-contrast  -> poor        (the OCR struggles)
#   card-too-small-> acceptable  (the card is small, but it is readable)
_CAP_BY_ISSUE = {
    "blurry": 0.40,
    "too-dark": 0.45,
    "overexposed": 0.45,
    "low-contrast": 0.45,
    "card-too-small": 0.70,
}

# When a component is not just below its threshold but SEVERELY below it
# (below half of it), the score is capped in the "unusable" band: there is
# nothing to read in such a photo.
#
# The card size is EXEMPT from this rule: a card that is small in the frame
# is still a card that can be read - the OCR does not care how much of the
# frame the card fills, it cares about the pixels of the card itself. Only
# the sharpness, the brightness and the contrast can make a photo
# unreadable.
_SEVERE_CAP = POOR_THRESHOLD - 0.01
_SEVERE_ISSUES = ("blurry", "too-dark", "overexposed", "low-contrast")

# The fraction of the threshold below which a failure is "severe".
_SEVERE_RATIO = 0.5


def _build_result(
    sharpness: float,
    brightness: float,
    contrast: float,
    coverage: float,
) -> ImageQuality:
    """Turns the four measurements into a score, a level and the issues.

    The function is separated from the measurement so that the SCORING can be
    tested without an image - the thresholds are the part that has a
    business meaning, and they must be verifiable.
    """
    issues: List[str] = []

    # ---- the individual issues, with the severity of each of them ----
    #
    # The severity is how far the component is BELOW its threshold: 0 means
    # "just below", 1 means "completely missing".
    severities: Dict[str, float] = {}

    if sharpness < MIN_SHARPNESS:
        issues.append("blurry")
        severities["blurry"] = 1.0 - (sharpness / MIN_SHARPNESS)

    if brightness < MIN_BRIGHTNESS:
        issues.append("too-dark")
        severities["too-dark"] = 1.0 - (brightness / MIN_BRIGHTNESS)
    elif brightness > MAX_BRIGHTNESS:
        issues.append("overexposed")
        severities["overexposed"] = 1.0 - ((1.0 - brightness) / (1.0 - MAX_BRIGHTNESS))

    if contrast < MIN_CONTRAST:
        issues.append("low-contrast")
        severities["low-contrast"] = 1.0 - (contrast / MIN_CONTRAST)

    if coverage < MIN_COVERAGE:
        issues.append("card-too-small")
        severities["card-too-small"] = 1.0 - (coverage / MIN_COVERAGE)

    # ---- the score ----
    #
    # Each component contributes a "goodness" between 0 and 1, and the score
    # is the weighted average of them.
    #
    # The sharpness is the heaviest: a blurred photo fails whatever the
    # other three say. The brightness and the contrast are lighter, because
    # the preprocessing of the OCR (the CLAHE) already fixes a lot of them.
    score = (
        0.45 * _clamp(sharpness / (MIN_SHARPNESS * 2.0))
        + 0.20 * _brightness_goodness(brightness)
        + 0.20 * _clamp(contrast / (MIN_CONTRAST * 2.5))
        + 0.15 * _clamp(coverage / (MIN_COVERAGE * 2.0))
    )

    score = _clamp(score)

    # ---- the caps ----
    #
    # A failing component caps the score. The weighted average alone would
    # let a good-looking photo with one fatal flaw score "acceptable", and
    # that is exactly the photo the administrator must NOT trust.
    for issue, severity in severities.items():
        cap = _CAP_BY_ISSUE.get(issue, ACCEPTABLE_THRESHOLD)

        if issue in _SEVERE_ISSUES and severity >= _SEVERE_RATIO:
            cap = _SEVERE_CAP

        score = min(score, cap)

    score = _clamp(score)

    level = _level_of(score)

    return ImageQuality(score, level, issues, sharpness, brightness, contrast, coverage)


def _brightness_goodness(brightness: float) -> float:
    """The goodness of a brightness value.

    A photo inside the readable band is perfect. Below it, the goodness falls
    with the darkness; above it, it falls with the overexposure. The fall is
    quadratic, so that a photo that is JUST outside the band is already
    visibly degraded.
    """
    if brightness < MIN_BRIGHTNESS:
        return _clamp(brightness / MIN_BRIGHTNESS) ** 2

    if brightness > MAX_BRIGHTNESS:
        return _clamp((1.0 - brightness) / (1.0 - MAX_BRIGHTNESS)) ** 2

    return 1.0


def _clamp(value: float) -> float:
    """Keeps a value between 0 and 1."""
    return max(0.0, min(1.0, value))


def _level_of(score: float) -> str:
    """The level of a score."""
    if score >= GOOD_THRESHOLD:
        return LEVEL_GOOD
    if score >= ACCEPTABLE_THRESHOLD:
        return LEVEL_ACCEPTABLE
    if score >= POOR_THRESHOLD:
        return LEVEL_POOR
    return LEVEL_UNUSABLE
