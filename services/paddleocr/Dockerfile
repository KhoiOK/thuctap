# syntax=docker/dockerfile:1
#
# The PaddleOCR service - the microservice that reads the pixels of a Vietnamese
# identity card.
#
# The image is built for a CPU-only server with a low RAM budget, so:
#   - the PaddlePaddle wheel is CPU-only (no CUDA libraries, ~2 GB smaller),
#   - the model weights are baked into the image, so a container restart does
#     NOT download them again (see the note on `PADDLE_PDX_MODEL_SOURCE`),
#   - the thread counts are capped, so the service does not oversubscribe the
#     CPU of a small server,
#   - the build is MULTI-STAGE (audit finding P2-08): the pip cache and the
#     build tools of the first stage do not travel to the runtime.
#
# Build:
#   docker build -t thuctap-paddleocr services/paddleocr
#
# Run (single worker! One engine costs ~400 MB of RAM - see the report):
#   docker run -p 8100:8100 --cpus=4 --memory=1g thuctap-paddleocr

# ===========================================================================
# Stage 1 - the dependencies and the model weights.
# ===========================================================================
FROM python:3.11-slim AS build

ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    PIP_NO_CACHE_DIR=1 \
    PIP_DISABLE_PIP_VERSION_CHECK=1 \
    # The model weights are baked into the image (see below), so the service
    # never reaches out to the network at runtime.
    PADDLE_PDX_MODEL_SOURCE=bos \
    PADDLE_PDX_CACHE_HOME=/app/.paddlex

WORKDIR /app

