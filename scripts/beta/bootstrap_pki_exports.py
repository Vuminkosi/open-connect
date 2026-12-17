"""Publish narrowly scoped internal TLS identities to per-service volumes."""

from __future__ import annotations

import hashlib
import base64
import hmac
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

from bootstrap_pki import _openssl, _validate
from bootstrap_state import _lock, _sync_directory


ROLES = {
    "cloud-gateway": {
        "authority-ca.crt": "authorities/authority-server/ca.crt",
        "authority-client.crt": "identities/gateway-authority-client/tls.crt",
        "authority-client.key": "identities/gateway-authority-client/tls.key",
        "inference-client.crt": "identities/gateway-inference-client/tls.crt",
        "inference-client.key": "identities/gateway-inference-client/tls.key",
        "liveui-client.crt": "identities/gateway-liveui-client/tls.crt",
        "liveui-client.key": "identities/gateway-liveui-client/tls.key",
        "worker-tls-client.crt": "identities/gateway-worker-tls-client/tls.crt",
        "worker-tls-client.key": "identities/gateway-worker-tls-client/tls.key",
        "worker-server-ca.crt": "authorities/worker-server/ca.crt",
    },
    "inference": {
        "server.crt": "identities/inference-server/tls.crt",
        "server.key": "identities/inference-server/tls.key",
        "server-ca.crt": "authorities/worker-server/ca.crt",
        "gateway-client-ca.crt": "authorities/inference-client/ca.crt",
        "authority-ca.crt": "authorities/authority-server/ca.crt",
        "authority-client.crt": "identities/inference-authority-client/tls.crt",
        "authority-client.key": "identities/inference-authority-client/tls.key",
        "health-client.crt": "identities/health-inference-client/tls.crt",
        "health-client.key": "identities/health-inference-client/tls.key",
    },
    "liveui": {
        "server.crt": "identities/liveui-server/tls.crt",
        "server.key": "identities/liveui-server/tls.key",
        "server-ca.crt": "authorities/worker-server/ca.crt",
        "gateway-client-ca.crt": "authorities/liveui-client/ca.crt",
        "authority-ca.crt": "authorities/authority-server/ca.crt",
        "authority-client.crt": "identities/liveui-authority-client/tls.crt",
        "authority-client.key": "identities/liveui-authority-client/tls.key",
        "health-client.crt": "identities/health-liveui-client/tls.crt",
        "health-client.key": "identities/health-liveui-client/tls.key",
    },
    "voice": {
        "authority-ca.crt": "authorities/authority-server/ca.crt",
        "authority-client.crt": "identities/voice-authority-client/tls.crt",
        "authority-client.key": "identities/voice-authority-client/tls.key",
    },
    "worker-tls": {
        "server.crt": "identities/worker-tls-server/tls.crt",
        "server.key": "identities/worker-tls-server/tls.key",
        "ca.crt": "authorities/worker-server/ca.crt",
        "client-ca.crt": "authorities/worker-tls-client/ca.crt",
    },
    "worker-server-trust": {
        "ca.crt": "authorities/worker-server/ca.crt",
    },
    "docs-worker": {
        "client.crt": "identities/docs-worker-client/tls.crt",
        "client.key": "identities/docs-worker-client/tls.key",
        "ca.crt": "authorities/worker-server/ca.crt",
    },
    "app-worker": {
        "client.crt": "identities/app-worker-client/tls.crt",
        "client.key": "identities/app-worker-client/tls.key",
        "ca.crt": "authorities/worker-server/ca.crt",
    },
    "app-authority-ca": {
        "ca.crt": "authorities/authority-server/ca.crt",
    },
}

PFX_ROLES = {
    "docs-server": ("authority-server", "authority-server", "server.pfx"),
    "host-privacy": ("privacy-authority-client", "authority-client", "client.pfx"),
    "app-data-protection": ("data-protection", None, "certificate.pfx"),
}
DATA_ROLES = frozenset({"deployment-bindings"})


def _regular_bytes(path: Path, maximum: int = 32768) -> bytes:
    if any(part.is_symlink() for part in (path, *path.parents)) or not path.is_file():
        raise ValueError("pki_export_source_invalid")
    with path.open("rb") as stream:
        data = stream.read(maximum + 1)
    if not data or len(data) > maximum:
        raise ValueError("pki_export_source_invalid")
    return data


