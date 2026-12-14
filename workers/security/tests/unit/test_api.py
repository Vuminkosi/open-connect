import json
from pathlib import Path

import pytest
from fastapi.testclient import TestClient
from jsonschema import Draft202012Validator

from openconnect_security import app as app_module
from openconnect_security.app import app
from openconnect_security.config import Settings

client = TestClient(app)
ROOT = Path(__file__).resolve().parents[4]


def test_live_and_ready_are_distinct(monkeypatch) -> None:
    monkeypatch.setattr(app_module, "settings", Settings(scan_token=None))
    assert client.get("/health/live").status_code == 200
    assert client.get("/health/live").json() == {"status": "live"}
    unready = client.get("/health/ready")
    assert unready.status_code == 503
    assert unready.json()["status"] == "unready"
    assert unready.json()["reason"] == "scan_token_unconfigured"

    monkeypatch.setattr(app_module, "settings", Settings(scan_token="local-test-token"))
    ready = client.get("/health/ready")
    assert ready.status_code == 200
    assert ready.json() == {"status": "ready", "capabilities": ["rules"]}


def test_lifespan_invokes_detector_registry_initialization(monkeypatch) -> None:
    called = []
    orig = app_module.detector_registry.initialize_from_settings

    def _spy(cfg: Settings):
        called.append(cfg)
        return orig(cfg)

    monkeypatch.setattr(app_module.detector_registry, "initialize_from_settings", _spy)
    with TestClient(app) as tc:
        assert tc.get("/health/live").status_code == 200
    assert len(called) == 1


def test_scan_authentication_and_response_contract(monkeypatch) -> None:
    monkeypatch.setattr(app_module, "settings", Settings(scan_token="local-test-token"))
    request = {
        "schemaVersion": "openconnect.v1",
        "requestId": "123e4567-e89b-42d3-a456-426614174000",
        "text": "email me at a@example.org",
        "detectors": ["rules"],
    }
    assert client.post("/scan", json=request).status_code == 401
    response = client.post("/scan", json=request, headers={"Authorization": "Bearer wrong"})
    assert response.status_code == 401
    response = client.post(
        "/scan", json=request, headers={"Authorization": "Bearer local-test-token"}
    )
    assert response.status_code == 200
    schema = json.loads((ROOT / "contracts/jsonschema/security-scan-response.json").read_text())
    Draft202012Validator(schema).validate(response.json())


def test_fixtures_match_request_schema() -> None:
    schema = json.loads((ROOT / "contracts/jsonschema/security-scan.json").read_text())
    valid = json.loads((ROOT / "contracts/fixtures/valid/security-scan.json").read_text())
    invalid = json.loads((ROOT / "contracts/fixtures/invalid/security-scan.json").read_text())
    validator = Draft202012Validator(schema)
    assert validator.is_valid(valid)
    assert not validator.is_valid(invalid)


@pytest.mark.parametrize(
    "detector,flag",
    [
        ("gliner-pii", "gliner_enabled"),
        ("deberta-injection", "deberta_enabled"),
        ("qwen3guard", "qwen3guard_enabled"),
        ("paddle-ocr", "paddleocr_enabled"),
        ("yunet", "yunet_enabled"),
    ],
)
@pytest.mark.parametrize("fake", [False, True])
def test_unimplemented_detector_is_never_advertised_or_attributed(
    monkeypatch, detector, flag, fake
):
    monkeypatch.setenv("OC_ENVIRONMENT", "Development")
    monkeypatch.setattr(
        app_module,
        "settings",
        Settings(scan_token="local-test-token", fake_engine=fake, **{flag: True}),
    )
    readiness_resp = client.get("/health/ready")
    assert readiness_resp.status_code == 503
    readiness = readiness_resp.json()
    assert readiness["status"] == "unready"
    assert readiness["reason"] == "detector_not_implemented"
    assert readiness["capabilities"] == ["rules"]
    for requested in ([detector], ["rules", detector]):
        response = client.post(
            "/scan",
            json={
                "schemaVersion": "openconnect.v1",
                "requestId": "123e4567-e89b-42d3-a456-426614174000",
                "text": "Contact Thandi Mokoena",
                "detectors": requested,
            },
            headers={"Authorization": "Bearer local-test-token"},
        )
        assert response.status_code == 503


