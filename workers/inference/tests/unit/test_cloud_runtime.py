from openconnect_inference import cloud_runtime
from openconnect_inference.cloud_meta_runtime import MetaRuntime
from openconnect_inference.provider_failover import FailoverRuntime
import hashlib
import importlib.util
import json
from pathlib import Path


def test_disabled_or_unconfigured_runtime_never_loads_model(monkeypatch):
    calls = []
    monkeypatch.setattr(cloud_runtime, "load_verified_runtime", lambda *args, **kwargs: calls.append(args))
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "false")
    assert cloud_runtime.load_cloud_runtime() is None
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "true")
    assert cloud_runtime.load_cloud_runtime() is None
    assert calls == []


def test_release_meta_contract_loads_without_local_model(monkeypatch, tmp_path):
    root = Path(__file__).resolve().parents[4]
    spec = importlib.util.spec_from_file_location("meta_defaults", root / "scripts/beta/meta_defaults.py")
    defaults = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(defaults)
    contract = root / "infra/beta/meta-provider-contract.json"
    key, proxy = tmp_path / "key", tmp_path / "proxy"
    key.write_text("synthetic-api-key", encoding="ascii")
    proxy.write_text("x" * 43, encoding="ascii")
    values = defaults.apply({
        "OPENCONNECT_CLOUD_INFERENCE_PROVIDER": "meta-model-api",
        "OPENCONNECT_CLOUD_MODEL_ID": "muse-spark-1.3-contributor",
        "OPENCONNECT_META_RELEASE_CONTRACT_FILE": str(contract),
    })
    values.update(OPENCONNECT_CLOUD_INFERENCE_ENABLED="true", OPENCONNECT_CLOUD_CONTRACT_VERSION="meta-contract-v1",
                  OC_WORKER_ENGINE="real", OPENCONNECT_FAKE_ENGINE="0", OPENCONNECT_CLOUD_META_ORIGIN="https://api.meta.ai/v1",
                  OPENCONNECT_CLOUD_META_CONTRACT_FILE=str(contract), OPENCONNECT_CLOUD_META_API_KEY_FILE=str(key),
                  OPENCONNECT_CLOUD_META_PROXY_TOKEN_FILE=str(proxy))
    for name, value in values.items():
        monkeypatch.setenv(name, value)
    monkeypatch.setattr(cloud_runtime, "configured_client", lambda: object())
    monkeypatch.setattr(cloud_runtime, "load_verified_runtime", lambda *args, **kwargs: (_ for _ in ()).throw(AssertionError("local model loaded")))
    runtime = cloud_runtime.load_cloud_runtime()
    assert isinstance(runtime, MetaRuntime)
    runtime.close()


def test_runtime_requires_approval_and_passes_pinned_configuration(monkeypatch, tmp_path):
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "true")
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_PROVIDER", "local-gguf")
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_FORMAT", "chatml")
    monkeypatch.setenv("OC_WORKER_ENGINE", "real")
    monkeypatch.setenv("OPENCONNECT_FAKE_ENGINE", "0")
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_PATH", str(tmp_path / "model.gguf"))
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_ID", "registry/model-a")
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_REVISION", "revision-1")
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_DIGEST", "sha256:" + "a" * 64)
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_LICENSE_ACCEPTED", "true")
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_ARTIFACT_REVIEWED", "true")
    monkeypatch.setattr(cloud_runtime, "configured_client", lambda: object())
    marker = object()
    seen = []
    def loader(*args, **kwargs):
        seen.append((args, kwargs))
        return marker
    monkeypatch.setattr(cloud_runtime, "load_verified_runtime", loader)
    assert cloud_runtime.load_cloud_runtime() is marker
    assert seen[0][0][1:4] == ("registry/model-a", "revision-1", "sha256:" + "a" * 64)
    assert seen[0][1] == {"license_accepted": True, "artifact_reviewed": True}
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_PROVIDER", "meta-model-api")
    monkeypatch.setenv("OPENCONNECT_CLOUD_CONTRACT_VERSION", "meta-contract-v1")
    assert cloud_runtime.load_cloud_runtime() is None
    assert len(seen) == 1
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_PROVIDER", "unknown")
    assert cloud_runtime.load_cloud_runtime() is None
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_PROVIDER", "local-gguf")
    monkeypatch.setenv("OPENCONNECT_FAKE_ENGINE", "1")
    assert cloud_runtime.load_cloud_runtime() is None
    monkeypatch.setenv("OPENCONNECT_FAKE_ENGINE", "0")
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_CONTEXT_TOKENS", "bad")
    assert cloud_runtime.load_cloud_runtime() is None


