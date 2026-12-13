"""Create and validate persistent internal PKI without exposing CA keys to services."""

from __future__ import annotations

import os
from pathlib import Path
import re
import secrets
import shutil
import subprocess
import tempfile

from bootstrap_state import _ensure_marker, _lock, _sync_directory


AUTHORITIES = ("authority-server", "worker-server", "authority-client", "inference-client",
               "liveui-client", "worker-tls-client")
IDENTITIES = {
    "authority-server": ("authority-server", "server", ("documentation-site",)),
    "inference-server": ("worker-server", "server", ("worker-inference",)),
    "liveui-server": ("worker-server", "server", ("worker-liveui",)),
    "worker-tls-server": ("worker-server", "server", ("worker-tls",)),
    "gateway-authority-client": ("authority-client", "client", ()),
    "inference-authority-client": ("authority-client", "client", ()),
    "liveui-authority-client": ("authority-client", "client", ()),
    "voice-authority-client": ("authority-client", "client", ()),
    "privacy-authority-client": ("authority-client", "client", ()),
    "gateway-inference-client": ("inference-client", "client", ()),
    "gateway-liveui-client": ("liveui-client", "client", ()),
    "gateway-worker-tls-client": ("worker-tls-client", "client", ()),
    "docs-worker-client": ("worker-tls-client", "client", ()),
    "app-worker-client": ("worker-tls-client", "client", ()),
    "health-inference-client": ("inference-client", "client", ()),
    "health-liveui-client": ("liveui-client", "client", ()),
}


def _openssl(*args: str) -> bytes:
    result = subprocess.run(["openssl", *args], stdin=subprocess.DEVNULL,
                            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, check=False)
    if result.returncode:
        raise ValueError("pki_openssl_failed")
    return result.stdout


def _regular(path: Path, private: bool = False) -> None:
    if any(part.is_symlink() for part in (path, *path.parents)) or not path.is_file() or not 0 < path.stat().st_size <= 32768:
        raise ValueError("pki_artifact_invalid")
    if private and os.name != "nt" and path.stat().st_mode & 0o077:
        raise ValueError("pki_permissions_invalid")


def _require_unexpired(cert: Path) -> None:
    try:
        _openssl("x509", "-in", str(cert), "-noout", "-checkend", "2592000")
    except ValueError:
        raise ValueError("pki_certificate_renewal_required") from None


def _validate(root: Path) -> None:
    if root.is_symlink() or not root.is_dir():
        raise ValueError("pki_state_invalid")
    public_keys: set[bytes] = set()
    for name in AUTHORITIES:
        authority = root / "authorities" / name
        cert, key = authority / "ca.crt", authority / "ca.key"
        _regular(cert)
        _regular(key, private=True)
        public_key = _openssl("x509", "-in", str(cert), "-pubkey", "-noout")
        if public_key != _openssl("pkey", "-in", str(key), "-pubout"):
            raise ValueError("pki_authority_key_mismatch")
        if public_key in public_keys:
            raise ValueError("pki_key_reused")
        public_keys.add(public_key)
        subject = _openssl("x509", "-in", str(cert), "-noout", "-subject", "-nameopt", "RFC2253")
        if subject.strip() != f"subject=CN=OpenConnect {name} CA".encode("ascii"):
            raise ValueError("pki_authority_name_invalid")
        _require_unexpired(cert)
    for name, (issuer, purpose, dns_names) in IDENTITIES.items():
        identity = root / "identities" / name
        cert, key = identity / "tls.crt", identity / "tls.key"
        _regular(cert)
        _regular(key, private=True)
        public_key = _openssl("x509", "-in", str(cert), "-pubkey", "-noout")
        if public_key != _openssl("pkey", "-in", str(key), "-pubout"):
            raise ValueError("pki_identity_key_mismatch")
        if public_key in public_keys:
            raise ValueError("pki_key_reused")
        public_keys.add(public_key)
        subject = _openssl("x509", "-in", str(cert), "-noout", "-subject", "-nameopt", "RFC2253")
        if subject.strip() != f"subject=CN={name}".encode("ascii"):
            raise ValueError("pki_identity_name_invalid")
        _require_unexpired(cert)
        ca = root / "authorities" / issuer / "ca.crt"
        _openssl("verify", "-CAfile", str(ca), "-purpose", "sslserver" if purpose == "server" else "sslclient", str(cert))
        for hostname in dns_names:
            result = _openssl("x509", "-in", str(cert), "-noout", "-checkhost", hostname)
            if b"does match certificate" not in result:
                raise ValueError("pki_identity_name_invalid")
    protection = root / "identities" / "data-protection"
    cert, key = protection / "tls.crt", protection / "tls.key"
    _regular(cert)
    _regular(key, private=True)
    public_key = _openssl("x509", "-in", str(cert), "-pubkey", "-noout")
    if public_key != _openssl("pkey", "-in", str(key), "-pubout") or public_key in public_keys:
        raise ValueError("pki_identity_key_mismatch")
    subject = _openssl("x509", "-in", str(cert), "-noout", "-subject", "-nameopt", "RFC2253")
    if subject.strip() != b"subject=CN=data-protection":
        raise ValueError("pki_identity_name_invalid")
    if b"Public-Key: (3072 bit" not in _openssl("pkey", "-in", str(key), "-pubout", "-text_pub", "-noout"):
        raise ValueError("pki_identity_key_invalid")
    if b"Key Encipherment" not in _openssl("x509", "-in", str(cert), "-noout", "-ext", "keyUsage"):
        raise ValueError("pki_identity_key_invalid")
    _require_unexpired(cert)
    _openssl("verify", "-CAfile", str(cert), str(cert))