def _pipe(command: list[str], data: bytes) -> bytes:
    result = subprocess.run(command, input=data, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, check=False)
    if result.returncode:
        raise ValueError("pki_export_pfx_invalid")
    return result.stdout


def pfx_password(role: str, secret: bytes) -> bytes:
    if (role not in PFX_ROLES or len(secret) != 43 or
            not all(byte in b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-" for byte in secret)):
        raise ValueError("pki_export_password_invalid")
    return base64.urlsafe_b64encode(hmac.digest(secret, ("openconnect/pfx/" + role).encode("ascii"), "sha256")).rstrip(b"=")


def _pfx(state: Path, role: str, secret: bytes) -> tuple[bytes, bytes]:
    identity, issuer, _ = PFX_ROLES[role]
    password = pfx_password(role, secret)
    target_dir = state / "pfx"
    if target_dir.is_symlink():
        raise ValueError("pki_export_pfx_invalid")
    target_dir.mkdir(mode=0o700, exist_ok=True)
    if not target_dir.is_dir() or target_dir.stat().st_uid != 0 or target_dir.stat().st_mode & 0o077:
        raise ValueError("pki_export_pfx_invalid")
    lock = target_dir / ".pfx.lock"
    if lock.is_symlink():
        raise ValueError("pki_export_pfx_invalid")
    with _lock(lock):
        pass_path = None
        candidate = None
        try:
            with tempfile.NamedTemporaryFile(dir=target_dir, prefix=".pass-", delete=False) as stream:
                pass_path = Path(stream.name)
                os.fchmod(stream.fileno(), 0o600)
                stream.write(password)
                stream.flush()
                os.fsync(stream.fileno())
            pfx = target_dir / f"{role}.pfx"
            if pfx.is_symlink() or (pfx.exists() and not pfx.is_file()):
                raise ValueError("pki_export_pfx_invalid")
            if not pfx.exists():
                with tempfile.NamedTemporaryFile(dir=target_dir, prefix=".pfx-", delete=False) as stream:
                    candidate = Path(stream.name)
                    os.fchmod(stream.fileno(), 0o600)
                identity_dir = state / "identities" / identity
                command = ["pkcs12", "-export", "-in", str(identity_dir / "tls.crt"),
                           "-inkey", str(identity_dir / "tls.key"), "-out", str(candidate),
                           "-passout", f"file:{pass_path}"]
                if issuer is not None:
                    command.extend(["-certfile", str(state / "authorities" / issuer / "ca.crt")])
                _openssl(*command)
                with candidate.open("rb") as stream:
                    os.fsync(stream.fileno())
                os.link(candidate, pfx)
                _sync_directory(target_dir)
            if pfx.stat().st_uid != 0 or pfx.stat().st_mode & 0o077:
                raise ValueError("pki_export_pfx_invalid")
            output = _regular_bytes(pfx, 65536)
            certificate = _openssl("pkcs12", "-in", str(pfx), "-passin", f"file:{pass_path}", "-clcerts", "-nokeys")
            private = _openssl("pkcs12", "-in", str(pfx), "-passin", f"file:{pass_path}", "-nocerts", "-nodes")
            public_from_cert = _pipe(["openssl", "x509", "-pubkey", "-noout"], certificate)
            public_from_key = _pipe(["openssl", "pkey", "-pubout"], private)
            cert_path = state / "identities" / identity / "tls.crt"
            expected = _openssl("x509", "-in", str(cert_path), "-pubkey", "-noout")
            if (public_from_cert != expected or public_from_key != expected or
                    _pipe(["openssl", "x509", "-outform", "DER"], certificate) !=
                    _openssl("x509", "-in", str(cert_path), "-outform", "DER")):
                raise ValueError("pki_export_pfx_invalid")
            return output, password
        finally:
            if pass_path is not None:
                pass_path.unlink(missing_ok=True)
            if candidate is not None:
                candidate.unlink(missing_ok=True)


def publish(state: Path, output: Path, role: str, group: int = 10001, *,
            password_key: Path | None = None, settings: bytes | None = None) -> None:
    if role not in ROLES and role not in PFX_ROLES and role not in DATA_ROLES:
        raise ValueError("pki_export_path_invalid")
    if not output.is_absolute() or any(p.is_symlink() for p in (output, *output.parents)):
        raise ValueError("pki_export_path_invalid")
    _validate(state)
    if role in PFX_ROLES:
        if (password_key is None or password_key.is_symlink() or not password_key.is_file() or
                password_key.stat().st_uid != 0 or password_key.stat().st_mode & 0o077):
            raise ValueError("pki_export_password_invalid")
        bundle, password = _pfx(state, role, _regular_bytes(password_key, 43))
        contents = {PFX_ROLES[role][2]: bundle, "password": password}
    elif role in ROLES:
        contents = {name: _regular_bytes(state / source) for name, source in ROLES[role].items()}
    else:
        contents = {}
    if settings is not None:
        if role not in {"docs-server", "app-data-protection", *DATA_ROLES} or not 0 < len(settings) <= 65536:
            raise ValueError("pki_export_settings_invalid")
        try:
            if not isinstance(json.loads(settings), dict):
                raise ValueError("pki_export_settings_invalid")
        except (json.JSONDecodeError, UnicodeDecodeError):
            raise ValueError("pki_export_settings_invalid") from None
        contents["settings.json"] = settings
    if not contents:
        raise ValueError("pki_export_settings_invalid")
    manifest = json.dumps({name: hashlib.sha256(data).hexdigest() for name, data in contents.items()},
                          sort_keys=True, separators=(",", ":")).encode("ascii")
    revision = hashlib.sha256(manifest).hexdigest()
    output.mkdir(mode=0o750, parents=True, exist_ok=True)
    if not output.is_dir() or output.stat().st_uid != 0:
        raise ValueError("pki_export_output_invalid")
    if output.stat().st_mode & 0o027 and any(output.iterdir()):
        raise ValueError("pki_export_permissions_invalid")
    os.chown(output, 0, group)
    os.chmod(output, 0o750)
    lock = output / ".export.lock"
    if lock.is_symlink():
        raise ValueError("pki_export_output_invalid")
    with _lock(lock):
        current = output / "current"
        if current.exists() and not current.is_symlink():
            raise ValueError("pki_export_current_invalid")
        releases = output / "releases"
        if releases.is_symlink():
            raise ValueError("pki_export_output_invalid")
        releases.mkdir(mode=0o750, exist_ok=True)
        os.chown(releases, 0, group)
        os.chmod(releases, 0o750)
        destination = releases / revision
        if destination.is_symlink():
            raise ValueError("pki_export_revision_invalid")
        valid_destination = False
        if destination.exists():
            if (destination.is_dir() and destination.stat().st_uid == 0 and destination.stat().st_gid == group and
                    destination.stat().st_mode & 0o777 == 0o750 and
                    {p.name for p in destination.iterdir()} == set(contents)):
                valid_destination = True
                for name, expected in contents.items():
                    path = destination / name
                    try:
                        if (_regular_bytes(path) != expected or path.stat().st_uid != 0 or path.stat().st_gid != group or
                                path.stat().st_mode & 0o777 != 0o440):
                            valid_destination = False
                            break
                    except ValueError:
                        valid_destination = False
                        break
            if not valid_destination:
                if destination.is_dir():
                    shutil.rmtree(destination)
                else:
                    destination.unlink()
                _sync_directory(releases)
        if not valid_destination:
            staging = Path(tempfile.mkdtemp(prefix=".export-staging-", dir=releases))
            try:
                os.chown(staging, 0, group)
                os.chmod(staging, 0o750)
                for name, data in contents.items():
                    path = staging / name
                    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o440)
                    with os.fdopen(fd, "wb") as stream:
                        os.fchmod(stream.fileno(), 0o440)
                        os.fchown(stream.fileno(), 0, group)
                        stream.write(data)
                        stream.flush()
                        os.fsync(stream.fileno())
                _sync_directory(staging)
                os.rename(staging, destination)
                _sync_directory(releases)
            finally:
                if staging.exists():
                    shutil.rmtree(staging)
        if not (current.is_symlink() and os.readlink(current) == f"releases/{revision}"):
            temporary = output / f".current-{os.urandom(16).hex()}"
            try:
                temporary.symlink_to(f"releases/{revision}", target_is_directory=True)
                os.replace(temporary, current)
                _sync_directory(output)
            finally:
                temporary.unlink(missing_ok=True)
        for entry in releases.iterdir():
            if entry.name == revision or entry.is_symlink():
                continue
            if entry.is_dir():
                shutil.rmtree(entry)
            else:
                entry.unlink()
        _sync_directory(releases)
