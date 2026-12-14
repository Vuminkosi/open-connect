import pytest
import openconnect_classification.app as app_module
import json
from openconnect_classification.app import app
from openconnect_classification.config import Settings
from openconnect_classification.label_sets import get_label_set, label_set_versions

from fastapi.testclient import TestClient

client = TestClient(app)


def _auth(monkeypatch) -> None:
    monkeypatch.setattr(
        app_module,
        "settings",
        Settings(
            worker_token="local-test-token",
            model_dir=app_module.settings.model_dir,
            fake_engine=True,
            is_production=False,
            model_device="auto",
            label_set_version="v1",
            max_text_chars=20000,
            license_accepted=False,
        ),
    )


def test_live_and_ready_fake_engine(monkeypatch) -> None:
    _auth(monkeypatch)
    assert client.get("/health/live").json() == {"status": "live"}
    body = client.get("/health/ready").json()
    assert body["status"] == "ready" and body["ready"] is True
    assert body["engine"] == "fake"


def test_ready_unready_when_model_missing_and_real(monkeypatch, tmp_path) -> None:
    monkeypatch.setattr(
        app_module,
        "settings",
        Settings(
            worker_token="t",
            model_dir=tmp_path,
            fake_engine=False,
            is_production=False,
            model_device="auto",
            label_set_version="v1",
            max_text_chars=20000,
            license_accepted=False,
        ),
    )
    body = client.get("/health/ready").json()
    assert body == {"status": "unready", "ready": False, "reason": "model_unavailable"}


def test_auth_required(monkeypatch) -> None:
    _auth(monkeypatch)
    assert client.get("/internal/v1/capabilities").status_code == 401
    payload = {
        "schemaVersion": "openconnect.v1",
        "taskId": "t-1",
        "input": {"text": "hello", "labelSetVersion": "v1"},
    }
    assert client.post("/internal/v1/execute", json=payload).status_code == 401
    assert client.post("/internal/v1/claim", json={"taskId": "t-1"}).status_code == 401


def test_capabilities_never_grant_tools(monkeypatch) -> None:
    _auth(monkeypatch)
    response = client.get(
        "/internal/v1/capabilities", headers={"Authorization": "Bearer local-test-token"}
    )
    assert response.status_code == 200
    body = response.json()
    assert body["workerKind"] == "classification"
    assert body["capabilities"][0]["grantsTools"] is False


def _execute(text, **kwargs):
    payload = {
        "schemaVersion": "openconnect.v1",
        "taskId": "t-1",
        "input": {"text": text, "labelSetVersion": "v1", **kwargs},
    }
    return client.post(
        "/internal/v1/execute", json=payload, headers={"Authorization": "Bearer local-test-token"}
    )


def test_execute_fake_engine_happy_path(monkeypatch) -> None:
    _auth(monkeypatch)
    response = _execute("hello world, a perfectly safe message")
    assert response.status_code == 200
    body = response.json()
    assert body["status"] == "completed"
    result = body["result"]
    assert result["modelRevision"] == "fake-0.1.0"
    assert result["engine"] == "fake"
    assert result["grantsTools"] is False
    assert result["engineWarning"] is not None


def test_execute_failure_does_not_log_request_or_exception(monkeypatch, caplog) -> None:
    _auth(monkeypatch)

    class FailingEngine:
        def classify(self, text, **kwargs):
            raise RuntimeError(f"model failed on {text}")

    monkeypatch.setattr(app_module, "_engine", lambda: FailingEngine())
    payload = {
        "schemaVersion": "openconnect.v1",
        "taskId": "sensitive-task-id",
        "input": {"text": "sensitive-request-text", "labelSetVersion": "v1"},
    }
    response = client.post(
        "/internal/v1/execute", json=payload, headers={"Authorization": "Bearer local-test-token"}
    )
    assert response.json()["status"] == "failed"
    assert "Classification failed unexpectedly" in caplog.text
    assert "sensitive-task-id" not in caplog.text
    assert "sensitive-request-text" not in caplog.text
    assert "RuntimeError" not in caplog.text


def test_execute_unknown_label_set(monkeypatch) -> None:
    _auth(monkeypatch)
    response = _execute("hello", labelSetVersion="v99")
    assert response.status_code == 422
    assert response.json()["error"]["code"] == "label_set_unknown"


