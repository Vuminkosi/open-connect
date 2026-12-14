"""Cloud-with-local-backup tests (mocked transports only, no real credentials)."""

import logging
import urllib.error

import pytest

import openconnect_inference.app as app_module
from openconnect_inference import cloud as cloud_module
from openconnect_inference.app import app
from openconnect_inference.cloud import (
    CloudConfigError,
    CloudLegFailed,
    privacy_zone_strict,
    resolve_route_order,
    validate_cloud_url,
)
from openconnect_inference.config import Settings

from fastapi.testclient import TestClient

client = TestClient(app)

REQUEST_ID = "123e4567-e89b-42d3-a456-426614174000"
AUTH = {"Authorization": "Bearer local-test-token"}
CLOUD_URL = "https://llm.internal.example/v1/execute"


def _settings(**overrides) -> Settings:
    params = {
        "worker_token": "local-test-token",
        "backend": "python-transformers",
        "fake_engine": False,
        "is_production": False,
        "model_device": "auto",
        "cloud_url": None,
        "cloud_api_key": None,
        "route_order": "local-first",
        "cloud_timeout_ms": 5000,
        "privacy_zone": "",
        "model_id": None,
        "model_revision": None,
        "model_dir": "/models",
        "endpoint_url": None,
        "enable_tools": False,
        "enable_structured_output": False,
        "enable_embeddings": False,
        "max_messages": 64,
        "max_input_chars": 32_768,
        "max_output_tokens": 1_024,
        "max_tasks": 1_000,
        "default_lease_ms": 30_000,
        "inference_provider": "custom",
    }
    params.update(overrides)
    return Settings(**params)  # type: ignore[arg-type]


def _cloud_settings(**overrides):
    params = {
        "cloud_url": CLOUD_URL,
        "cloud_api_key": "secret-mounted-key",
        "route_order": "cloud-first",
    }
    params.update(overrides)
    return _settings(**params)


def _execute(**input_overrides):
    body = {
        "schemaVersion": "openconnect.v1",
        "requestId": REQUEST_ID,
        "input": {"messages": [{"role": "user", "content": "hello"}]},
    }
    body["input"].update(input_overrides)
    return client.post("/internal/v1/execute", json=body, headers=AUTH)


def _ok_cloud(monkeypatch, output="cloud says hi", **kwargs):
    def _post(**call_kwargs):
        return {"output": output, **kwargs}

    monkeypatch.setattr(cloud_module, "post_json", _post)


# --- defaults ----------------------------------------------------------------


def test_cloud_unconfigured_when_urls_empty(monkeypatch) -> None:
    # Renamed contract: OC_INFERENCE_API_BASE_URL is primary,
    # INFERENCE_CLOUD_URL is the deprecated alias; either set (non-empty)
    # configures the cloud leg. Explicitly empty both for local-only.
    for var in (
        "INFERENCE_CLOUD_URL",
        "INFERENCE_CLOUD_API_KEY",
        "INFERENCE_ROUTE_ORDER",
        "OC_INFERENCE_API_BASE_URL",
        "OC_INFERENCE_MODEL",
        "OC_INFERENCE_PROVIDER",
        "OC_MODEL_CACHE_DIR",
        "MODEL_DIR",
        "OC_MODEL_PROVISIONING",
    ):
        monkeypatch.delenv(var, raising=False)
    monkeypatch.setenv("OC_INFERENCE_API_BASE_URL", "")
    monkeypatch.setenv("OC_CONTRIBUTOR_DATA_USE_APPROVED", "1")
    settings = Settings.from_environment()
    assert settings.cloud_url is None
    assert settings.cloud_api_key is None
    assert settings.route_order == "local-first"
    monkeypatch.setattr(app_module, "settings", _settings())
    ready = client.get("/health/ready")
    assert ready.status_code == 503
    assert ready.json()["detail"] == "model_unavailable"
    # Routing fields ride the ready payload: fake-mode readiness reflects them.
    monkeypatch.setattr(app_module, "settings", _settings(fake_engine=True))
    body = client.get("/health/ready").json()
    assert body["routeOrder"] == "local-first"
    assert body["cloudConfigured"] is False
    assert body["cloudAvailable"] is False
    assert body["localAvailable"] is False


