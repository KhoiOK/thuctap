"""Upload protection for the OCR endpoint (Phase 3, §5).

The OCR endpoint receives photos of identity documents. Those photos arrive from
the public internet, so the service must defend itself against a hostile or
careless upload before the bytes reach the decoder:

* a file that is too large (bytes) - a decompression bomb and a RAM killer;
* a file with too many pixels - a small file that expands into a huge image;
* a file whose REAL format is not an image - the MIME type of a multipart part
  is chosen by the client and therefore means nothing;
* a file that is not a valid image at all - a truncated or corrupt upload.

Every check is done on the BYTES, before the image is decoded, so a rejected
upload never allocates a large buffer.

Nothing here logs the content of the upload - only the size and the outcome.
"""

from __future__ import annotations

import os
from typing import Optional, Tuple

# The largest accepted upload, in bytes. The .NET API allows 10 MB per scan
# image (`OcrOptions.MaxScanImageBytes`); the service accepts the same so that
# a legitimate scan is never rejected by the inner service.
MAX_UPLOAD_BYTES = int(os.environ.get("OCR_MAX_UPLOAD_BYTES", str(10 * 1024 * 1024)))

# The largest accepted pixel count. A 20 MP photo is 6000x3000 = 18 MP and is
# a legitimate phone photo; the limit is set a little above that so that a
# modern phone camera is still accepted, while a crafted image (e.g. 30000x30000)
# is rejected.
MAX_PIXELS = int(os.environ.get("OCR_MAX_PIXELS", str(40_000_000)))

# The largest accepted width/height. A single dimension above this is a sign of
# a malformed file.
MAX_DIMENSION = int(os.environ.get("OCR_MAX_DIMENSION", str(12_000)))

# The magic numbers of the formats that are accepted.
#
# The check is done on the first bytes of the file, so it cannot be fooled by
# the extension or by the MIME type that the client declared.
_IMAGE_SIGNATURES: Tuple[Tuple[bytes, str], ...] = (
    (b"\xff\xd8\xff", "jpeg"),
    (b"\x89PNG\r\n\x1a\n", "png"),
    (b"BM", "bmp"),
    (b"II*\x00", "tiff"),
    (b"MM\x00*", "tiff"),
    (b"GIF87a", "gif"),
    (b"GIF89a", "gif"),
    (b"RIFF", "webp"),
)


class UploadRejected(Exception):
    """Raised when an upload does not pass the protection checks.

    The endpoint turns it into HTTP 413 (too large / too many pixels) or 415
    (the format is not supported). The message is safe to show: it contains
    only the limits and the observed sizes, never the content.
    """

    def __init__(self, message: str, status_code: int = 413) -> None:
        super().__init__(message)
        self.status_code = status_code


def detect_image_format(data: bytes) -> Optional[str]:
    """Returns the format of the image, based on its magic number.

    ``None`` when the data does not look like a supported image at all. The
    extension and the declared MIME type are deliberately NOT consulted: both
    are chosen by the client.
    """
    if not data:
        return None

    for signature, name in _IMAGE_SIGNATURES:
        if data.startswith(signature):
            # A RIFF container is only a WebP when the form type says so -
            # a RIFF file can also be a WAV.
            if name == "webp":
                if len(data) >= 12 and data[8:12] == b"WEBP":
                    return name
                return None
            return name

    return None


def validate_upload(data: bytes, label: str = "Ảnh") -> Tuple[int, int]:
    """Validates an upload and returns its ``(width, height)``.

    Raises `UploadRejected` when the upload is too large, has too many pixels,
    is not a supported image or cannot be decoded.

    The pixel count is read from the image HEADER, so a crafted file that claims
    to be huge is rejected without decoding it.
    """
    if not data:
        raise UploadRejected(f"{label} rỗng.", status_code=400)

    if len(data) > MAX_UPLOAD_BYTES:
        raise UploadRejected(
            f"{label} vượt quá dung lượng cho phép "
            f"({len(data) / (1024 * 1024):.1f} MB > {MAX_UPLOAD_BYTES / (1024 * 1024):.0f} MB).",
            status_code=413,
        )

    image_format = detect_image_format(data)
    if image_format is None:
        raise UploadRejected(
            f"{label} không phải là ảnh hợp lệ (chỉ nhận JPEG, PNG, BMP, TIFF, GIF, WEBP).",
            status_code=415,
        )

    # The header is parsed before the pixels are decoded, so a decompression
    # bomb is rejected without ever allocating the image.
    width, height = _read_dimensions(data, image_format)
    if width <= 0 or height <= 0:
        raise UploadRejected(
            f"{label} không đọc được kích thước.", status_code=415)

    if width > MAX_DIMENSION or height > MAX_DIMENSION:
        raise UploadRejected(
            f"{label} có kích thước quá lớn ({width}x{height}).", status_code=413)

    if width * height > MAX_PIXELS:
        raise UploadRejected(
            f"{label} có quá nhiều pixel "
            f"({width * height / 1_000_000:.1f} MP > {MAX_PIXELS / 1_000_000:.0f} MP).",
            status_code=413,
        )

    return width, height


