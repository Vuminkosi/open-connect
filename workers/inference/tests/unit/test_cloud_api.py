import base64
import json
import shutil
import socket
import subprocess
import threading
import time
from pathlib import Path
from uuid import uuid4

import pytest
import uvicorn
from fastapi import FastAPI
from fastapi.testclient import TestClient

from openconnect_inference import cloud_api
from openconnect_inference.cloud_meta_runtime import MetaRuntime


class Prepared:
    input_tokens = 3
    def generate(self, maximum):
        assert maximum == 4
        return "result", 2


class Runtime:
    model_id = "registry/model-a"
    model_revision = "revision-1"
    model_digest = "sha256:" + "a" * 64
    def prepare(self, payload):
        return Prepared()


class Client:
    def __init__(self):
        self.calls = []
    def ready_deployment(self):
        return "11111111-1111-1111-1111-111111111111"
    def consume(self, reservation, claim, payload, key):
        self.calls.append("consume")
        return {"status": "consumed", "reservedTokens": 7, "modelId": "registry/model-a", "modelRevision": "revision-1", "modelDigest": "sha256:" + "a" * 64}
    def settle(self, reservation, claim, input_tokens, output_tokens):
        self.calls.append("settle")
        return True


def body():
    payload = {"schemaVersion": "openconnect.cloud.inference.worker/v1", "requestId": str(uuid4()),
               "modelId": "registry/model-a", "input": {"messages": [{"role": "user", "content": "fixture"}],
               "maxTokens": 4, "stream": False}}
    return {"schemaVersion": "openconnect.cloud.worker.inference/v1", "reservationId": str(uuid4()),
            "claimId": str(uuid4()), "payload": base64.b64encode(json.dumps(payload).encode()).decode(),
            "key": base64.b64encode(bytes(32)).decode()}


def test_route_requires_enabled_runtime_worker_token_and_settlement(monkeypatch):
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "true")
    monkeypatch.setenv("OPENCONNECT_WORKER_TOKEN", "test-worker-token")
    backend = Client()
    monkeypatch.setattr(cloud_api, "configured_client", lambda: backend)
    app = FastAPI()
    app.include_router(cloud_api.router)
    client = TestClient(app)
    headers = {"Authorization": "Bearer test-worker-token"}
    assert client.get("/internal/cloud/v1/inference/ready").status_code == 401
    assert client.post("/internal/cloud/v1/inference/execute", headers=headers, json=body()).status_code == 503
    app.state.cloud_inference_runtime = Runtime()
    assert client.get("/internal/cloud/v1/inference/ready", headers=headers).json() == {
        "status": "ready", "deploymentId": "11111111-1111-1111-1111-111111111111",
        "modelId": "registry/model-a", "modelRevision": "revision-1", "modelDigest": "sha256:" + "a" * 64,
        "operations": ["chat"], "activeExecutions": 0, "maxConcurrency": 1,
    }
    assert client.post("/internal/cloud/v1/inference/execute", headers={"Authorization": "Bearer wrong"}, json=body()).status_code == 401
    response = client.post("/internal/cloud/v1/inference/execute", headers=headers, json=body())
    assert response.status_code == 200
    assert response.headers["cache-control"] == "no-store"
    assert response.json()["usage"] == {"inputTokens": 3, "outputTokens": 2}
    assert backend.calls == ["consume", "settle"]
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "invalid")
    assert cloud_api.cloud_mode_blocks_legacy()
    assert client.post("/internal/cloud/v1/inference/execute", headers=headers, json=body()).status_code == 503


def test_cloud_mode_blocks_legacy_execution_even_when_flag_is_invalid(monkeypatch):
    from fastapi import HTTPException
    from openconnect_inference import app as app_module
    from openconnect_inference.schemas import ExecuteRequest
    import pytest

    request = ExecuteRequest.model_validate({"schemaVersion": "openconnect.v1", "requestId": str(uuid4()),
        "input": {"messages": [{"role": "user", "content": "fixture"}]}})
    for flag in ("true", "invalid"):
        monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_ENABLED", flag)
        with pytest.raises(HTTPException) as error:
            app_module.execute(request)
        assert error.value.status_code == 503