def test_cloud_provider_key_can_be_read_from_secret_file(tmp_path, monkeypatch) -> None:
    key_file = tmp_path / "provider-key"
    key_file.write_text("secret-mounted-key\n", encoding="ascii")
    monkeypatch.delenv("INFERENCE_CLOUD_API_KEY", raising=False)
    monkeypatch.setenv("INFERENCE_CLOUD_API_KEY_FILE", str(key_file))
    assert Settings.from_environment().cloud_api_key == "secret-mounted-key"
    monkeypatch.setenv("INFERENCE_CLOUD_API_KEY", "other")
    with pytest.raises(CloudConfigError, match="invalid"):
        Settings.from_environment()
    monkeypatch.delenv("INFERENCE_CLOUD_API_KEY")
    key_file.write_text("key with spaces", encoding="ascii")
    with pytest.raises(CloudConfigError, match="invalid"):
        Settings.from_environment()


def test_provider_configuration_rejects_unknown_names(monkeypatch) -> None:
    monkeypatch.setenv("OC_INFERENCE_API_BASE_URL", "")
    monkeypatch.setenv("OC_INFERENCE_PROVIDER", "meta-model-ap1")
    with pytest.raises(CloudConfigError, match="unsupported inference provider"):
        Settings.from_environment()
    monkeypatch.setenv("OC_INFERENCE_PROVIDER", "custom")
    assert Settings.from_environment().inference_provider == "custom"


@pytest.mark.parametrize("url", ["https://evil.example/v1", "https://api.meta.ai.evil.example/v1",
                                 "https://api.meta.ai:444/v1", "https://api.meta.ai/v1?next=other",
                                 "https://api.meta.ai/other", "https://user@api.meta.ai/v1"])
def test_meta_provider_refuses_unapproved_destinations(monkeypatch, url) -> None:
    monkeypatch.setenv("OC_INFERENCE_PROVIDER", "meta-model-api")
    monkeypatch.setenv("OC_INFERENCE_API_BASE_URL", url)
    monkeypatch.setenv("INFERENCE_CLOUD_API_KEY", "fixture-key")
    monkeypatch.delenv("INFERENCE_CLOUD_API_KEY_FILE", raising=False)
    with pytest.raises(CloudConfigError):
        Settings.from_environment()
    assert not cloud_module.meta_model_visible(origin=url, api_key="fixture-key", model_id="muse-spark-1.3", timeout_s=1)


# --- happy path ----------------------------------------------------------------


def test_cloud_first_happy_path_mocked_transport(monkeypatch) -> None:
    monkeypatch.setattr(app_module, "settings", _cloud_settings())
    _ok_cloud(monkeypatch)
    response = _execute()
    assert response.status_code == 200
    assert response.json()["output"] == "cloud says hi"
    body = client.get("/health/ready").json()
    assert body["status"] == "ready"
    assert body["cloudAvailable"] is True


def test_meta_model_api_uses_chat_completions_contract(monkeypatch) -> None:
    monkeypatch.setattr(app_module, "settings", _cloud_settings(
        inference_provider="meta-model-api", model_id="muse-spark-1.3", cloud_url="https://api.meta.ai/v1"))
    calls = []

    def post(**kwargs):
        calls.append(kwargs)
        return {"choices": [{"finish_reason": "stop", "message": {"role": "assistant", "content": "hello from Meta"}}],
                "usage": {"prompt_tokens": 4, "completion_tokens": 3, "total_tokens": 7}}

    monkeypatch.setattr(cloud_module, "post_json", post)
    response = _execute(maxTokens=50)
    assert response.status_code == 200
    assert response.json()["output"] == "hello from Meta"
    assert calls[0]["url"] == "https://api.meta.ai/v1/chat/completions"
    assert calls[0]["max_attempts"] == 1
    assert calls[0]["payload"] == {"model": "muse-spark-1.3", "messages": [{"role": "user", "content": "hello"}],
                                    "max_completion_tokens": 50, "store": False}
    assert _execute().status_code == 200
    assert calls[1]["payload"]["max_completion_tokens"] == 256
    assert calls[1]["payload"]["store"] is False


