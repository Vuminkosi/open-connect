"""Build a release-bound catalog from persistent deployment identities."""

import json
import os
from pathlib import Path
import re
import tempfile
import uuid

from bootstrap_state import _lock, _sync_directory


DIGEST = re.compile(r"sha256:[0-9a-f]{64}")
TOKEN = re.compile(r"[A-Za-z0-9._-]{1,128}")
REGION = re.compile(r"[A-Za-z0-9._-]{1,80}")
CONTRACT = re.compile(r"[A-Za-z0-9._-]{1,32}")
MODEL = re.compile(r"[A-Za-z0-9][A-Za-z0-9._:/-]{0,255}")
REVISION = re.compile(r"[A-Za-z0-9][A-Za-z0-9._:/-]{0,255}")
ID_KEYS = ("CLOUD_INFERENCE_DEPLOYMENT_ID", "CLOUD_LIVEUI_DEPLOYMENT_ID", "CLOUD_VOICE_DEPLOYMENT_ID")


def _unique(pairs):
    value = {}
    for key, item in pairs:
        if key in value:
            raise ValueError("catalog_bindings_invalid")
        value[key] = item
    return value


def _validate_bindings(value: object) -> dict[str, str]:
    if not isinstance(value, dict) or set(value) != set(ID_KEYS):
        raise ValueError("catalog_bindings_invalid")
    try:
        if any(not isinstance(value[key], str) or str(uuid.UUID(value[key])) != value[key] or
               uuid.UUID(value[key]).int == 0 for key in ID_KEYS) or len({value[key] for key in ID_KEYS}) != 3:
            raise ValueError
    except (ValueError, TypeError, AttributeError):
        raise ValueError("catalog_bindings_invalid") from None
    return value


def _bindings(path: Path) -> dict[str, str]:
    if not path.is_absolute() or not path.is_file():
        raise ValueError("catalog_bindings_unavailable")
    with path.open("rb") as stream:
        data = stream.read(4097)
    if not 0 < len(data) <= 4096:
        raise ValueError("catalog_bindings_invalid")
    return _validate_bindings(json.loads(data, object_pairs_hook=_unique))


def _required(environment: dict[str, str], name: str, pattern: re.Pattern[str]) -> str:
    value = environment.get(name, "")
    if not isinstance(value, str) or not pattern.fullmatch(value) or value == "sha256:" + "0" * 64:
        raise ValueError("catalog_configuration_invalid")
    return value


def _limit(environment: dict[str, str], name: str) -> int:
    value = environment.get(name, "1")
    if not re.fullmatch(r"(?:[1-9]|1[0-6])", value):
        raise ValueError("catalog_configuration_invalid")
    return int(value)