def test_worker_token_file_authentication_fails_closed(monkeypatch, tmp_path):
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "true")
    monkeypatch.delenv("OPENCONNECT_WORKER_TOKEN", raising=False)
    token_file = tmp_path / "worker-token"
    token_file.write_bytes(b"file-token\n")
    monkeypatch.setenv("OPENCONNECT_WORKER_TOKEN_FILE", str(token_file))
    monkeypatch.setattr(cloud_api, "configured_client", lambda: Client())
    app = FastAPI()
    app.state.cloud_inference_runtime = Runtime()
    app.include_router(cloud_api.router)
    client = TestClient(app)
    assert client.get("/internal/cloud/v1/inference/ready", headers={"Authorization": "Bearer file-token"}).status_code == 200
    assert client.get("/internal/cloud/v1/inference/ready", headers={"Authorization": "Bearer wrong"}).status_code == 401
    monkeypatch.setenv("OPENCONNECT_WORKER_TOKEN", "another-token")
    assert client.get("/internal/cloud/v1/inference/ready", headers={"Authorization": "Bearer file-token"}).status_code == 401
    monkeypatch.delenv("OPENCONNECT_WORKER_TOKEN")
    for invalid in (b"", b"token with spaces", b"x" * 513):
        token_file.write_bytes(invalid)
        assert client.get("/internal/cloud/v1/inference/ready", headers={"Authorization": "Bearer file-token"}).status_code == 401
    token_file.unlink()
    assert client.get("/internal/cloud/v1/inference/ready", headers={"Authorization": "Bearer file-token"}).status_code == 401


def test_cloud_route_rejects_non_ascii_bearer_and_accepts_non_ascii_token(monkeypatch):
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "true")
    monkeypatch.setenv("OPENCONNECT_WORKER_TOKEN", "test-worker-token")
    app = FastAPI()
    app.include_router(cloud_api.router)
    app.state.cloud_inference_runtime = Runtime()
    client = TestClient(app)
    url = "/internal/cloud/v1/inference/ready"
    for raw in ("Bearer t\u00f6k\u00e9n".encode("latin-1"), "Bearer t\u00f6k\u00e9n".encode(), b"Bearer "):
        assert client.get(url, headers={"Authorization": raw}).status_code == 401


def test_meta_cloud_route_probes_provider_and_settles_reported_usage(monkeypatch):
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "true")
    monkeypatch.setenv("OPENCONNECT_WORKER_TOKEN", "test-worker-token")
    monkeypatch.delenv("OPENCONNECT_WORKER_TOKEN_FILE", raising=False)
    calls = []

    class MetaClient(Client):
        def consume(self, reservation, claim, payload, key):
            calls.append("consume")
            return {"status": "consumed", "reservedTokens": 1048580, "modelId": "muse-spark-1.3",
                    "modelRevision": "revision-1", "modelDigest": "sha256:" + "a" * 64}
        def settle(self, reservation, claim, input_tokens, output_tokens):
            calls.append(("settle", input_tokens, output_tokens))
            return True
        def observe(self, reservation, claim, input_tokens, output_tokens):
            calls.append(("observe", input_tokens, output_tokens))
            return True

    monkeypatch.setattr(cloud_api, "configured_client", lambda: MetaClient())
    monkeypatch.setattr("openconnect_inference.cloud.meta_model_visible", lambda **_: False)
    app = FastAPI()
    app.state.cloud_inference_runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="fixture-key",
        model_id="muse-spark-1.3", model_revision="revision-1", model_digest="sha256:" + "a" * 64,
        input_bound=1048576, timeout_seconds=5)
    app.include_router(cloud_api.router)
    client = TestClient(app)
    headers = {"Authorization": "Bearer test-worker-token"}
    assert client.get("/internal/cloud/v1/inference/ready", headers=headers).status_code == 503
    monkeypatch.setattr("openconnect_inference.cloud.meta_model_visible", lambda **_: True)
    assert client.get("/internal/cloud/v1/inference/ready", headers=headers).status_code == 200

    def post(**_kwargs):
        calls.append("provider")
        return {"model": "muse-spark-1.3", "choices": [{"finish_reason": "stop", "message": {"content": "answer"}}],
                "usage": {"prompt_tokens": 2, "completion_tokens": 1, "total_tokens": 3}}

    monkeypatch.setattr("openconnect_inference.cloud.post_json", post)
    envelope = body()
    payload = json.loads(base64.b64decode(envelope["payload"]))
    payload["modelId"] = "muse-spark-1.3"
    envelope["payload"] = base64.b64encode(json.dumps(payload).encode()).decode()
    response = client.post("/internal/cloud/v1/inference/execute", headers=headers, json=envelope)
    assert response.status_code == 200
    assert response.json()["usage"] == {"inputTokens": 2, "outputTokens": 1}
    assert "finishReason" not in response.json()
    assert calls == ["consume", "provider", ("observe", 2, 1), ("settle", 2, 1)]
    calls.clear()
    response = client.post("/internal/cloud/v1/inference/execute",
                           headers={**headers, "x-openconnect-inference-response": "finish-reason-v1"}, json=envelope)
    assert response.status_code == 200 and response.json()["finishReason"] == "stop"
    assert calls == ["consume", "provider", ("observe", 2, 1), ("settle", 2, 1)]


