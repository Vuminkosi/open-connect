import pytest
import openconnect_nllb.app as app_module
from openconnect_nllb.app import app
from openconnect_nllb.config import Settings
from openconnect_nllb.languages import SUPPORTED_LANGUAGES, is_supported_pair
from openconnect_nllb.decoder import DecoderUnavailable
from openconnect_nllb.decoder_bundle import DecoderBundle

from fastapi.testclient import TestClient

client = TestClient(app)


def _auth(monkeypatch, **overrides) -> None:
    kwargs = dict(
        worker_token="local-test-token",
        model_dir=app_module.settings.model_dir,
        fake_engine=True,
        is_production=False,
        model_device="auto",
        max_text_chars=5000,
        license_accepted=False,
    )
    kwargs.update(overrides)
    monkeypatch.setattr(app_module, "settings", Settings(**kwargs))  # type: ignore[arg-type]


def test_live_and_ready_fake_engine(monkeypatch) -> None:
    _auth(monkeypatch)
    assert client.get("/health/live").json() == {"status": "live"}
    body = client.get("/health/ready").json()
    assert body["status"] == "ready" and body["ready"] is True
    assert body["engine"] == "fake"
    assert "eng_Latn" in body["supportedLanguages"]


def test_ready_unready_when_model_missing_and_real(monkeypatch, tmp_path) -> None:
    _auth(monkeypatch, model_dir=tmp_path, fake_engine=False)
    body = client.get("/health/ready").json()
    assert body["status"] == "unready" and body["ready"] is False
    assert body["reason"] in ("model_unavailable", "tokenizer_mismatch", "license_denied")


def test_verified_model_does_not_advertise_unloadable_decoder(monkeypatch, tmp_path) -> None:
    _auth(monkeypatch, model_dir=tmp_path, fake_engine=False, model_id="model")
    bundle = DecoderBundle(tmp_path, "model", "revision", "a" * 64, "b" * 64, "c" * 64, "mit")
    monkeypatch.setattr(app_module, "resolve_decoder_bundle", lambda *args, **kwargs: (bundle, None))
    monkeypatch.setattr(app_module, "_cached_key", None)

    def unavailable(_bundle):
        raise DecoderUnavailable("unavailable")

    monkeypatch.setattr(app_module, "OfflineNllbDecoder", unavailable)
    readiness = client.get("/health/ready").json()
    assert readiness == {"status": "unready", "ready": False, "reason": "model_unavailable"}
    capabilities = client.get(
        "/internal/v1/capabilities", headers={"Authorization": "Bearer local-test-token"}
    ).json()
    assert capabilities["engine"] == "real"
    assert capabilities["capabilities"] == []


def test_real_worker_loads_selected_bundle_and_executes(monkeypatch, tmp_path) -> None:
    _auth(monkeypatch, model_dir=tmp_path, fake_engine=False, model_id="model", model_device="cpu")
    monkeypatch.setenv("HF_HUB_OFFLINE", "1")
    bundle = DecoderBundle(tmp_path, "model", "revision", "a" * 64, "b" * 64, "c" * 64, "mit")
    calls = []
    monkeypatch.setattr(app_module, "resolve_decoder_bundle", lambda *args, **kwargs: (bundle, None))
    monkeypatch.setattr(app_module, "_cached_key", None)
    monkeypatch.setattr(app_module, "_cached_decoder", None)

    class Decoder:
        def __init__(self, supplied):
            assert supplied == bundle

        def translate(self, text, source_lang, target_lang):
            calls.append((text, source_lang, target_lang))
            return "bonjour"

    monkeypatch.setattr(app_module, "OfflineNllbDecoder", Decoder)
    readiness = client.get("/health/ready").json()
    assert readiness["ready"] is True and readiness["engine"] == "real"
    capabilities = client.get(
        "/internal/v1/capabilities", headers={"Authorization": "Bearer local-test-token"}
    ).json()
    assert capabilities["capabilities"][0]["kind"] == "translation"
    result = _execute("hello").json()
    assert result["result"]["translatedText"] == "bonjour"
    assert result["result"]["engine"] == "real"
    assert calls == [("Hello.", "eng_Latn", "fra_Latn"), ("hello", "eng_Latn", "fra_Latn")]
    monkeypatch.delenv("HF_HUB_OFFLINE")
    assert client.get("/health/ready").json()["ready"] is False


def test_unexpected_translation_failure_does_not_log_caller_content(monkeypatch, caplog) -> None:
    _auth(monkeypatch)

    class Broken:
        def translate(self, *_args, **_kwargs):
            raise RuntimeError("private model input")

    monkeypatch.setattr(app_module, "_engine", lambda: Broken())
    payload = {
        "schemaVersion": "openconnect.v1",
        "taskId": "private-task@example.test",
        "input": {"text": "private model input", "sourceLang": "eng_Latn", "targetLang": "fra_Latn"},
    }
    response = client.post(
        "/internal/v1/execute", json=payload, headers={"Authorization": "Bearer local-test-token"}
    )
    assert response.json()["status"] == "failed"
    assert "private model input" not in caplog.text
    assert "private-task@example.test" not in caplog.text


