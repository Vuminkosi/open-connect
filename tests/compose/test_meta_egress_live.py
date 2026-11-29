"""Opt-in Docker isolation test for the Meta egress relay."""

import os
import hashlib
import json
from pathlib import Path
import subprocess
import tempfile
import time
import unittest
import uuid

INFERENCE_IMAGE = os.environ.get("OC_BETA_TEST_INFERENCE_IMAGE", "openconnect-beta-inference-validation:local")
GATEWAY_IMAGE = os.environ.get("OC_BETA_TEST_GATEWAY_IMAGE", "openconnect-beta-gateway-validation:local")
EGRESS_IMAGE = os.environ.get("OC_BETA_TEST_META_EGRESS_IMAGE", "openconnect-meta-egress-validation:local")


@unittest.skipUnless(os.environ.get("OC_BETA_RUN_META_EGRESS_INTEGRATION") == "1", "requires disposable Docker networks")
class MetaEgressLiveTests(unittest.TestCase):
    def test_non_root_gateway_and_worker_load_mounted_provider_contract(self):
        with tempfile.TemporaryDirectory(prefix="oc-meta-mounts-test-") as directory:
            base = Path(directory)
            contract = base / "contract.json"
            key = base / "api-key"
            token = base / "proxy-token"
            contract.write_text(json.dumps({"schemaVersion": "openconnect.cloud.meta-contract/v1",
                "provider": "meta-model-api", "origin": "https://api.meta.ai/v1", "modelId": "muse-spark-1.3",
                "modelRevision": "test-revision", "contextWindow": 1048576}), encoding="utf-8")
            key.write_text("disposable-api-credential", encoding="ascii")
            token.write_text("a" * 40, encoding="ascii")
            digest = "sha256:" + hashlib.sha256(contract.read_bytes()).hexdigest()
            worker_script = """
import openconnect_inference.cloud_runtime as runtime
runtime.configured_client = lambda: object()
assert runtime.load_cloud_runtime() is not None
"""
            worker = ["docker", "run", "--rm", "--network", "none", "--read-only", "--user", "10001:10001",
                "-v", f"{contract}:/run/openconnect-meta/contract:ro", "-v", f"{key}:/run/openconnect-meta/key:ro",
                "-v", f"{token}:/run/openconnect-meta/token:ro", "-e", "OPENCONNECT_CLOUD_INFERENCE_ENABLED=true",
                "-e", "OPENCONNECT_CLOUD_INFERENCE_PROVIDER=meta-model-api", "-e", "OPENCONNECT_CLOUD_CONTRACT_VERSION=meta-contract-v1",
                "-e", "OPENCONNECT_CLOUD_MODEL_ID=muse-spark-1.3", "-e", "OPENCONNECT_CLOUD_MODEL_REVISION=test-revision",
                "-e", f"OPENCONNECT_CLOUD_MODEL_DIGEST={digest}", "-e", "OPENCONNECT_CLOUD_META_ORIGIN=https://api.meta.ai/v1",
                "-e", "OPENCONNECT_CLOUD_META_CONTRACT_FILE=/run/openconnect-meta/contract",
                "-e", "OPENCONNECT_CLOUD_META_API_KEY_FILE=/run/openconnect-meta/key",
                "-e", "OPENCONNECT_CLOUD_META_PROXY_TOKEN_FILE=/run/openconnect-meta/token", "--entrypoint", "python",
                INFERENCE_IMAGE, "-c", worker_script]
            gateway_script = """
import {inferenceTokenizerFromEnvironment} from './inference-tokenizer-configuration.mjs';
if (!inferenceTokenizerFromEnvironment(process.env)) process.exit(1);
"""
            gateway = ["docker", "run", "--rm", "--network", "none", "--read-only", "--user", "10001:10001",
                "-v", f"{contract}:/run/openconnect-meta/contract:ro", "-e", "CLOUD_INFERENCE_TOKENIZER_ENABLED=true",
                "-e", "CLOUD_INFERENCE_PROVIDER=meta-model-api", "-e", "CLOUD_INFERENCE_CONTRACT_VERSION=meta-contract-v1",
                "-e", "CLOUD_INFERENCE_MODEL_ID=muse-spark-1.3", "-e", "CLOUD_INFERENCE_MODEL_REVISION=test-revision",
                "-e", f"CLOUD_INFERENCE_MODEL_DIGEST={digest}", "-e", "CLOUD_INFERENCE_META_CONTRACT_FILE=/run/openconnect-meta/contract",
                "--entrypoint", "node", GATEWAY_IMAGE, "--input-type=module", "-e", gateway_script]
            for command in (worker, gateway):
                subprocess.run(command, check=True, capture_output=True, text=True)
            contract.write_text('{"invalid":true}', encoding="utf-8")
            for command in (worker, gateway):
                result = subprocess.run(command, capture_output=True, text=True)
                self.assertNotEqual(0, result.returncode, "tampered contract must prevent startup")

    def test_worker_has_no_direct_egress_and_relay_enforces_destination_and_secret(self):
        suffix = uuid.uuid4().hex[:12]
        private, outbound, relay = ("oc-meta-" + suffix + part for part in ("-private", "-outbound", "-relay"))
        created = []
        relay_started = False

        def run(args, **kwargs):
            return subprocess.run(args, check=True, **kwargs)

        with tempfile.TemporaryDirectory(prefix="oc-meta-egress-test-") as directory:
            token_file = Path(directory) / "proxy-token"
            token_file.write_text("a" * 40 + "\n", encoding="ascii")
            try:
                run(["docker", "network", "create", "--internal", private], stdout=subprocess.DEVNULL)
                created.append(private)
                run(["docker", "network", "create", outbound], stdout=subprocess.DEVNULL)
                created.append(outbound)
                run(["docker", "run", "-d", "--rm", "--name", relay, "--network", private, "--network-alias", "meta-egress",
                     "--read-only", "--cap-drop", "ALL", "--security-opt", "no-new-privileges:true",
                     "-v", f"{token_file}:/run/openconnect-meta/proxy-token:ro", EGRESS_IMAGE],
                    stdout=subprocess.DEVNULL)
                relay_started = True
                run(["docker", "network", "connect", outbound, relay], stdout=subprocess.DEVNULL)
                for _ in range(30):
                    state = subprocess.run(["docker", "exec", relay, "node", "-e",
                                            "const s=require('net').connect(8080,'127.0.0.1',()=>s.end());s.on('error',()=>process.exit(1));"],
                                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                    if state.returncode == 0:
                        break
                    time.sleep(0.5)
                else:
                    self.fail("Meta relay did not become ready")
                script = """
import base64, socket
try:
    s=socket.create_connection(('1.1.1.1',443),timeout=2)
except OSError:
    pass
else:
    s.close(); raise AssertionError('worker has direct egress')
def request(target, token):
    s=socket.create_connection(('meta-egress',8080),timeout=5)
    auth=base64.b64encode(('openconnect:'+token).encode()).decode()
    s.sendall(('CONNECT '+target+' HTTP/1.1\\r\\nHost: '+target+'\\r\\nProxy-Authorization: Basic '+auth+'\\r\\n\\r\\n').encode())
    data=b''
    while b'\\r\\n\\r\\n' not in data:
        part=s.recv(4096)
        if not part: break
        data+=part
    s.close()
    return data.split(b' ',2)[1]
assert request('example.com:443','a'*40)==b'403'
assert request('api.meta.ai:443','b'*40)==b'407'
"""
                if os.environ.get("OC_BETA_RUN_META_PROVIDER_PROBE") == "1":
                    script += "\nassert request('api.meta.ai:443','a'*40)==b'200'\n"
                run(["docker", "run", "--rm", "--network", private, "--entrypoint", "python",
                     INFERENCE_IMAGE, "-c", script], capture_output=True, text=True)
            finally:
                if relay_started:
                    subprocess.run(["docker", "stop", relay], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                for network in reversed(created):
                    subprocess.run(["docker", "network", "rm", network], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
