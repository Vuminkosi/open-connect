"""Persist deployment bindings without replacing an installation identity."""

import json
import os
from pathlib import Path
import tempfile
import uuid

import bootstrap_state


NAMES = ("inference", "liveui", "voice")


def _uuid(value: str) -> str:
    try:
        parsed = uuid.UUID(value)
        if str(parsed) != value or parsed.int == 0:
            raise ValueError
    except (ValueError, TypeError, AttributeError):
        raise ValueError("deployment_binding_invalid") from None
    return value


def _unique(pairs: list[tuple[str, object]]) -> dict[str, object]:
    result = {}
    for name, value in pairs:
        if name in result:
            raise ValueError("deployment_binding_invalid")
        result[name] = value
    return result


def _marker(root: Path) -> None:
    marker = root / ".deployment-bindings-initialized"
    expected = b"openconnect-deployment-bindings-v1\n"
    if marker.is_symlink():
        raise ValueError("deployment_binding_marker_invalid")
    if marker.exists():
        if (not marker.is_file() or marker.stat().st_size != len(expected) or
                (os.name != "nt" and marker.stat().st_mode & 0o077) or marker.read_bytes() != expected):
            raise ValueError("deployment_binding_marker_invalid")
        return
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(dir=root, prefix=".bindings-marker-", delete=False) as stream:
            temporary = Path(stream.name)
            os.fchmod(stream.fileno(), 0o600)
            stream.write(expected)
            stream.flush()
            os.fsync(stream.fileno())
        os.link(temporary, marker)
        bootstrap_state._sync_directory(root)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def initialize(root: Path, overrides: dict[str, str] | None = None) -> dict[str, str]:
    if overrides is None:
        overrides = {}
    if not isinstance(overrides, dict):
        raise ValueError("deployment_binding_invalid")
    if not set(overrides) <= set(NAMES):
        raise ValueError("deployment_binding_invalid")
    requested = {name: _uuid(value) for name, value in overrides.items()}
    bootstrap_state.initialize(root)
    with bootstrap_state._lock(root / ".bootstrap.lock"):
        identity = json.loads((root / "state" / "identity.json").read_text(encoding="ascii"), object_pairs_hook=_unique)
        reserved = {_uuid(identity["deployment"]), _uuid(identity["supervisor-tenant"])}
        binding = root / "deployment-bindings.json"
        marker = root / ".deployment-bindings-initialized"
        if binding.is_symlink():
            raise ValueError("deployment_binding_invalid")
        if binding.exists():
            if not binding.is_file() or binding.stat().st_size > 4096 or (os.name != "nt" and binding.stat().st_mode & 0o077):
                raise ValueError("deployment_binding_invalid")
            value = json.loads(binding.read_text(encoding="ascii"), object_pairs_hook=_unique)
            if not isinstance(value, dict) or set(value) != set(NAMES):
                raise ValueError("deployment_binding_invalid")
            bindings = {name: _uuid(value[name]) for name in NAMES}
            if len(set(bindings.values())) != len(NAMES) or reserved.intersection(bindings.values()):
                raise ValueError("deployment_binding_invalid")
            if any(bindings[name] != entry for name, entry in requested.items()):
                raise ValueError("deployment_binding_conflict")
            _marker(root)
            return bindings
        if marker.exists() or marker.is_symlink():
            raise ValueError("deployment_binding_missing")
        bindings = {name: requested.get(name, identity[name]) for name in NAMES}
        if len(set(bindings.values())) != len(NAMES) or reserved.intersection(bindings.values()):
            raise ValueError("deployment_binding_invalid")
        temporary = None
        try:
            with tempfile.NamedTemporaryFile(dir=root, prefix=".bindings-staging-", delete=False) as stream:
                temporary = Path(stream.name)
                os.fchmod(stream.fileno(), 0o600)
                stream.write(json.dumps(bindings, sort_keys=True, separators=(",", ":")).encode("ascii"))
                stream.flush()
                os.fsync(stream.fileno())
            os.link(temporary, binding)
            bootstrap_state._sync_directory(root)
            _marker(root)
            return bindings
        finally:
            if temporary is not None:
                temporary.unlink(missing_ok=True)