def test_duplicate_rules_are_attributed_to_the_rules_detector(monkeypatch):
    monkeypatch.setattr(app_module, "settings", Settings(scan_token="local-test-token"))
    response = client.post(
        "/scan",
        json={
            "schemaVersion": "openconnect.v1",
            "requestId": "123e4567-e89b-42d3-a456-426614174000",
            "text": "a@example.org",
            "detectors": ["rules", "rules"],
        },
        headers={"Authorization": "Bearer local-test-token"},
    )
    assert response.status_code == 200
    payload = response.json()
    assert payload["detectorId"] == "rules"
    assert payload["detectorVersion"] == app_module.RULES_DETECTOR_VERSION
    schema = json.loads((ROOT / "contracts/jsonschema/security-scan-response.json").read_text())
    Draft202012Validator(schema).validate(payload)


def test_scan_gliner_pii_runs_real_adapter_and_multi_detector_fails_closed(monkeypatch):
    from openconnect_security.schemas import TextSpanFinding

    monkeypatch.setattr(
        app_module,
        "settings",
        Settings(scan_token="local-test-token", rules_enabled=True, gliner_enabled=True),
    )

    def _fake_gliner(text: str) -> list[TextSpanFinding]:
        start = text.index("Thandi Mokoena")
        return [
            TextSpanFinding(
                detectorId="gliner-pii",
                category="PERSON",
                start=start,
                end=start + len("Thandi Mokoena"),
                confidence=0.95,
                recommendedAction="mask",
            )
        ]

    monkeypatch.setitem(app_module._text_detectors, "gliner-pii", ("gliner-rev-42", _fake_gliner))
    single = client.post(
        "/scan",
        json={
            "schemaVersion": "openconnect.v1",
            "requestId": "123e4567-e89b-42d3-a456-426614174000",
            "text": "Contact Thandi Mokoena at home",
            "detectors": ["gliner-pii"],
        },
        headers={"Authorization": "Bearer local-test-token"},
    )
    assert single.status_code == 200
    payload = single.json()
    assert payload["detectorId"] == "gliner-pii"
    assert payload["detectorVersion"] == "gliner-rev-42"
    assert len(payload["spans"]) == 1
    assert payload["spans"][0]["entityType"] == "PERSON"
    schema = json.loads((ROOT / "contracts/jsonschema/security-scan-response.json").read_text())
    Draft202012Validator(schema).validate(payload)

    # Multi-detector /scan cannot attribute spans per detector in the legacy schema; must fail closed.
    multi = client.post(
        "/scan",
        json={
            "schemaVersion": "openconnect.v1",
            "requestId": "123e4567-e89b-42d3-a456-426614174000",
            "text": "Contact Thandi Mokoena at a@example.org",
            "detectors": ["rules", "gliner-pii"],
        },
        headers={"Authorization": "Bearer local-test-token"},
    )
    assert multi.status_code == 503


@pytest.mark.parametrize(
    "raw",
    [
        "Bearer t\u00f6k\u00e9n".encode("latin-1"),
        "Bearer t\u00f6k\u00e9n".encode("utf-8"),
        b"Bearer ",
        b"Bearer " + b"x" * 70_000,
    ],
)
def test_scan_non_ascii_empty_or_oversized_bearer_is_unauthorized(monkeypatch, raw) -> None:
    monkeypatch.setattr(app_module, "settings", Settings(scan_token="local-test-token"))
    request = {
        "schemaVersion": "openconnect.v1",
        "requestId": "123e4567-e89b-42d3-a456-426614174000",
        "text": "hello",
        "detectors": ["rules"],
    }
    response = client.post("/scan", json=request, headers={"Authorization": raw})
    assert response.status_code == 401
    assert response.json() == {"detail": "unauthorized"}
