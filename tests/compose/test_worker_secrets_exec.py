import importlib.util
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("worker_secrets_exec", ROOT / "scripts/beta/worker_secrets_exec.py")
wrapper = importlib.util.module_from_spec(spec)
spec.loader.exec_module(wrapper)


def test_files_override_nothing_and_invalid_inputs_fail(tmp_path):
    token = tmp_path / "token"
    token.write_text("worker-token-12345", encoding="ascii")
    env = {"OPENCONNECT_WORKER_TOKEN_FILE": str(token)}
    assert wrapper.apply(env)["OPENCONNECT_WORKER_TOKEN"] == "worker-token-12345"
    with pytest.raises(ValueError, match="worker_secret_conflict"):
        wrapper.apply(dict(env, OPENCONNECT_WORKER_TOKEN="different-token"))
    token.write_text("abc\nsecret", encoding="ascii")
    with pytest.raises(ValueError, match="worker_secret_invalid"):
        wrapper.apply(env)
    with pytest.raises(ValueError, match="worker_secret_path_invalid"):
        wrapper.apply({"OPENCONNECT_WORKER_TOKEN_FILE": "relative"})
