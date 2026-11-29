from openconnect_inference import cloud_runtime
from openconnect_inference.cloud_meta_runtime import MetaRuntime
import hashlib
import json


def test_disabled_or_unconfigured_runtime_never_loads_model(monkeypatch):
    calls = []
    monkeypatch.setattr(cloud_runtime, "load_verified_runtime", lambda *args, **kwargs: calls.append(args))
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "false")
    assert cloud_runtime.load_cloud_runtime() is None
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "true")
    assert cloud_runtime.load_cloud_runtime() is None
    assert calls == []


def test_runtime_requires_approval_and_passes_pinned_configuration(monkeypatch, tmp_path):
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "true")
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
