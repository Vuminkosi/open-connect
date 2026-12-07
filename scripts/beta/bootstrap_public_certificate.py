"""Validate and atomically publish the edge TLS certificate.

Two certificate sources are supported:

* ACME (default): ``certbot`` writes ``live/<host>/fullchain.pem`` and
  ``privkey.pem``; the leaf is validated against the system trust store.
* Import (``imported=True``): an operator directory supplies ``server.crt`` and
  ``server.key``. When that same directory also contains ``ca.crt``, the file
  replaces the system trust store as the validation anchor for this import
  only. ACME issuance never consults the import directory and always uses the
  system store.

A leaf that is not issued by a publicly trusted CA is only appropriate behind
a TLS-terminating proxy or tunnel, or for clients that already trust that CA.
"""

from __future__ import annotations

import hashlib
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile

from bootstrap_state import _lock, _sync_directory

HOST = re.compile(r"(?=.{1,253}$)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?")
REVISION = re.compile(r"[0-9a-f]{64}")
SYSTEM_TRUST_STORE = Path("/etc/ssl/certs/ca-certificates.crt")


def _run(*arguments: str) -> bytes:
    result = subprocess.run(["openssl", *arguments], stdin=subprocess.DEVNULL,
                            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=15, check=False)
    if result.returncode:
        raise ValueError("public_certificate_validation_failed")
    return result.stdout


def _read_bounded(path: Path, root: Path, maximum: int) -> bytes:
    resolved = path.resolve(strict=True)
    if not resolved.is_relative_to(root.resolve(strict=True)) or not resolved.is_file():
        raise ValueError("public_certificate_source_invalid")
    with resolved.open("rb") as reader:
        data = reader.read(maximum + 1)
    if not data or len(data) > maximum:
        raise ValueError("public_certificate_source_invalid")
    return data


def publish(source: Path, output: Path, hostname: str, *, ca_bundle: Path | None = None,
            group: int = 101, imported: bool = False) -> None:
    if not HOST.fullmatch(hostname) or not source.is_absolute() or not output.is_absolute():
        raise ValueError("public_certificate_configuration_invalid")
    if any(path.is_symlink() for path in (source, *source.parents, output, *output.parents)):
        raise ValueError("public_certificate_configuration_invalid")
    cert_path = source / "server.crt" if imported else source / "live" / hostname / "fullchain.pem"
    key_path = source / "server.key" if imported else source / "live" / hostname / "privkey.pem"
    certificate = _read_bounded(cert_path, source, 131072)
    private_key = _read_bounded(key_path, source, 32768)
    # An explicit ca_bundle always wins, even when it names the system store.
    # Otherwise an import may carry its own trust anchor: ca.crt is optional, but
    # its presence replaces the system trust store for that import only. ACME
    # issuance never reads the import directory and keeps the system store.
    if ca_bundle is None:
        ca_bundle = SYSTEM_TRUST_STORE
        if imported:
            candidate = source / "ca.crt"
            if candidate.is_symlink():
                raise ValueError("public_certificate_source_invalid")
            if candidate.is_file():
                _read_bounded(candidate, source, 131072)
                ca_bundle = candidate.resolve(strict=True)
    output.mkdir(mode=0o750, parents=True, exist_ok=True)
    if not output.is_dir() or output.stat().st_uid != 0:
        raise ValueError("public_certificate_output_invalid")
    if output.stat().st_mode & 0o027 and any(output.iterdir()):
        raise ValueError("public_certificate_output_invalid")
    os.chown(output, 0, group)
    os.chmod(output, 0o750)
    lock = output / ".public-certificate.lock"
    if lock.is_symlink():
        raise ValueError("public_certificate_output_invalid")
    with _lock(lock):
        releases = output / "releases"
        if releases.is_symlink():
            raise ValueError("public_certificate_output_invalid")
        releases.mkdir(mode=0o750, exist_ok=True)
        if not releases.is_dir() or releases.stat().st_uid != 0 or releases.stat().st_mode & 0o027:
            raise ValueError("public_certificate_output_invalid")
        os.chown(releases, 0, group)
        current = output / "current"
        if current.exists() and not current.is_symlink():
            raise ValueError("public_certificate_output_invalid")
        if current.is_symlink():
            link = os.readlink(current)
            if not re.fullmatch(r"releases/[0-9a-f]{64}", link):
                raise ValueError("public_certificate_output_invalid")
            previous = output / link
            if previous.is_symlink() or not previous.is_dir():
                raise ValueError("public_certificate_output_invalid")
        staging = Path(tempfile.mkdtemp(prefix=".public-staging-", dir=releases))
        try:
            staging.chmod(0o750)
            os.chown(staging, 0, group)
            cert_path, key_path = staging / "server.crt", staging / "server.key"
            for path, data, mode in ((cert_path, certificate, 0o444), (key_path, private_key, 0o440)):
                with path.open("xb") as writer:
                    os.fchmod(writer.fileno(), mode)
                    os.fchown(writer.fileno(), 0, group)
                    writer.write(data)
                    writer.flush()
                    os.fsync(writer.fileno())
            _run("x509", "-in", str(cert_path), "-noout", "-checkend", "86400")
            _run("verify", "-purpose", "sslserver", "-verify_hostname", hostname,
                 "-CAfile", str(ca_bundle), "-untrusted", str(cert_path), str(cert_path))
            if _run("x509", "-in", str(cert_path), "-pubkey", "-noout") != _run("pkey", "-in", str(key_path), "-pubout"):
                raise ValueError("public_certificate_key_mismatch")
            revision = hashlib.sha256(certificate).hexdigest()
            destination = releases / revision
            _sync_directory(staging)
            if destination.is_symlink():
                raise ValueError("public_certificate_output_invalid")
            if destination.exists():
                cached_cert, cached_key = destination / "server.crt", destination / "server.key"
                if (not destination.is_dir() or destination.stat().st_uid != 0 or destination.stat().st_gid != group or
                        destination.stat().st_mode & 0o777 != 0o750 or cached_cert.is_symlink() or cached_key.is_symlink() or
                        not cached_cert.is_file() or not cached_key.is_file() or
                        cached_cert.stat().st_uid != 0 or cached_cert.stat().st_gid != group or
                        cached_key.stat().st_uid != 0 or cached_key.stat().st_gid != group or
                        cached_cert.stat().st_mode & 0o777 != 0o444 or cached_key.stat().st_mode & 0o777 != 0o440 or
                        cached_cert.stat().st_size != len(certificate) or cached_key.stat().st_size != len(private_key) or
                        cached_cert.read_bytes() != certificate or cached_key.read_bytes() != private_key):
                    raise ValueError("public_certificate_output_invalid")
            else:
                os.rename(staging, destination)
                _sync_directory(releases)
            if current.is_symlink() and os.readlink(current) == f"releases/{revision}":
                return
            temporary_link = output / f".current-{os.urandom(16).hex()}"
            try:
                temporary_link.symlink_to(f"releases/{revision}", target_is_directory=True)
                os.replace(temporary_link, current)
                _sync_directory(output)
            finally:
                temporary_link.unlink(missing_ok=True)
        finally:
            if staging.exists():
                shutil.rmtree(staging)


if __name__ == "__main__":
    try:
        publish(Path("/etc/letsencrypt"), Path("/edge-tls"), os.environ.get("OC_BETA_PUBLIC_HOST", ""))
        print("public_certificate_ready")
    except Exception as exc:
        code = str(exc)
        if not re.fullmatch(r"public_certificate_[a-z_]{1,80}", code):
            code = "public_certificate_unavailable"
        raise SystemExit(code) from None