def build(environment: dict[str, str], bindings: dict[str, str]) -> bytes:
    bindings = _validate_bindings(bindings)
    region = _required(environment, "OC_BETA_REGION", REGION)
    inference_model = _required(environment, "CLOUD_INFERENCE_MODEL_ID", MODEL)
    inference_contract = _required(environment, "CLOUD_INFERENCE_CONTRACT_VERSION", CONTRACT)
    meta_models = {"muse-spark-1.3", "muse-spark-1.3-contributor"}
    if (inference_model in meta_models) != (inference_contract == "meta-contract-v1"):
        raise ValueError("catalog_configuration_invalid")
    models = (
        ("inference.chat", "CLOUD_INFERENCE_DEPLOYMENT_ID", "CLOUD_INFERENCE_ENDPOINT_REFERENCE",
         inference_contract, inference_model, "CLOUD_INFERENCE_MODEL_REVISION", "CLOUD_INFERENCE_MODEL_DIGEST",
         "OC_BETA_RELEASE_INFERENCE_IMAGE_DIGEST", "OC_BETA_INFERENCE_CONCURRENCY"),
        ("inference.liveui", "CLOUD_LIVEUI_DEPLOYMENT_ID", "CLOUD_LIVEUI_ENDPOINT_REFERENCE",
         _required(environment, "CLOUD_LIVEUI_CONTRACT_VERSION", CONTRACT),
         _required(environment, "CLOUD_LIVEUI_MODEL_ID", MODEL), "CLOUD_LIVEUI_MODEL_REVISION", "CLOUD_LIVEUI_MODEL_DIGEST",
         "OC_BETA_RELEASE_LIVEUI_IMAGE_DIGEST", "OC_BETA_LIVEUI_CONCURRENCY"),
        ("voice.synthesize", "CLOUD_VOICE_DEPLOYMENT_ID", "CLOUD_VOICE_ENDPOINT_REFERENCE",
         _required(environment, "CLOUD_VOICE_CONTRACT_VERSION", CONTRACT),
         _required(environment, "OC_KOKORO_MODEL", MODEL), "OC_KOKORO_MODEL_REVISION", "OC_KOKORO_MODEL_DIGEST",
         "OC_BETA_RELEASE_VOICE_IMAGE_DIGEST", "OC_BETA_VOICE_CONCURRENCY"),
    )
    result = []
    for capability, binding, endpoint, contract, model, revision, digest, image, limit in models:
        result.append({"id": bindings[binding], "capabilityId": capability,
                       "endpointReference": _required(environment, endpoint, TOKEN), "transport": "https-mtls",
                       "region": region, "contractVersion": contract, "modelId": model,
                       "modelRevision": _required(environment, revision, REVISION),
                       "modelDigest": _required(environment, digest, DIGEST),
                       "imageDigest": _required(environment, image, DIGEST),
                       "concurrencyLimit": _limit(environment, limit), "enabled": True})
    if len({item["endpointReference"] for item in result}) != 3:
        raise ValueError("catalog_configuration_invalid")
    return json.dumps(result, sort_keys=True, separators=(",", ":")).encode("ascii")


def publish(output: Path, data: bytes, group: int = 10001) -> None:
    if not isinstance(data, bytes) or not 0 < len(data) <= 32768:
        raise ValueError("catalog_output_invalid")
    if not output.is_absolute() or any(p.is_symlink() for p in (output, *output.parents)):
        raise ValueError("catalog_output_invalid")
    output.mkdir(mode=0o750, parents=True, exist_ok=True)
    if not output.is_dir() or output.stat().st_uid != 0:
        raise ValueError("catalog_output_invalid")
    if output.stat().st_mode & 0o027 and any(output.iterdir()):
        raise ValueError("catalog_permissions_invalid")
    os.chown(output, 0, group)
    os.chmod(output, 0o750)
    lock = output / ".catalog.lock"
    if lock.is_symlink():
        raise ValueError("catalog_output_invalid")
    with _lock(lock):
        target = output / "catalog.json"
        if target.is_symlink() or (target.exists() and not target.is_file()):
            raise ValueError("catalog_output_invalid")
        if target.exists():
            info = target.stat()
            if info.st_uid != 0 or info.st_gid != group or info.st_mode & 0o777 != 0o440 or info.st_size > 32768:
                raise ValueError("catalog_permissions_invalid")
            if target.read_bytes() == data:
                return
        temporary = None
        try:
            with tempfile.NamedTemporaryFile(dir=output, prefix=".catalog-staging-", delete=False) as stream:
                temporary = Path(stream.name)
                os.fchmod(stream.fileno(), 0o440)
                os.fchown(stream.fileno(), 0, group)
                stream.write(data)
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(temporary, target)
            _sync_directory(output)
        finally:
            if temporary is not None:
                temporary.unlink(missing_ok=True)


if __name__ == "__main__":
    try:
        environment = dict(os.environ)
        environment["CLOUD_LIVEUI_MODEL_DIGEST"] = "sha256:" + environment.get("CLOUD_LIVEUI_MODEL_SHA256", "")
        data = build(environment, _bindings(Path("/run/openconnect-bindings/current/settings.json")))
        publish(Path("/bootstrap-catalog"), data)
        print("catalog_manifest_ready")
    except Exception as exc:
        code = str(exc)
        if not re.fullmatch(r"catalog_[a-z_]{1,80}", code):
            code = "catalog_manifest_unavailable"
        raise SystemExit(code) from None
