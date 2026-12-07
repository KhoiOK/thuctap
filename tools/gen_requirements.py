"""Generate the pinned requirements file with the REAL hashes from PyPI.

The audit finding P2-09 says the dependency set must be pinned and
hash-checked. A hash that is invented by hand is worse than no hash at all:
the install would fail with a confusing "THESE PACKAGES DO NOT MATCH THE
HASHES" error. So the hashes are fetched from the PyPI API.
"""

import json
import urllib.request

PACKAGES = [
    ("fastapi", "0.115.6"),
    ("uvicorn", "0.32.1"),
    ("paddleocr", "3.2.0"),
    ("paddlepaddle", "3.0.0"),
    ("opencv-python-headless", "4.10.0.84"),
    ("numpy", "2.1.3"),
    ("python-multipart", "0.0.20"),
    ("pillow", "11.0.0"),
]

HEADER = """# ============================================================================
#  The dependencies of the OCR service — PINNED and HASH-CHECKED
#  (audit finding P2-09).
#
#  Every version is pinned to an EXACT version, and every distribution file
#  carries its SHA-256, so the install is verified with --require-hashes.
#
#  Why both:
#    - an exact pin means a rebuild produces the SAME image. A range
#      ("fastapi==0.115.*") resolves to a different version the day a patch
#      is released, and the image that passed the tests is not the image that
#      gets deployed.
#    - the hash means the package that is downloaded is the package that was
#      reviewed. Without it, a compromised or hijacked package on the index
#      would be installed silently - and this service processes ID card
#      images, so it is an attractive target.
#
#  HOW TO UPDATE:
#    1. Change the version below.
#    2. Run:  python tools/gen_requirements.py
#       (it fetches the real hashes from the PyPI API and rewrites the file)
#    3. Commit the regenerated file.
#
#  The list holds the hashes of EVERY distribution file of that version (the
#  wheels of every platform and the sdist), so pip can pick the one that
#  matches the platform it runs on.
# ============================================================================

"""

FOOTER = """
# The web framework. The Web tier of the API calls this service over HTTP.
fastapi==0.115.6
"""

GROUPS = [
    (
        "# ---- the web framework ----------------------------------------------------\n"
        "# The service exposes the scan endpoint over HTTP.\n",
        ["fastapi", "uvicorn"],
    ),
    (
        "# ---- the OCR engine --------------------------------------------------------\n"
        "# The engine is the expensive one: the CPU-only wheel of PaddlePaddle is\n"
        "# ~200 MB (the CUDA one is ~2 GB and is not used — the deployment is CPU-only).\n",
        ["paddleocr", "paddlepaddle"],
    ),
    (
        "# ---- the imaging -----------------------------------------------------------\n",
        ["opencv-python-headless", "numpy"],
    ),
    (
        "# ---- the upload parsing ----------------------------------------------------\n",
        ["python-multipart"],
    ),
    (
        "# ---- the test rendering ----------------------------------------------------\n"
        "# Only needed by make_test_cccd.py, which renders the synthetic CCCD cards used\n"
        "# by the live OCR smoke test. It draws Vietnamese diacritics, so it needs a\n"
        "# Unicode-capable font (Pillow) rather than OpenCV's putText.\n",
        ["pillow"],
    ),
]


def hashes_for(name, version):
    url = f"https://pypi.org/pypi/{name}/{version}/json"
    with urllib.request.urlopen(url, timeout=60) as response:
        payload = json.load(response)

    # The sdists and the wheels, deduped. pip picks the one that matches its
    # platform, and --require-hashes accepts the file if ANY of the listed
    # hashes matches.
    seen = []
    for entry in payload["urls"]:
        digest = entry["digests"]["sha256"]
        if digest not in seen:
            seen.append(digest)

    return sorted(seen)


def main():
    lines = [HEADER]
    versions = dict(PACKAGES)

    for comment, names in GROUPS:
        lines.append(comment)
        for name in names:
            version = versions[name]
            hashes = hashes_for(name, version)
            lines.append(f"{name}=={version} \\")
            for index, digest in enumerate(hashes):
                suffix = "" if index == len(hashes) - 1 else " \\"
                lines.append(f"    --hash=sha256:{digest}{suffix}")
        lines.append("")

    with open("services/paddleocr/requirements.txt", "w", encoding="utf-8", newline="\n") as handle:
        handle.write("\n".join(lines).rstrip() + "\n")

    print("requirements.txt regenerated with the real hashes.")


if __name__ == "__main__":
    main()