def test_execute_input_too_long(monkeypatch) -> None:
    monkeypatch.setattr(
        app_module,
        "settings",
        Settings(
            worker_token="local-test-token",
            model_dir=app_module.settings.model_dir,
            fake_engine=True,
            is_production=False,
            model_device="auto",
            label_set_version="v1",
            max_text_chars=8,
            license_accepted=False,
        ),
    )
    response = _execute("0123456789abcdef")
    assert response.status_code == 413
    assert response.json()["error"]["code"] == "input_too_long"


def test_execute_input_ref_unresolved(monkeypatch) -> None:
    _auth(monkeypatch)
    payload = {
        "schemaVersion": "openconnect.v1",
        "taskId": "t-9",
        "input": {"inputRef": "opaque://payload/abc", "labelSetVersion": "v1"},
    }
    response = client.post(
        "/internal/v1/execute", json=payload, headers={"Authorization": "Bearer local-test-token"}
    )
    assert response.status_code == 200
    assert response.json()["error"]["code"] == "input_ref_unresolved"


def test_execute_model_unavailable_real_mode(monkeypatch, tmp_path) -> None:
    monkeypatch.setattr(
        app_module,
        "settings",
        Settings(
            worker_token="local-test-token",
            model_dir=tmp_path,
            fake_engine=False,
            is_production=False,
            model_device="auto",
            label_set_version="v1",
            max_text_chars=20000,
            license_accepted=False,
        ),
    )
    response = _execute("hello world")
    assert response.status_code == 503
    assert response.json()["error"]["code"] == "model_unavailable"


def test_manifest_and_weights_do_not_advertise_unimplemented_real_inference(monkeypatch, tmp_path) -> None:
    (tmp_path / "manifest.json").write_text(json.dumps({"modelId": "test", "revision": "revision-1", "checksum": "fixture", "license": "apache-2.0"}), encoding="utf-8")
    (tmp_path / "model.bin").write_bytes(b"fixture")
    monkeypatch.setenv("HF_HUB_OFFLINE", "1")
    monkeypatch.delenv("OC_CLASSIFICATION_BUNDLE_SHA256", raising=False)
    monkeypatch.setattr(app_module, "settings", Settings(worker_token="local-test-token", model_dir=tmp_path,
        fake_engine=False, is_production=False, model_device="auto", label_set_version="v1", max_text_chars=20000, license_accepted=False))
    assert client.get("/health/ready").json() == {"status": "unready", "ready": False, "reason": "model_unavailable"}
    capability = client.get("/internal/v1/capabilities", headers={"Authorization": "Bearer local-test-token"})
    assert capability.status_code == 503
    assert capability.json() == {"status": "unavailable"}
    response = _execute("free money")
    assert response.status_code == 503
    assert response.json()["error"]["code"] == "model_unavailable"


def test_claim_heartbeat_complete_flow(monkeypatch) -> None:
    _auth(monkeypatch)
    headers = {"Authorization": "Bearer local-test-token"}
    claim = client.post("/internal/v1/claim", json={"taskId": "flow-1"}, headers=headers).json()
    assert claim["taskId"] == "flow-1" and claim["leaseId"]
    hb = client.post(
        "/internal/v1/heartbeat",
        json={"taskId": "flow-1", "leaseId": claim["leaseId"]},
        headers=headers,
    )
    assert hb.json()["renewed"] is True
    done = client.post(
        "/internal/v1/complete",
        json={"taskId": "flow-1", "leaseId": claim["leaseId"]},
        headers=headers,
    )
    assert done.json()["committed"] is True


def test_expired_lease_cannot_commit(monkeypatch) -> None:
    _auth(monkeypatch)
    headers = {"Authorization": "Bearer local-test-token"}
    claim = client.post("/internal/v1/claim", json={"taskId": "stale-1"}, headers=headers).json()
    app_module._leases["stale-1"]["expiresAtEpoch"] = 0.0
    response = client.post(
        "/internal/v1/complete",
        json={"taskId": "stale-1", "leaseId": claim["leaseId"]},
        headers=headers,
    )
    assert response.status_code == 409


def test_validation_rejects_empty_and_dual_input(monkeypatch) -> None:
    _auth(monkeypatch)
    headers = {"Authorization": "Bearer local-test-token"}
    empty = {"schemaVersion": "openconnect.v1", "taskId": "t-1", "input": {"labelSetVersion": "v1"}}
    assert client.post("/internal/v1/execute", json=empty, headers=headers).status_code == 422
    dual = {
        "schemaVersion": "openconnect.v1",
        "taskId": "t-1",
        "input": {"text": "a", "inputRef": "opaque://x", "labelSetVersion": "v1"},
    }
    assert client.post("/internal/v1/execute", json=dual, headers=headers).status_code == 422