# OpenCV needs libGL/libglib; PaddlePaddle needs libgomp (OpenMP).
RUN apt-get update \
    && apt-get install -y --no-install-recommends libgl1 libglib2.0-0 libgomp1 \
    && rm -rf /var/lib/apt/lists/*

# The packages go into a virtual environment, which the runtime stage copies
# whole. The runtime therefore keeps the exact same packages and needs
# neither pip nor the build cache.
RUN python -m venv /opt/venv
ENV PATH="/opt/venv/bin:$PATH"

COPY requirements.txt ./

# ---------------------------------------------------------------------------
# The install is HASH-CHECKED (audit finding P2-09).
#
# --require-hashes makes pip verify the SHA-256 of every distribution file
# against the list in requirements.txt. A package whose hash does not match
# is REJECTED and the build fails.
#
# This is the second half of the supply-chain protection: the pin says "this
# version", and the hash says "this exact file, the one that was reviewed".
#
# --only-binary=:all: refuses to build a package from its source. The
# containers only ever run a wheel, and a source build would need a compiler
# and a toolchain in the image.
# ---------------------------------------------------------------------------
RUN pip install --no-cache-dir --require-hashes --only-binary=:all: -r requirements.txt

COPY app ./app

# ---------------------------------------------------------------------------
# Bake the model weights into the image.
#
# Without this the container downloads ~30 MB of weights on EVERY start, which
# delays the first request and needs an outbound connection. Downloading them
# during the build makes the startup deterministic and offline-capable.
#
# The models are stored in the cache directory of PaddleX, so the service can
# find them without any download at runtime.
# ---------------------------------------------------------------------------
RUN python - <<'PY'
import os
from paddleocr import PaddleOCR

# The exact models the service uses (see `_create_engine` in app/main.py):
#   - the orientation classifier (rotates a sideways card upright)
#   - the server text detector (the accuracy of the mobile detector is not
#     enough on a real photo - see the report)
#   - the Vietnamese recognizer
PaddleOCR(
    lang="vi",
    use_doc_orientation_classify=True,
    use_doc_unwarping=False,
    use_textline_orientation=False,
    text_det_limit_side_len=960,
    text_det_limit_type="max",
)
print("the model weights are baked into the image")
PY

# ===========================================================================
# Stage 2 - the runtime.
#
# Only the virtual environment, the application and the model weights travel
# here. The pip cache, the build tools and the intermediate layers do not.
# ===========================================================================
FROM python:3.11-slim AS runtime

ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    PIP_NO_CACHE_DIR=1 \
    PIP_DISABLE_PIP_VERSION_CHECK=1 \
    # The model weights are baked into the image (see below), so the service
    # never reaches out to the network at runtime.
    PADDLE_PDX_MODEL_SOURCE=bos \
    PADDLE_PDX_CACHE_HOME=/app/.paddlex \
    # ---- the inference runtime ----
    # The oneDNN primitive cache is the biggest RAM consumer of the runtime:
    # the default (10) costs ~791 MB of idle RSS, with 1 it is ~646 MB - and
    # the scan is FASTER with the small cache as well.
    OCR_MKLDNN_CACHE_CAPACITY=1 \
    # The inference may use 4 threads. The default (10) starves the event loop
    # of the web server, so `/health` was slow while a scan was running.
    OCR_CPU_THREADS=4 \
    # The detector resolution. 960/"max" was measured against the golden test
    # set: the field accuracy is 94.1 % (the library default of 64/"min" gives
    # 64.7 % and drops the small print of the card).
    OCR_DET_LIMIT_SIDE_LEN=960 \
    OCR_DET_LIMIT_TYPE=max \
    # The backpressure: how many requests may wait for the engine, and how
    # long a request may wait for its turn.
    OCR_MAX_PENDING_REQUESTS=2 \
    OCR_QUEUE_TIMEOUT_SECONDS=120 \
    # The upload protection: the largest accepted upload and the largest
    # accepted pixel count. A file that exceeds either is rejected with 413
    # BEFORE it is decoded, so a decompression bomb never reaches the RAM.
    OCR_MAX_UPLOAD_BYTES=10485760 \
    OCR_MAX_PIXELS=40000000 \
    # OpenCV / OpenMP must not spawn more threads than the service may use.
    OMP_NUM_THREADS=4 \
    OPENBLAS_NUM_THREADS=4 \
    MKL_NUM_THREADS=4

WORKDIR /app

# The runtime needs the SAME shared libraries as the build stage - OpenCV
# needs libGL/libglib, PaddlePaddle needs libgomp (OpenMP). They are the
# only apt packages, and they are the reason the image is not "distroless".
RUN apt-get update \
    && apt-get install -y --no-install-recommends libgl1 libglib2.0-0 libgomp1 \
    && rm -rf /var/lib/apt/lists/*

# The virtual environment, the application and the baked model weights.
COPY --from=build /opt/venv /opt/venv
COPY --from=build /app/app ./app
COPY --from=build /app/.paddlex ./.paddlex

ENV PATH="/opt/venv/bin:$PATH"

# ---------------------------------------------------------------------------
# The container runs as a NON-ROOT user (audit finding P2-08).
#
# The service has no reason to be root: it reads an uploaded image, runs an
# inference and returns a result. A container escape that landed on a root
# process inside the container would be one step away from the root of the
# host.
#
# The user is created with a fixed UID so the ownership of the mounted volumes
# is deterministic.
# ---------------------------------------------------------------------------
RUN groupadd --gid 10001 ocr \
    && useradd --uid 10001 --gid 10001 --no-create-home --shell /usr/sbin/nologin ocr \
    && chown -R ocr:ocr /app
USER ocr

EXPOSE 8100

# The health check asks the READINESS probe: it answers 503 until the model is
# loaded and the engine thread is alive, so the container is only reported as
# healthy once it can actually run a scan. `/health/live` (which only checks
# that the process answers) would report a container as healthy while its
# model is still loading.
#
# The start period covers the model load (~11 s on the reference machine).
HEALTHCHECK --interval=30s --timeout=10s --start-period=120s --retries=3 \
    CMD python -c "import urllib.request,sys; sys.exit(0 if urllib.request.urlopen('http://localhost:8100/health/ready', timeout=5).status == 200 else 1)"

# ONE worker: the engine is loaded per worker, so a second worker would double
# the RAM for no gain (the engine itself serializes the requests anyway).
CMD ["uvicorn", "app.main:app", "--host", "0.0.0.0", "--port", "8100", "--workers", "1"]