def test_application_lifespan_installs_and_closes_runtime(monkeypatch):
    from fastapi.testclient import TestClient
    from openconnect_inference.app import app

    class Runtime:
        closed = False
        def close(self):
            self.closed = True
    runtime = Runtime()
    monkeypatch.setattr(cloud_runtime, "load_cloud_runtime", lambda: runtime)
    with TestClient(app):
        assert app.state.cloud_inference_runtime is runtime
    assert runtime.closed
    assert app.state.cloud_inference_runtime is None


def test_meta_runtime_requires_secret_approved_model_and_provider_origin(monkeypatch, tmp_path):
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "true")
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_PROVIDER", "meta-model-api")
    monkeypatch.setenv("OPENCONNECT_CLOUD_CONTRACT_VERSION", "meta-contract-v1")
    monkeypatch.setenv("OC_WORKER_ENGINE", "real")
    monkeypatch.setenv("OPENCONNECT_FAKE_ENGINE", "0")
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_ID", "muse-spark-1.3")
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_REVISION", "approved-contract")
    manifest = tmp_path / "meta-contract.json"
    manifest_bytes = json.dumps({"schemaVersion": "openconnect.cloud.meta-contract/v1", "provider": "meta-model-api",
                                 "origin": "https://api.meta.ai/v1", "modelId": "muse-spark-1.3",
                                 "modelRevision": "approved-contract", "contextWindow": 1048576}).encode()
    manifest.write_bytes(manifest_bytes)
    monkeypatch.setenv("OPENCONNECT_CLOUD_META_CONTRACT_FILE", str(manifest))
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_DIGEST", "sha256:" + hashlib.sha256(manifest_bytes).hexdigest())
    monkeypatch.setenv("OPENCONNECT_CLOUD_META_ORIGIN", "https://api.meta.ai/v1")
    monkeypatch.setattr(cloud_runtime, "configured_client", lambda: object())
    secret = tmp_path / "meta-key"
    secret.write_text("fixture-key\n", encoding="ascii")
    monkeypatch.setenv("OPENCONNECT_CLOUD_META_API_KEY_FILE", str(secret))
    proxy_secret = tmp_path / "proxy-key"
    proxy_secret.write_text("a" * 40 + "\n", encoding="ascii")
    monkeypatch.setenv("OPENCONNECT_CLOUD_META_PROXY_TOKEN_FILE", str(proxy_secret))
    runtime = cloud_runtime.load_cloud_runtime()
    assert isinstance(runtime, MetaRuntime)
    assert runtime._input_bound == 1048576
    runtime.close()
    assert runtime._key == ""
    monkeypatch.setenv("OPENCONNECT_CLOUD_CONTRACT_VERSION", "v1")
    assert cloud_runtime.load_cloud_runtime() is None
    monkeypatch.setenv("OPENCONNECT_CLOUD_CONTRACT_VERSION", "meta-contract-v1")
    manifest.write_bytes(manifest_bytes + b" ")
    assert cloud_runtime.load_cloud_runtime() is None
    malicious = manifest_bytes.replace(b"api.meta.ai", b"attacker.example")
    manifest.write_bytes(malicious)
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_DIGEST", "sha256:" + hashlib.sha256(malicious).hexdigest())
    assert cloud_runtime.load_cloud_runtime() is None
    manifest.write_bytes(manifest_bytes)
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_DIGEST", "sha256:" + hashlib.sha256(manifest_bytes).hexdigest())
    monkeypatch.setenv("OPENCONNECT_CLOUD_META_ORIGIN", "https://other.example/v1")
    assert cloud_runtime.load_cloud_runtime() is None
    monkeypatch.setenv("OPENCONNECT_CLOUD_META_ORIGIN", "https://api.meta.ai/v1")
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_ID", "other")
    assert cloud_runtime.load_cloud_runtime() is None
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_ID", "muse-spark-1.3")
    secret.write_text("invalid key", encoding="ascii")
    assert cloud_runtime.load_cloud_runtime() is None
    monkeypatch.setenv("OPENCONNECT_CLOUD_META_API_KEY_FILE", "relative")
    assert cloud_runtime.load_cloud_runtime() is None