def test_label_sets_versioned() -> None:
    assert "v1" in label_set_versions()
    assert set(get_label_set("v1")) == {"safe", "spam", "toxic", "sensitive"}
    try:
        get_label_set("nope")
    except KeyError:
        pass
    else:  # pragma: no cover
        raise AssertionError("expected KeyError")


@pytest.mark.parametrize(
    "raw",
    [
        "Bearer t\u00f6k\u00e9n".encode("latin-1"),
        "Bearer t\u00f6k\u00e9n".encode("utf-8"),
        b"Bearer ",
        b"Bearer " + b"x" * 70_000,
    ],
)
def test_non_ascii_empty_or_oversized_bearer_is_unauthorized(monkeypatch, raw) -> None:
    _auth(monkeypatch)
    response = client.get("/internal/v1/capabilities", headers={"Authorization": raw})
    assert response.status_code == 401
    assert response.json() == {"detail": "unauthorized"}


def test_v2_bundle_defaults_omitted_label_set_and_rejects_v1_with_422(monkeypatch, tmp_path) -> None:
    class _V2Contract:
        labelSetVersion = "v2"
        revision = "rev-v2"
        labels = ("safe", "spam", "toxic", "sensitive", "pii", "injection")

    class _V2Bundle:
        contract = _V2Contract()
        bundle_digest = "b" * 64

        def scores(self, _text: str) -> dict[str, float]:
            return {label: (0.9 if label == "safe" else 0.05) for label in self.contract.labels}

    monkeypatch.setattr(app_module, "_bundle", lambda: _V2Bundle())
    monkeypatch.setattr(
        app_module,
        "settings",
        Settings(
            worker_token="local-test-token",
            model_dir=tmp_path,
            fake_engine=False,
            is_production=False,
            model_device="cpu",
            label_set_version="v2",
            max_text_chars=20000,
            license_accepted=True,
        ),
    )
    headers = {"Authorization": "Bearer local-test-token"}

    ready_body = client.get("/health/ready").json()
    assert ready_body["ready"] is True
    assert ready_body["labelSetVersion"] == "v2"

    caps = client.get("/internal/v1/capabilities", headers=headers)
    assert caps.status_code == 200
    assert caps.json()["capabilities"][0]["defaultLabelSet"] == "v2"
    assert caps.json()["capabilities"][0]["labelSets"] == ["v2"]

    # Request omitting labelSetVersion succeeds with v2 default!
    default_resp = client.post(
        "/internal/v1/execute",
        json={"schemaVersion": "openconnect.v1", "taskId": "t-v2-default", "input": {"text": "hello"}},
        headers=headers,
    )
    assert default_resp.status_code == 200
    assert default_resp.json()["status"] == "completed"
    assert default_resp.json()["result"]["labelSetVersion"] == "v2"

    # Explicit v1 request against v2 bundle returns 422 label_set_unavailable (NOT 503 model_unavailable).
    v1_resp = client.post(
        "/internal/v1/execute",
        json={
            "schemaVersion": "openconnect.v1",
            "taskId": "t-v1-mismatch",
            "input": {"text": "hello", "labelSetVersion": "v1"},
        },
        headers=headers,
    )
    assert v1_resp.status_code == 422
    assert v1_resp.json()["error"]["code"] == "label_set_unavailable"
    assert "v2" in v1_resp.json()["error"]["message"]


def test_label_set_version_conflict_fails_readiness_and_capabilities(monkeypatch, tmp_path) -> None:
    class _V2Contract:
        labelSetVersion = "v2"
        revision = "rev-v2"
        labels = ("safe", "spam", "toxic", "sensitive", "pii", "injection")

    class _V2Bundle:
        contract = _V2Contract()
        bundle_digest = "b" * 64

    monkeypatch.setattr(app_module, "_bundle", lambda: _V2Bundle())
    monkeypatch.setattr(
        app_module,
        "settings",
        Settings(
            worker_token="local-test-token",
            model_dir=tmp_path,
            fake_engine=False,
            is_production=False,
            model_device="cpu",
            label_set_version="v1",
            max_text_chars=20000,
            license_accepted=True,
        ),
    )
    ready_body = client.get("/health/ready").json()
    assert ready_body["ready"] is False
    assert ready_body["reason"] == "label_set_mismatch"
    caps = client.get(
        "/internal/v1/capabilities", headers={"Authorization": "Bearer local-test-token"}
    )
    assert caps.status_code == 503
    assert caps.json()["reason"] == "label_set_mismatch"

