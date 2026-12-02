"""The Phase 4 test suite: the correlation id of the OCR service.

Phase 4 made the request traceable across the services: the .NET API forwards
its correlation id to the OCR service, and the OCR service echoes it back in
every response.

These tests cover:

1. The correlation id is taken from the `X-Request-Id` header when it is valid.
2. A malformed or hostile header is REPLACED, never echoed - the value ends up
   in a response header and in a log line, so it must not be injectable.
3. Every response carries the id, including the health probes.

Run with:  python test_phase4.py
"""
from __future__ import annotations

import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))

from starlette.testclient import TestClient

import app.main as ocr_main

CORRELATION_HEADER = "X-Request-Id"


def _client() -> TestClient:
    """A test client that does NOT run the startup event.

    The startup event loads the REAL PaddleOCR model (~11 s and ~650 MB), and it
    would replace the stub worker that the tests install. The client is built
    without the context manager, so no startup or shutdown event is fired.
    """
    return TestClient(ocr_main.app)


# ---------------------------------------------------------------------------
# 1. The correlation id is taken from the header
# ---------------------------------------------------------------------------


def test_a_valid_correlation_id_is_echoed_back() -> None:
    """A valid id of the caller is kept, so a trace survives across the services."""
    client = _client()
    response = client.get("/health/live", headers={CORRELATION_HEADER: "trace-abc-123"})

    assert response.status_code == 200
    assert response.headers.get(CORRELATION_HEADER) == "trace-abc-123"


def test_a_missing_correlation_id_is_generated() -> None:
    """A request without the header still gets a traceable id."""
    client = _client()
    response = client.get("/health/live")

    assert response.status_code == 200
    generated = response.headers.get(CORRELATION_HEADER)
    assert generated, "the response must carry a correlation id"
    assert len(generated) <= 128, "the id must be bounded"


# ---------------------------------------------------------------------------
# 2. A hostile header is replaced, never echoed
# ---------------------------------------------------------------------------


def test_a_correlation_id_with_a_newline_is_replaced() -> None:
    """A CR/LF in the id would forge a log line. It must be dropped."""
    client = _client()
    response = client.get("/health/live", headers={CORRELATION_HEADER: "bad\r\nforged"})

    echoed = response.headers.get(CORRELATION_HEADER, "")
    assert "forged" not in echoed, "the hostile value must not be echoed"
    assert echoed != "bad\r\nforged"


def test_a_correlation_id_with_a_space_is_replaced() -> None:
    """A space would break the header. It must be dropped."""
    client = _client()
    response = client.get("/health/live", headers={CORRELATION_HEADER: "bad value"})

    echoed = response.headers.get(CORRELATION_HEADER, "")
    assert echoed != "bad value"


def test_an_overlong_correlation_id_is_replaced() -> None:
    """An unbounded id would bloat every log line that carries it."""
    client = _client()
    response = client.get("/health/live", headers={CORRELATION_HEADER: "a" * 500})

    echoed = response.headers.get(CORRELATION_HEADER, "")
    assert len(echoed) <= 128, "the id must be bounded"


# ---------------------------------------------------------------------------
# 3. Every response carries the id
# ---------------------------------------------------------------------------


def test_the_readiness_probe_also_carries_the_id() -> None:
    """Even a 503 of the readiness probe must be traceable."""
    client = _client()
    response = client.get("/health/ready", headers={CORRELATION_HEADER: "trace-ready-1"})

    assert response.headers.get(CORRELATION_HEADER) == "trace-ready-1"


def test_the_metrics_endpoint_also_carries_the_id() -> None:
    """The Prometheus scrape must be traceable too."""
    client = _client()
    response = client.get("/metrics", headers={CORRELATION_HEADER: "trace-metrics-1"})

    assert response.status_code == 200
    assert response.headers.get(CORRELATION_HEADER) == "trace-metrics-1"


# ---------------------------------------------------------------------------
# 4. The resolver itself
# ---------------------------------------------------------------------------


def test_the_resolver_accepts_the_safe_characters() -> None:
    """Letters, digits, dashes and underscores are all safe."""
    assert ocr_main._resolve_correlation_id(
        _FakeRequest({CORRELATION_HEADER: "a-Z_09-abc"})
    ) == "a-Z_09-abc"


def test_the_resolver_replaces_an_empty_value() -> None:
    """An empty header is the same as no header at all."""
    resolved = ocr_main._resolve_correlation_id(_FakeRequest({CORRELATION_HEADER: ""}))

    assert resolved
    assert resolved != ""


class _FakeRequest:
    """A minimal stand-in for a Starlette request (only the headers matter)."""

    def __init__(self, headers: dict) -> None:
        self.headers = headers


if __name__ == "__main__":
    import pytest

    raise SystemExit(pytest.main([__file__, "-v"]))