def test_auth_required(monkeypatch) -> None:
    _auth(monkeypatch)
    assert client.get("/internal/v1/capabilities").status_code == 401
    payload = {
        "schemaVersion": "openconnect.v1",
        "taskId": "t-1",
        "input": {"text": "hello", "sourceLang": "eng_Latn", "targetLang": "fra_Latn"},
    }
    response = client.post("/internal/v1/execute", json=payload)
    assert response.status_code == 401
    bad = client.post(
        "/internal/v1/execute", json=payload, headers={"Authorization": "Bearer wrong"}
    )
    assert bad.status_code == 401


def test_capabilities_lists_pairs_and_no_tools(monkeypatch) -> None:
    _auth(monkeypatch)
    response = client.get(
        "/internal/v1/capabilities", headers={"Authorization": "Bearer local-test-token"}
    )
    assert response.status_code == 200
    body = response.json()
    assert body["workerKind"] == "nllb"
    assert "eng_Latn->fra_Latn" in body["capabilities"][0]["languagePairs"]
    assert body["capabilities"][0]["grantsTools"] is False


def _execute(text, source="eng_Latn", target="fra_Latn"):
    payload = {
        "schemaVersion": "openconnect.v1",
        "taskId": "t-1",
        "input": {"text": text, "sourceLang": source, "targetLang": target},
    }
    return client.post(
        "/internal/v1/execute", json=payload, headers={"Authorization": "Bearer local-test-token"}
    )


def test_execute_fake_engine_happy_path(monkeypatch) -> None:
    _auth(monkeypatch)
    response = _execute("hello world")
    assert response.status_code == 200
    body = response.json()
    assert body["status"] == "completed"
    result = body["result"]
    assert result["sourceLang"] == "eng_Latn" and result["targetLang"] == "fra_Latn"
    assert result["engine"] == "fake"
    assert result["engineWarning"] is not None
    assert result["translatedText"].startswith("[fra_Latn fake]")


def test_execute_language_unsupported(monkeypatch) -> None:
    _auth(monkeypatch)
    response = _execute("hello", source="eng_Latn", target="xx_Yyyy")
    assert response.status_code == 422
    assert response.json()["error"]["code"] == "language_unsupported"


def test_execute_identical_languages_rejected(monkeypatch) -> None:
    _auth(monkeypatch)
    response = _execute("hello", source="eng_Latn", target="eng_Latn")
    assert response.status_code == 422
    assert response.json()["error"]["code"] == "language_unsupported"


def test_execute_input_too_long(monkeypatch) -> None:
    _auth(monkeypatch, max_text_chars=4)
    response = _execute("0123456789")
    assert response.status_code == 413
    assert response.json()["error"]["code"] == "input_too_long"


def test_execute_model_unavailable_real_mode(monkeypatch, tmp_path) -> None:
    _auth(monkeypatch, model_dir=tmp_path, fake_engine=False)
    response = _execute("hello")
    assert response.status_code == 503
    assert response.json()["error"]["code"] == "model_unavailable"


@pytest.mark.parametrize("blank", ["   ", "\t\n"])
def test_execute_rejects_whitespace_only_input_with_422(monkeypatch, blank: str) -> None:
    _auth(monkeypatch)
    response = _execute(blank)
    assert response.status_code == 422


def test_execute_output_too_long_returns_413_and_keeps_worker_ready(monkeypatch) -> None:
    _auth(monkeypatch)

    class _OverLongEngine:
        def translate(self, text: str, *, source_lang: str, target_lang: str):
            raise app_module.OutputTooLongError("translation output exceeded limit")

    monkeypatch.setattr(app_module, "_engine", lambda: _OverLongEngine())
    response = _execute("hello world")
    assert response.status_code == 413
    body = response.json()
    assert body["status"] == "failed"
    assert body["error"]["code"] == "output_too_long"
    # Worker stays ready; deterministic over-long output is not a readiness failure.
    ready = client.get("/health/ready")
    assert ready.status_code == 200
    assert ready.json()["ready"] is True


def test_execute_input_ref_unresolved(monkeypatch) -> None:
    _auth(monkeypatch)
    payload = {
        "schemaVersion": "openconnect.v1",
        "taskId": "t-9",
        "input": {
            "inputRef": "opaque://payload/abc",
            "sourceLang": "eng_Latn",
            "targetLang": "fra_Latn",
        },
    }
    response = client.post(
        "/internal/v1/execute", json=payload, headers={"Authorization": "Bearer local-test-token"}
    )
    assert response.json()["error"]["code"] == "input_ref_unresolved"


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


def test_supported_pair_table() -> None:
    assert "eng_Latn" in SUPPORTED_LANGUAGES
    assert is_supported_pair("eng_Latn", "fra_Latn")
    assert not is_supported_pair("eng_Latn", "xx_Yyyy")
    assert not is_supported_pair("eng_Latn", "eng_Latn")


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