def test_meta_readiness_requires_authenticated_model_catalog(monkeypatch) -> None:
    monkeypatch.delenv("OC_PRIVACY_ZONE", raising=False)
    monkeypatch.setattr(app_module, "settings", _cloud_settings(
        inference_provider="meta-model-api", model_id="muse-spark-1.3", cloud_url="https://api.meta.ai/v1"))
    observed = []

    def probe(**kwargs):
        observed.append(kwargs)
        return False

    monkeypatch.setattr(cloud_module, "meta_model_visible", probe)
    assert client.get("/health/ready").status_code == 503
    assert observed[0]["model_id"] == "muse-spark-1.3"
    monkeypatch.setattr(cloud_module, "meta_model_visible", lambda **_: True)
    ready = client.get("/health/ready")
    assert ready.status_code == 200
    assert ready.json()["modelLoaded"] is False
    assert client.get("/internal/v1/capabilities", headers=AUTH).json()["modelLoaded"] is False


@pytest.mark.parametrize(("response_body", "expected"), [
    (b'{"object":"list","data":[{"id":"muse-spark-1.3"}]}', True),
    (b'{"object":"list","data":[{"id":"other"}]}', False),
    (b'{"object":"other","data":[{"id":"muse-spark-1.3"}]}', False),
    (b'{"object":"list","object":"list","data":[{"id":"muse-spark-1.3"}]}', False),
    (b'not-json', False),
])
def test_meta_catalog_probe_checks_model_and_sends_no_prompt(monkeypatch, response_body, expected) -> None:
    class Response:
        status = 200
        headers = {}
        def __enter__(self): return self
        def __exit__(self, *_args): pass
        def read(self, _limit): return response_body

    def request(req, timeout):
        assert req.full_url == "https://api.meta.ai/v1/models"
        assert req.get_method() == "GET"
        assert req.data is None
        assert timeout == 5
        return Response()

    monkeypatch.setattr(cloud_module, "_open_no_redirect", request)
    assert cloud_module.meta_model_visible(origin="https://api.meta.ai/v1", api_key="fixture",
                                           model_id="muse-spark-1.3", timeout_s=10) is expected


def test_meta_model_api_rejects_malformed_provider_response(monkeypatch) -> None:
    monkeypatch.setattr(app_module, "settings", _cloud_settings(inference_provider="meta-model-api", model_id="model", cloud_url="https://api.meta.ai/v1"))
    monkeypatch.setattr(cloud_module, "post_json", lambda **_: {"choices": [{"message": {"content": None}}]})
    assert _execute().status_code == 503


@pytest.mark.parametrize("reason", ["content_filter", "tool_calls", "function_call"])
def test_meta_legacy_route_does_not_return_filtered_or_tool_dependent_text(monkeypatch, reason) -> None:
    monkeypatch.setattr(app_module, "settings", _cloud_settings(
        inference_provider="meta-model-api", model_id="model", cloud_url="https://api.meta.ai/v1"))
    monkeypatch.setattr(cloud_module, "post_json", lambda **_: {
        "choices": [{"finish_reason": reason, "message": {"content": "partial text"}}],
        "usage": {"prompt_tokens": 2, "completion_tokens": 1, "total_tokens": 3}})
    response = _execute()
    assert response.status_code == 503
    assert "partial text" not in response.text


@pytest.mark.parametrize("usage", [None, {}, {"prompt_tokens": True, "completion_tokens": 1, "total_tokens": 2},
                                  {"prompt_tokens": 2, "completion_tokens": 257, "total_tokens": 259},
                                  {"prompt_tokens": 2, "completion_tokens": 1, "total_tokens": 4}])
def test_meta_model_api_rejects_invalid_usage(monkeypatch, usage) -> None:
    monkeypatch.setattr(app_module, "settings", _cloud_settings(inference_provider="meta-model-api", model_id="model", cloud_url="https://api.meta.ai/v1"))
    monkeypatch.setattr(cloud_module, "post_json", lambda **_: {
        "choices": [{"finish_reason": "stop", "message": {"content": "text"}}], "usage": usage})
    assert _execute().status_code == 503


def test_meta_model_api_rejects_invalid_unicode_output(monkeypatch) -> None:
    monkeypatch.setattr(app_module, "settings", _cloud_settings(inference_provider="meta-model-api", model_id="model", cloud_url="https://api.meta.ai/v1"))
    monkeypatch.setattr(cloud_module, "post_json", lambda **_: {
        "choices": [{"finish_reason": "stop", "message": {"content": "\ud800"}}],
        "usage": {"prompt_tokens": 2, "completion_tokens": 1, "total_tokens": 3}})
    assert _execute().status_code == 503