def initialize(root: Path) -> None:
    if not root.is_absolute() or any(path.is_symlink() for path in (root, *root.parents)):
        raise ValueError("pki_root_invalid")
    root.mkdir(mode=0o700, parents=True, exist_ok=True)
    if not root.is_dir():
        raise ValueError("pki_root_invalid")
    if os.name != "nt" and root.stat().st_mode & 0o077:
        if root.stat().st_uid != os.geteuid() or any(root.iterdir()):
            raise ValueError("pki_permissions_invalid")
        root.chmod(0o700)
    lock = root / ".pki.lock"
    if lock.is_symlink():
        raise ValueError("pki_root_invalid")
    with _lock(lock):
        state, marker = root / "state", root / ".initialized"
        if state.exists() or state.is_symlink():
            _validate(state)
            _ensure_marker(root)
            return
        if marker.exists() or marker.is_symlink():
            raise ValueError("pki_state_missing")
        staging = Path(tempfile.mkdtemp(prefix=".pki-staging-", dir=root))
        try:
            (staging / "authorities").mkdir(mode=0o700)
            (staging / "identities").mkdir(mode=0o700)
            for name in AUTHORITIES:
                authority = staging / "authorities" / name
                authority.mkdir(mode=0o700)
                key, cert = authority / "ca.key", authority / "ca.crt"
                _openssl("genpkey", "-algorithm", "EC", "-pkeyopt", "ec_paramgen_curve:P-256", "-out", str(key))
                key.chmod(0o600)
                _openssl("req", "-new", "-x509", "-key", str(key), "-out", str(cert), "-days", "3650",
                         "-sha256", "-subj", f"/CN=OpenConnect {name} CA", "-addext", "basicConstraints=critical,CA:TRUE,pathlen:0",
                         "-addext", "keyUsage=critical,keyCertSign,cRLSign")
            for name, (issuer, purpose, dns_names) in IDENTITIES.items():
                identity = staging / "identities" / name
                identity.mkdir(mode=0o700)
                key, cert, request, extensions = (identity / "tls.key", identity / "tls.crt",
                                                   identity / "request.csr", identity / "extensions.cnf")
                _openssl("genpkey", "-algorithm", "EC", "-pkeyopt", "ec_paramgen_curve:P-256", "-out", str(key))
                key.chmod(0o600)
                _openssl("req", "-new", "-key", str(key), "-out", str(request), "-subj", f"/CN={name}")
                extension_text = "basicConstraints=critical,CA:FALSE\nkeyUsage=critical,digitalSignature\n"
                extension_text += "extendedKeyUsage=" + ("serverAuth" if purpose == "server" else "clientAuth") + "\n"
                if dns_names:
                    extension_text += "subjectAltName=" + ",".join("DNS:" + dns for dns in dns_names) + "\n"
                extensions.write_text(extension_text, encoding="ascii")
                authority = staging / "authorities" / issuer
                _openssl("x509", "-req", "-in", str(request), "-CA", str(authority / "ca.crt"),
                         "-CAkey", str(authority / "ca.key"), "-set_serial", str(secrets.randbits(128) | 1),
                         "-out", str(cert), "-days", "365", "-sha256", "-extfile", str(extensions))
                request.unlink()
                extensions.unlink()
            protection = staging / "identities" / "data-protection"
            protection.mkdir(mode=0o700)
            key, cert = protection / "tls.key", protection / "tls.crt"
            _openssl("genpkey", "-algorithm", "RSA", "-pkeyopt", "rsa_keygen_bits:3072", "-out", str(key))
            key.chmod(0o600)
            _openssl("req", "-new", "-x509", "-key", str(key), "-out", str(cert), "-days", "3650",
                     "-sha256", "-subj", "/CN=data-protection", "-addext", "basicConstraints=critical,CA:FALSE",
                     "-addext", "keyUsage=critical,digitalSignature,keyEncipherment")
            _validate(staging)
            for path in staging.rglob("*"):
                if path.is_file():
                    with path.open("rb") as stream:
                        os.fsync(stream.fileno())
            for path in sorted((item for item in staging.rglob("*") if item.is_dir()), key=lambda p: len(p.parts), reverse=True):
                _sync_directory(path)
            _sync_directory(staging)
            os.rename(staging, state)
            _sync_directory(root)
            _ensure_marker(root)
        finally:
            if staging.exists():
                shutil.rmtree(staging)


if __name__ == "__main__":
    try:
        initialize(Path(os.environ.get("OPENCONNECT_BOOTSTRAP_PKI_DIR", "/bootstrap-pki")))
        print("pki_ready")
    except Exception as exc:
        code = str(exc)
        if not re.fullmatch(r"pki_[a-z_]{1,80}", code):
            code = "pki_unavailable"
        raise SystemExit(code) from None