def test_meta_first_default_startup_uses_contributor_model_and_never_loads_gguf(monkeypatch, tmp_path):
    gguf_calls = []
    monkeypatch.setattr(cloud_runtime, "load_verified_runtime", lambda *args, **kwargs: gguf_calls.append(args))
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "true")
    monkeypatch.delenv("OPENCONNECT_CLOUD_INFERENCE_PROVIDER", raising=False)
    monkeypatch.delenv("OPENCONNECT_CLOUD_MODEL_ID", raising=False)
    monkeypatch.delenv("OPENCONNECT_CLOUD_META_ORIGIN", raising=False)
    monkeypatch.delenv("OPENCONNECT_CLOUD_LOCAL_FALLBACK_ENABLED", raising=False)
    monkeypatch.setenv("OPENCONNECT_CLOUD_CONTRACT_VERSION", "meta-contract-v1")
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_REVISION", "approved-contributor-contract")
    monkeypatch.setenv("OC_WORKER_ENGINE", "real")
    monkeypatch.setenv("OPENCONNECT_FAKE_ENGINE", "0")
    manifest = tmp_path / "meta-contributor-contract.json"
    manifest_bytes = json.dumps({
        "schemaVersion": "openconnect.cloud.meta-contract/v1",
        "provider": "meta-model-api",
        "origin": "https://api.meta.ai/v1",
        "modelId": "muse-spark-1.3-contributor",
        "modelRevision": "approved-contributor-contract",
        "contextWindow": 1048576,
    }).encode()
    manifest.write_bytes(manifest_bytes)
    monkeypatch.setenv("OPENCONNECT_CLOUD_META_CONTRACT_FILE", str(manifest))
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_DIGEST", "sha256:" + hashlib.sha256(manifest_bytes).hexdigest())
    secret = tmp_path / "meta-key"
    secret.write_text("server-secret-key\n", encoding="ascii")
    monkeypatch.setenv("OPENCONNECT_CLOUD_META_API_KEY_FILE", str(secret))
    proxy_secret = tmp_path / "proxy-key"
    proxy_secret.write_text("b" * 40 + "\n", encoding="ascii")
    monkeypatch.setenv("OPENCONNECT_CLOUD_META_PROXY_TOKEN_FILE", str(proxy_secret))
    monkeypatch.setattr(cloud_runtime, "configured_client", lambda: object())

    runtime = cloud_runtime.load_cloud_runtime()
    assert isinstance(runtime, MetaRuntime)
    assert runtime.model_id == "muse-spark-1.3-contributor"
    assert runtime._url == "https://api.meta.ai/v1/chat/completions"
    assert runtime._key == "server-secret-key"
    assert gguf_calls == []
    runtime.close()

    # Secret file takes precedence over OpenConnect__ApiKey alias.
    monkeypatch.setenv("OpenConnect__ApiKey", "env-fallback-key")
    runtime_file_wins = cloud_runtime.load_cloud_runtime()
    assert isinstance(runtime_file_wins, MetaRuntime)
    assert runtime_file_wins._key == "server-secret-key"
    runtime_file_wins.close()

    # When secret file is absent, OpenConnect__ApiKey / OpenConnect__ApiUrl / OpenConnect__ReasoningModel aliases work.
    monkeypatch.delenv("OPENCONNECT_CLOUD_META_API_KEY_FILE", raising=False)
    monkeypatch.setenv("OpenConnect__ApiUrl", "https://api.meta.ai/v1")
    monkeypatch.setenv("OpenConnect__ReasoningModel", "muse-spark-1.3-contributor")
    runtime_alias = cloud_runtime.load_cloud_runtime()
    assert isinstance(runtime_alias, MetaRuntime)
    assert runtime_alias._key == "env-fallback-key"
    assert gguf_calls == []
    runtime_alias.close()