def test_cloud_transport_refuses_redirects_and_oversized_responses(monkeypatch) -> None:
    import urllib.request

    request = urllib.request.Request(CLOUD_URL, headers={"Authorization": "Bearer secret"})
    with pytest.raises(urllib.error.HTTPError):
        cloud_module._RejectRedirect().redirect_request(request, None, 302, "Found", {}, "https://other.example/")

    class LargeResponse:
        status = 200

        def __enter__(self):
            return self

        def __exit__(self, *_args):
            pass

        def read(self, size):
            assert size == cloud_module.CLOUD_MAX_RESPONSE_BYTES + 1
            return b"x" * size

    monkeypatch.setattr(cloud_module, "_open_no_redirect", lambda *_args, **_kwargs: LargeResponse())
    with pytest.raises(CloudLegFailed, match="exceeds"):
        cloud_module.post_json(url=CLOUD_URL, payload={}, api_key="secret", timeout_s=1)


def test_cloud_transport_single_attempt_does_not_repeat_timed_out_generation(monkeypatch) -> None:
    calls = []

    def timed_out(*_args, **_kwargs):
        calls.append(1)
        raise TimeoutError()

    monkeypatch.setattr(cloud_module, "_open_no_redirect", timed_out)
    with pytest.raises(CloudLegFailed):
        cloud_module.post_json(url=CLOUD_URL, payload={}, api_key="secret", timeout_s=1, max_attempts=1)
    assert len(calls) == 1


def test_cloud_transport_rejects_duplicate_provider_usage_fields(monkeypatch) -> None:
    class Response:
        status = 200
        def __enter__(self): return self
        def __exit__(self, *_args): pass
        def read(self, _size):
            return b'{"usage":{"prompt_tokens":1,"prompt_tokens":2}}'

    monkeypatch.setattr(cloud_module, "_open_no_redirect", lambda *_args, **_kwargs: Response())
    with pytest.raises(CloudLegFailed, match="malformed JSON"):
        cloud_module.post_json(url=CLOUD_URL, payload={}, api_key="secret", timeout_s=1, max_attempts=1)


def test_local_first_routes_to_cloud_after_local_fails(monkeypatch) -> None:
    monkeypatch.setattr(app_module, "settings", _cloud_settings(route_order="local-first"))
    _ok_cloud(monkeypatch, output="via cloud second")
    response = _execute()
    assert response.status_code == 200
    assert response.json()["output"] == "via cloud second"


def test_local_success_skips_cloud(monkeypatch) -> None:
    monkeypatch.setattr(app_module, "settings", _cloud_settings(route_order="local-first"))
    monkeypatch.setattr(app_module, "_try_local_real", lambda cfg: "local says hi")

    def _boom(**kwargs):
        raise AssertionError("cloud must not be called when local serves")

    monkeypatch.setattr(cloud_module, "post_json", _boom)
    response = _execute()
    assert response.status_code == 200
    assert response.json()["output"] == "local says hi"


# --- fallback ------------------------------------------------------------------


def test_cloud_down_falls_back_to_typed_unavailable(monkeypatch) -> None:
    monkeypatch.setattr(app_module, "settings", _cloud_settings())

    def _down(**kwargs):
        raise CloudLegFailed("unreachable")

    monkeypatch.setattr(cloud_module, "post_json", _down)
    response = _execute()
    assert response.status_code == 503
    assert response.json()["detail"] == "model_unavailable"


def test_cloud_500_retries_then_falls_back(monkeypatch) -> None:
    monkeypatch.setattr(app_module, "settings", _cloud_settings())
    calls = []

    def _flaky(request, timeout=None):
        calls.append(request)
        raise urllib.error.HTTPError(
            CLOUD_URL,
            500,
            "Internal Error",
            {},
            None,  # type: ignore[arg-type]
        )

    monkeypatch.setattr(cloud_module, "_open_no_redirect", _flaky)
    response = _execute()
    assert response.status_code == 503
    assert response.json()["detail"] == "model_unavailable"
    assert len(calls) == cloud_module.CLOUD_MAX_ATTEMPTS


def test_stream_with_cloud_only_is_typed_unavailable(monkeypatch) -> None:
    monkeypatch.setattr(app_module, "settings", _cloud_settings())
    _ok_cloud(monkeypatch)
    response = _execute(stream=True)
    assert response.status_code == 503
    assert response.json()["detail"] == "model_unavailable"