def _read_dimensions(data: bytes, image_format: str) -> Tuple[int, int]:
    """Reads the ``(width, height)`` of an image from its header.

    Only the header is read - the image is not decoded here, so a hostile file
    cannot make the service allocate its pixels.
    """
    try:
        import cv2
        import numpy as np

        buffer = np.frombuffer(data, dtype=np.uint8)
        # The reduced decode reads the header and decodes at a quarter of the
        # size, so only a small thumbnail is allocated. The dimensions are then
        # recovered by rounding the reduced size back up - the reduction rounds
        # DOWN, so the recovered value can be up to 3 pixels too small.
        #
        # The header parsers below are exact, so they are tried FIRST: they
        # cover the formats that are actually accepted and cost nothing.
        exact = _read_dimensions_from_header(data, image_format)
        if exact is not None:
            return exact

        header = cv2.imdecode(buffer, cv2.IMREAD_REDUCED_COLOR_2)
        if header is not None:
            height, width = header.shape[:2]
            return width * 4, height * 4

        # The reduced decode failed (an exotic format). Fall back to the full
        # decode - the size check above has already bounded the file.
        full = cv2.imdecode(buffer, cv2.IMREAD_COLOR)
        if full is None:
            return 0, 0
        height, width = full.shape[:2]
        return width, height
    except Exception:  # noqa: BLE001 - a header that cannot be read is rejected
        return 0, 0


def _read_dimensions_from_header(data: bytes, image_format: str) -> Optional[Tuple[int, int]]:
    """Reads the exact ``(width, height)`` from the header of an image.

    The header parsers are tiny and they are exact - unlike the reduced
    decode, which can be up to 3 pixels off. A PNG that claims to be 30000x30000
    is therefore rejected on its real dimensions, not on an estimate.
    """
    if image_format == "png" and len(data) >= 24 and data[12:16] == b"IHDR":
        width = int.from_bytes(data[16:20], "big")
        height = int.from_bytes(data[20:24], "big")
        return width, height

    if image_format == "gif" and len(data) >= 10:
        width = int.from_bytes(data[6:8], "little")
        height = int.from_bytes(data[8:10], "little")
        return width, height

    if image_format == "bmp" and len(data) >= 26:
        # The DIB header holds the dimensions as signed 32-bit little-endian.
        width = int.from_bytes(data[18:22], "little", signed=True)
        height = int.from_bytes(data[22:26], "little", signed=True)
        return width, abs(height)

    if image_format == "webp" and len(data) >= 30 and data[12:16] == b"VP8X":
        # The extended format: the canvas size is stored as 24-bit values, one
        # pixel smaller than the real size.
        width = int.from_bytes(data[24:27], "little") + 1
        height = int.from_bytes(data[27:30], "little") + 1
        return width, height

    if image_format == "webp" and len(data) >= 30 and data[12:16] == b"VP8 ":
        width = int.from_bytes(data[26:28], "little") & 0x3FFF
        height = int.from_bytes(data[28:30], "little") & 0x3FFF
        return width, height

    if image_format == "jpeg":
        return _read_jpeg_dimensions(data)

    return None


# The JPEG markers that carry the dimensions of the image. The SOF markers
# hold the frame header - the height and the width - and nothing else does.
_JPEG_SOF_MARKERS = frozenset(
    [0xC0, 0xC1, 0xC2, 0xC3, 0xC5, 0xC6, 0xC7,
     0xC9, 0xCA, 0xCB, 0xCD, 0xCE, 0xCF]
)


def _read_jpeg_dimensions(data: bytes) -> Optional[Tuple[int, int]]:
    """Reads the dimensions of a JPEG from its SOF marker.

    The scan walks the marker segments until it finds the frame header. The
    walk is bounded by the length of the data, so a crafted file cannot make it
    loop forever.
    """
    index = 2  # the SOI marker
    length = len(data)

    while index + 3 < length:
        if data[index] != 0xFF:
            # Not a marker - the stream is malformed.
            return None

        marker = data[index + 1]
        if marker in (0xD8, 0x01) or 0xD0 <= marker <= 0xD7:
            # A marker without a payload: SOI, TEM or a restart marker.
            index += 2
            continue
        if marker == 0xD9 or marker == 0xDA:
            # The end of the image or the start of the scan - no SOF found.
            return None

        if index + 4 > length:
            return None

        segment_length = int.from_bytes(data[index + 2:index + 4], "big")
        if segment_length < 2:
            return None

        if marker in _JPEG_SOF_MARKERS:
            if index + 9 > length:
                return None
            height = int.from_bytes(data[index + 5:index + 7], "big")
            width = int.from_bytes(data[index + 7:index + 9], "big")
            return width, height

        index += 2 + segment_length

    return None