def test_negotiated_tool_calls_are_returned_with_provider_metadata_only_in_headers(monkeypatch):
    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "true")
    monkeypatch.setenv("OPENCONNECT_WORKER_TOKEN", "test-worker-token")
    monkeypatch.delenv("OPENCONNECT_WORKER_TOKEN_FILE", raising=False)

    class ToolClient(Client):
        def consume(self, reservation, claim, payload, key):
            return {"status": "consumed", "reservedTokens": 1048580, "modelId": "muse-spark-1.3",
                    "modelRevision": "revision-1", "modelDigest": "sha256:" + "a" * 64}
        def observe(self, *args):
            return True

    monkeypatch.setattr(cloud_api, "configured_client", lambda: ToolClient())
    tool_call = {"id": "call-1", "type": "function", "function": {"name": "lookup", "arguments": '{"id":"v1"}'}}
    monkeypatch.setattr("openconnect_inference.cloud.post_json", lambda **_: {
        "model": "muse-spark-1.3", "choices": [{"finish_reason": "tool_calls",
            "message": {"content": None, "tool_calls": [tool_call]}}],
        "usage": {"prompt_tokens": 2, "completion_tokens": 1, "total_tokens": 3}})
    app = FastAPI()
    app.state.cloud_inference_runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="fixture-key",
        model_id="muse-spark-1.3", model_revision="revision-1", model_digest="sha256:" + "a" * 64,
        input_bound=1048576, timeout_seconds=5)
    app.include_router(cloud_api.router)
    client = TestClient(app)
    envelope = body()
    payload = json.loads(base64.b64decode(envelope["payload"]))
    payload["modelId"] = "muse-spark-1.3"
    payload["input"]["tools"] = [{"type": "function", "function": {"name": "lookup", "parameters": {"type": "object"}}}]
    envelope["payload"] = base64.b64encode(json.dumps(payload).encode()).decode()
    headers = {"Authorization": "Bearer test-worker-token", "x-openconnect-inference-response": "tool-calls-v1"}
    response = client.post("/internal/cloud/v1/inference/execute", headers=headers, json=envelope)
    assert response.status_code == 200
    assert response.json()["toolCalls"] == [tool_call]
    assert response.json()["finishReason"] == "tool_calls"
    assert "executedProvider" not in response.json()
    assert response.headers["x-openconnect-executed-provider"] == "meta-model-api"
    legacy = client.post("/internal/cloud/v1/inference/execute",
                         headers={**headers, "x-openconnect-inference-response": "finish-reason-v1"}, json=envelope)
    assert legacy.status_code == 200
    assert "toolCalls" not in legacy.json()