# --- privacy -------------------------------------------------------------------


def test_strict_zone_blocks_cloud_with_privacy_blocked(monkeypatch) -> None:
    monkeypatch.setattr(app_module, "settings", _cloud_settings(privacy_zone="strict-local"))
    monkeypatch.setenv("OC_PRIVACY_ZONE", "strict-local")
    _ok_cloud(monkeypatch)
    response = _execute()
    assert response.status_code == 503
    assert response.json()["detail"] == "privacy_blocked"
    assert privacy_zone_strict() is True


def test_strict_zone_without_cloud_stays_local_only(monkeypatch) -> None:
    monkeypatch.setattr(app_module, "settings", _settings(privacy_zone="strict-local"))
    monkeypatch.setenv("OC_PRIVACY_ZONE", "strict-local")
    response = _execute()
    assert response.status_code == 503
    assert response.json()["detail"] == "model_unavailable"


# --- startup validation ----------------------------------------------------------


def test_missing_key_with_cloud_url_fails_startup(monkeypatch) -> None:
    monkeypatch.setenv("INFERENCE_CLOUD_URL", CLOUD_URL)
    monkeypatch.delenv("INFERENCE_CLOUD_API_KEY", raising=False)
    with pytest.raises(CloudConfigError):
        Settings.from_environment()


@pytest.mark.parametrize(
    "url",
    [
        "http://llm.internal.example/v1",
        "https://localhost/v1",
        "https://127.0.0.1/v1",
        "https://169.254.169.254/latest",
        "https://user:pass@llm.internal.example/v1",
        "not-a-url",
        "",
    ],
)
def test_bad_cloud_urls_rejected(url: str) -> None:
    if url == "":
        assert validate_cloud_url(url) is None
    else:
        with pytest.raises(CloudConfigError):
            validate_cloud_url(url)


@pytest.mark.parametrize(
    "url",
    [
        "https://llm.internal.example/v1/execute",
        "https://10.20.30.40/v1/execute",
        "https://[fd00::1]/v1/execute",
    ],
)
def test_good_cloud_urls_accepted(url: str) -> None:
    assert validate_cloud_url(url) == url


def test_invalid_route_order_falls_back_to_local_first() -> None:
    assert resolve_route_order("bogus", cloud_configured=True) == cloud_module.LOCAL_FIRST
    assert resolve_route_order(None, cloud_configured=True) == cloud_module.CLOUD_FIRST
    assert resolve_route_order(None, cloud_configured=False) == cloud_module.LOCAL_FIRST


# --- secret redaction ------------------------------------------------------------


def test_secrets_redacted_in_errors_and_logs(monkeypatch, caplog) -> None:
    monkeypatch.setattr(app_module, "settings", _cloud_settings())

    def _boom(request, timeout=None):
        raise urllib.error.URLError("connection refused")

    monkeypatch.setattr(cloud_module, "_open_no_redirect", _boom)
    with caplog.at_level(logging.INFO):
        response = _execute()
    assert response.status_code == 503
    assert "secret-mounted-key" not in response.text
    assert CLOUD_URL not in response.text
    assert caplog.records, "expected cloud attempt logs"
    for record in caplog.records:
        assert "secret-mounted-key" not in record.getMessage()
        assert "hello" not in record.getMessage()


def test_key_never_in_readiness_or_capabilities(monkeypatch) -> None:
    monkeypatch.setattr(app_module, "settings", _cloud_settings())
    ready_text = client.get("/health/ready").text
    assert "secret-mounted-key" not in ready_text
    caps = client.get("/internal/v1/capabilities", headers=AUTH)
    assert "secret-mounted-key" not in caps.text


def test_external_route_does_not_advertise_strict_local(monkeypatch) -> None:
    monkeypatch.delenv("OC_PRIVACY_ZONE", raising=False)
    monkeypatch.setattr(app_module, "settings", _cloud_settings())
    response = client.get("/internal/v1/capabilities", headers=AUTH)
    assert response.status_code == 200
    assert response.json()["privacyMode"] == "external-unverified"

    monkeypatch.setenv("OC_PRIVACY_ZONE", "strict-local")
    response = client.get("/internal/v1/capabilities", headers=AUTH)
    assert response.status_code == 200
    assert response.json()["privacyMode"] == "strict-local"
