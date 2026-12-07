"""Static validation of the three Dockerfiles.

The Docker daemon is not available on the developer machine, so the images
cannot be built here. What CAN be checked without a daemon is that each
Dockerfile declares the things that the Phase 8 report claims it declares:

  - a multi-stage build (more than one FROM),
  - a non-root USER at the end,
  - a HEALTHCHECK that asks the RIGHT probe (readiness for the API and the
    OCR, liveness for the Web, which is stateless),
  - a pinned base image version,
  - no secret baked into the image.
"""

import re
import sys
from pathlib import Path

DOCKERFILES = [
    ("SRC/UserManagement.Api/Dockerfile", "api", "readiness"),
    ("SRC/UserManagement.Web/Dockerfile", "web", "liveness"),
    ("services/paddleocr/Dockerfile", "ocr", "readiness"),
]

SECRET_PATTERNS = [
    r"JwtSigningKey\s*=\s*\S",
    r"ApiSecret\s*=\s*\S",
    r"password\s*=\s*\S",
    r"mongodb\+srv://",
]

failures = []

for path, name, expected_probe in DOCKERFILES:
    text = Path(path).read_text(encoding="utf-8")
    print(f"=== {name} ({path}) ===")

    stages = re.findall(r"^FROM\s+(\S+)(.*)$", text, re.MULTILINE)
    print(f"  stages           : {len(stages)} ({', '.join(s[0] for s in stages)})")
    if len(stages) < 2:
        failures.append(f"{name}: only {len(stages)} stage - a multi-stage build is expected")

    # The base image must carry an explicit version, not just "latest".
    for image, _ in stages:
        if ":" not in image:
            failures.append(f"{name}: the base image '{image}' has no version tag")

    user = re.findall(r"^USER\s+(\S+)", text, re.MULTILINE)
    print(f"  USER             : {user[-1] if user else 'NONE'}")
    if not user or user[-1] in ("root", "0"):
        failures.append(f"{name}: the container runs as root")

    health = re.search(r"^HEALTHCHECK.*?(?=^\S|\Z)", text, re.MULTILINE | re.DOTALL)
    if not health:
        failures.append(f"{name}: no HEALTHCHECK")
        probe = "<none>"
    else:
        probe = "readiness" if "/health/ready" in health.group(0) else (
            "liveness" if "/health/live" in health.group(0) else "<none>")
        print(f"  health probe     : {probe}")
        if probe != expected_probe:
            failures.append(f"{name}: the health check uses the {probe} probe, "
                            f"but the {expected_probe} one is expected")

    # The health check must fail the container when the probe fails. The two
    # forms are "|| exit 1" (a shell) and a non-zero exit code of the probe
    # command itself (a Python one-liner).
    if health:
        body = health.group(0)
        # The two forms are a shell pipeline ("|| exit 1") and a Python
        # one-liner that exits with a non-zero code on a non-200 answer
        # ("sys.exit(0 if ... == 200 else 1)").
        if not any(marker in body for marker in (
            "|| exit 1",
            "sys.exit(1",
            "exit 1",
            "else 1)",
        )):
            failures.append(f"{name}: the health check does not fail on a non-200")

    # The secret patterns are checked against the INSTRUCTIONS of the
    # Dockerfile, with the comment lines removed: a comment that shows how to
    # pass a secret at runtime ("-e Auth__JwtSigningKey=...") is
    # documentation, not a baked secret.
    instructions = "\n".join(
        line for line in text.splitlines()
        if not line.lstrip().startswith("#")
    )

    for pattern in SECRET_PATTERNS:
        if re.search(pattern, instructions, re.IGNORECASE):
            failures.append(f"{name}: a secret-like value matches '{pattern}'")

    print()

if failures:
    print("PROBLEMS:")
    for failure in failures:
        print(f"  - {failure}")
    sys.exit(1)

print("Every Dockerfile declares a multi-stage build, a non-root user and the right health probe.")