def test_meta_runtime_with_explicit_local_gguf_fallback(monkeypatch, tmp_path):
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "true")
    monkeypatch.delenv("OPENCONNECT_CLOUD_INFERENCE_PROVIDER", raising=False)
    monkeypatch.setenv("OPENCONNECT_CLOUD_CONTRACT_VERSION", "meta-contract-v1")
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_ID", "muse-spark-1.3-contributor")
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_REVISION", "rev-1")
    monkeypatch.setenv("OC_WORKER_ENGINE", "real")
    monkeypatch.setenv("OPENCONNECT_FAKE_ENGINE", "0")
    manifest = tmp_path / "meta-contract.json"
    manifest_bytes = json.dumps({
        "schemaVersion": "openconnect.cloud.meta-contract/v1",
        "provider": "meta-model-api",
        "origin": "https://api.meta.ai/v1",
        "modelId": "muse-spark-1.3-contributor",
        "modelRevision": "rev-1",
        "contextWindow": 1048576,
    }).encode()
    manifest.write_bytes(manifest_bytes)
    monkeypatch.setenv("OPENCONNECT_CLOUD_META_CONTRACT_FILE", str(manifest))
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_DIGEST", "sha256:" + hashlib.sha256(manifest_bytes).hexdigest())
    secret = tmp_path / "meta-key"
    secret.write_text("fixture-key\n", encoding="ascii")
    monkeypatch.setenv("OPENCONNECT_CLOUD_META_API_KEY_FILE", str(secret))
    proxy_secret = tmp_path / "proxy-key"
    proxy_secret.write_text("c" * 40 + "\n", encoding="ascii")
    monkeypatch.setenv("OPENCONNECT_CLOUD_META_PROXY_TOKEN_FILE", str(proxy_secret))
    monkeypatch.setattr(cloud_runtime, "configured_client", lambda: object())

    monkeypatch.setenv("OPENCONNECT_CLOUD_LOCAL_FALLBACK_ENABLED", "true")
    monkeypatch.setenv("OPENCONNECT_CLOUD_FALLBACK_PROVIDER", "local-gguf")
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_FORMAT", "chatml")
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_PATH", str(tmp_path / "fallback.gguf"))
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_LICENSE_ACCEPTED", "true")
    monkeypatch.setenv("OPENCONNECT_CLOUD_MODEL_ARTIFACT_REVIEWED", "true")

    class FakeLocalRuntime:
        model_id = "muse-spark-1.3-contributor"
        model_revision = "rev-1"
        model_digest = "sha256:" + "d" * 64
        closed = False

        def close(self):
            self.closed = True

    fake_local = FakeLocalRuntime()
    monkeypatch.setattr(cloud_runtime, "load_verified_runtime", lambda *_a, **_kw: fake_local)
    runtime = cloud_runtime.load_cloud_runtime()
    assert isinstance(runtime, FailoverRuntime)
    assert runtime.primary_name == "meta-model-api"
    assert runtime.fallback_enabled is True
    stats = runtime.provider_stats()
    assert stats["fallbackProviders"] == ["local-gguf"]
    runtime.close()
    assert fake_local.closed is True