def test_node_dispatcher_and_meta_worker_exchange_finish_reason_over_mtls(monkeypatch, tmp_path):
    if not shutil.which("openssl") or not shutil.which("node"):
        pytest.skip("Node and OpenSSL are required for the mTLS integration test")
    cert, key = tmp_path / "cert.pem", tmp_path / "key.pem"
    subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                    "-subj", "/CN=localhost", "-addext", "subjectAltName=IP:127.0.0.1,DNS:localhost",
                    "-keyout", str(key), "-out", str(cert)], check=True, capture_output=True)
    calls = []

    class MetaClient(Client):
        def consume(self, reservation, claim, payload, key):
            calls.append("consume")
            return {"status": "consumed", "reservedTokens": 7, "modelId": "registry/model-a",
                    "modelRevision": "revision-1", "modelDigest": "sha256:" + "a" * 64}
        def observe(self, reservation, claim, input_tokens, output_tokens):
            calls.append(("observe", input_tokens, output_tokens))
            return True
        def settle(self, reservation, claim, input_tokens, output_tokens):
            calls.append(("settle", input_tokens, output_tokens))
            return True

    tool_call = {"id": "call-1", "type": "function", "function": {"name": "lookup", "arguments": '{"id":"v1"}'}}
    def provider(**kwargs):
        calls.append("provider")
        if kwargs["payload"].get("tools"):
            return {"model": "registry/model-a", "choices": [{"finish_reason": "tool_calls",
                    "message": {"role": "assistant", "content": None, "tool_calls": [tool_call]}}],
                    "usage": {"prompt_tokens": 2, "completion_tokens": 4, "total_tokens": 6}}
        return {"model": "registry/model-a", "choices": [{"finish_reason": "length",
                "message": {"role": "assistant", "content": "partial"}}],
                "usage": {"prompt_tokens": 2, "completion_tokens": 4, "total_tokens": 6}}

    monkeypatch.setenv("OPENCONNECT_CLOUD_INFERENCE_ENABLED", "true")
    monkeypatch.setenv("OPENCONNECT_WORKER_TOKEN", "test-worker-token")
    monkeypatch.delenv("OPENCONNECT_WORKER_TOKEN_FILE", raising=False)
    monkeypatch.setattr(cloud_api, "configured_client", lambda: MetaClient())
    monkeypatch.setattr("openconnect_inference.cloud.post_json", provider)
    app = FastAPI()
    app.state.cloud_inference_runtime = MetaRuntime(origin="https://api.meta.ai/v1", api_key="fixture-key",
        model_id="registry/model-a", model_revision="revision-1", model_digest="sha256:" + "a" * 64,
        input_bound=3, timeout_seconds=5)
    app.include_router(cloud_api.router)
    listener = socket.socket()
    listener.bind(("127.0.0.1", 0))
    listener.listen(32)
    server = uvicorn.Server(uvicorn.Config(app, log_level="error", ssl_certfile=str(cert), ssl_keyfile=str(key),
        ssl_ca_certs=str(cert), ssl_cert_reqs=2))
    thread = threading.Thread(target=server.run, kwargs={"sockets": [listener]}, daemon=True)
    thread.start()
    try:
        deadline = time.monotonic() + 10
        while not server.started and thread.is_alive() and time.monotonic() < deadline:
            time.sleep(0.02)
        assert server.started, "disposable worker did not start"
        request = body()
        worker_payload = json.loads(base64.b64decode(request["payload"]))
        args = {"port": listener.getsockname()[1], "cert": str(cert), "key": str(key),
                "request": request, "payload": worker_payload}
        script = """
import { readFileSync } from 'node:fs';
import { createInferenceDispatcher } from './cloud/gateway/inference-dispatch.mjs';
const config = JSON.parse(readFileSync(0, 'utf8'));
const ca = readFileSync(config.cert), privateKey = readFileSync(config.key);
const dispatcher = createInferenceDispatcher({ origin: `https://127.0.0.1:${config.port}/`, ca,
  certificate: ca, privateKey, workerToken: 'test-worker-token' });
const result = await dispatcher.executeClaimed({ payload: Buffer.from(JSON.stringify(config.payload)),
  key: Buffer.alloc(32), reservationId: config.request.reservationId, claimId: config.request.claimId,
  requestId: config.payload.requestId, modelId: config.payload.modelId, reservedTokens: 7, maxOutputTokens: 4 });
process.stdout.write(JSON.stringify(result));
"""
        completed = subprocess.run(["node", "--input-type=module", "-e", script], input=json.dumps(args),
            text=True, capture_output=True, cwd=Path(__file__).resolve().parents[4], timeout=15, check=True)
        assert json.loads(completed.stdout) == {"status": "completed", "result": {"output": "partial",
            "usage": {"inputTokens": 2, "outputTokens": 4}, "finishReason": "length",
            "executedProvider": "meta-model-api", "fallbackUsed": False}}
        assert calls == ["consume", "provider", ("observe", 2, 4), ("settle", 2, 4)]
        calls.clear()
        worker_payload["input"]["tools"] = [{"type": "function", "function": {"name": "lookup", "parameters": {"type": "object"}}}]
        tool_script = """
import { readFileSync } from 'node:fs';
import { createHmac } from 'node:crypto';
import { handle } from './cloud/gateway/gateway.mjs';
import { createInferenceDispatcher } from './cloud/gateway/inference-dispatch.mjs';
import { createFingerprintKeyring } from './cloud/gateway/request-fingerprint.mjs';
import { createInferenceAccessMonitor } from './cloud/gateway/inference-access-monitor.mjs';
const config = JSON.parse(readFileSync(0, 'utf8'));
const ca = readFileSync(config.cert), privateKey = readFileSync(config.key);
const dispatcher = createInferenceDispatcher({ origin: `https://127.0.0.1:${config.port}/`, ca,
  certificate: ca, privateKey, workerToken: 'test-worker-token' });
const id = config.request.reservationId;
const payload = { ...config.payload, schemaVersion: 'openconnect.cloud.inference/v1', capability: 'inference.chat',
  expiresAt: new Date(Date.now() + 60000).toISOString() };
const authorization = {
  authorize: async () => ({ authorized: true, identity: { credentialId: id, tenantId: id, applicationId: id, environment: 'Development' } }),
  findInferenceFingerprintKey: async () => ({ status: 'not_found' }),
  inspectInference: async () => ({ allowed: true, code: 'allowed' }),
  reserveInference: async () => ({ status: 'reserved', reservationId: id }),
  claimInference: async () => ({ status: 'claimed', claimId: config.request.claimId }),
  verifyInferenceClaim: async () => true,
  inspectInferenceOutput: async () => ({ allowed: true, code: 'allowed' }),
};
const keyring = createFingerprintKeyring({ activeKeyId: 'key', keys: [{ id: 'key', key: Buffer.alloc(32, 1) }] });
const inferenceExecution = { keyring, dispatcher, deployment: { endpointReference: 'worker' },
  probe: { probe: async () => true }, createAccessMonitor: createInferenceAccessMonitor,
  quote: async ({ payload, key }) => ({ requestId: config.payload.requestId, modelId: config.payload.modelId,
    maxOutputTokens: 4, inputTokenUpperBound: 3, workerPayloadFingerprint: createHmac('sha256', key).update(payload).digest('base64') }) };
try {
  const response = await handle({ url: 'http://localhost/cloud/v1/inference/chat', method: 'POST',
    headers: new Headers({ authorization: 'Bearer fixture', 'content-type': 'application/json' }),
    readBody: async () => ({ bytes: Buffer.from(JSON.stringify(payload)) }) }, { authorization, inferenceExecution });
  process.stdout.write(JSON.stringify({ status: response.status, body: await response.json(), finish: response.headers.get('x-openconnect-finish-reason') }));
} finally { keyring.dispose(); }
"""
        completed = subprocess.run(["node", "--input-type=module", "-e", tool_script], input=json.dumps(args),
            text=True, capture_output=True, cwd=Path(__file__).resolve().parents[4], timeout=15, check=True)
        result = json.loads(completed.stdout)
        assert result["status"] == 200
        assert result["finish"] == "tool_calls"
        assert result["body"]["toolCalls"] == [tool_call]
        assert result["body"]["usage"] == {"inputTokens": 2, "outputTokens": 4}
        assert calls == ["consume", "provider", ("observe", 2, 4), ("settle", 2, 4)]
    finally:
        server.should_exit = True
        thread.join(timeout=10)
        listener.close()
        assert not thread.is_alive(), "disposable worker did not stop"
