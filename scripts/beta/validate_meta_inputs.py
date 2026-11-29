"""Validate Meta overlay inputs without exposing provider credentials."""

import hashlib
import json
import re
import sys
from pathlib import Path


def read_input(name: str, limit: int) -> bytes:
    path = Path(name)
    if not path.is_absolute() or not path.is_file():
        raise ValueError("invalid input file")
    with path.open("rb") as source:
        data = source.read(limit + 1)
    if not data or len(data) > limit:
        raise ValueError("invalid input length")
    return data


def unique_object(pairs: list[tuple[str, object]]) -> dict[str, object]:
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate key")
        result[key] = value
    return result


def secret(data: bytes) -> bytes:
    if data.endswith(b"\r\n"):
        return data[:-2]
    if data.endswith(b"\n"):
        return data[:-1]
    return data


def validate(contract_path: str, key_path: str, token_path: str, revision: str, digest: str,
             model_id: str = "muse-spark-1.3") -> None:
    contract = read_input(contract_path, 4096)
    if digest != "sha256:" + hashlib.sha256(contract).hexdigest():
        raise ValueError("contract digest mismatch")
    parsed = json.loads(contract, object_pairs_hook=unique_object)
    expected = {
        "schemaVersion": "openconnect.cloud.meta-contract/v1",
        "provider": "meta-model-api",
        "origin": "https://api.meta.ai/v1",
        "modelId": model_id,
        "modelRevision": revision,
        "contextWindow": 1048576,
    }
    if (model_id not in {"muse-spark-1.3", "muse-spark-1.3-contributor"} or
            not isinstance(parsed, dict) or not revision or parsed != expected or
            type(parsed.get("contextWindow")) is not int):
        raise ValueError("invalid contract")
    key = secret(read_input(key_path, 4096))
    token = secret(read_input(token_path, 130))
    if not re.fullmatch(rb"[!-~]+", key) or not re.fullmatch(rb"[A-Za-z0-9_-]{32,128}", token):
        raise ValueError("invalid secret")
    if key == token or any(marker in key.lower() or marker in token.lower() for marker in
                           (b"placeholder", b"change-me", b"changeme", b"replace-me", b"your-api-key")):
        raise ValueError("invalid secret")


if __name__ == "__main__":
    try:
        if len(sys.argv) not in (6, 7):
            raise ValueError("invalid arguments")
        validate(*sys.argv[1:])
    except (ValueError, OSError, UnicodeError, json.JSONDecodeError):
        print("Meta provider input validation failed", file=sys.stderr)
        sys.exit(1)
