"""Obtain or renew the public edge certificate using HTTP-01."""

from __future__ import annotations

import ipaddress
import os
from pathlib import Path
import re
import stat
import subprocess
import sys

from bootstrap_public_certificate import HOST, publish
from bootstrap_state import _lock


def valid_hostname(hostname: str) -> bool:
    if not HOST.fullmatch(hostname):
        return False
    try:
        ipaddress.ip_address(hostname)
    except ValueError:
        return True
    return False


def synchronize(hostname: str, source: Path, challenge: Path, output: Path, legacy: Path,
                *, runner=subprocess.run) -> None:
    if not valid_hostname(hostname):
        raise ValueError("acme_hostname_invalid")
    if any(not path.is_absolute() or any(parent.is_symlink() for parent in (path, *path.parents))
           for path in (source, challenge, output, legacy)):
        raise ValueError("acme_path_invalid")
    # A mounted legacy directory is an explicit external certificate import.
    if legacy.is_dir():
        publish(legacy, output, hostname, imported=True)
        return
    if (not stat.S_ISCHR(legacy.stat().st_mode) or
            legacy.stat().st_rdev != Path("/dev/null").stat().st_rdev):
        raise ValueError("acme_legacy_mount_invalid")
    source.mkdir(mode=0o700, parents=True, exist_ok=True)
    if not source.is_dir() or source.stat().st_uid != 0:
        raise ValueError("acme_state_invalid")
    if source.stat().st_mode & 0o077:
        if any(source.iterdir()):
            raise ValueError("acme_state_invalid")
        source.chmod(0o700)
    if not challenge.is_dir() or challenge.stat().st_uid != 0 or challenge.stat().st_mode & 0o022:
        raise ValueError("acme_challenge_directory_invalid")
    lock = source / ".openconnect-acme.lock"
    if lock.is_symlink():
        raise ValueError("acme_state_invalid")
    with _lock(lock):
        command = ["/usr/bin/certbot", "certonly", "--webroot", "--webroot-path", str(challenge),
                   "--domain", hostname, "--cert-name", hostname, "--non-interactive", "--agree-tos",
                   "--register-unsafely-without-email", "--keep-until-expiring", "--config-dir", str(source),
                   "--work-dir", "/tmp/certbot-work", "--logs-dir", "/tmp/certbot-logs", "--quiet"]
        try:
            result = runner(command, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                            stderr=subprocess.DEVNULL, timeout=240, check=False)
        except (OSError, subprocess.TimeoutExpired):
            raise ValueError("acme_issuance_unavailable") from None
        if result.returncode:
            raise ValueError("acme_issuance_failed")
        publish(source, output, hostname)


if __name__ == "__main__":
    try:
        synchronize(os.environ.get("OC_BETA_PUBLIC_HOST", ""), Path("/etc/letsencrypt"),
                    Path("/var/acme"), Path("/edge-tls"), Path("/legacy"))
        print("acme_certificate_ready")
    except Exception as exc:
        code = str(exc)
        if not re.fullmatch(r"(?:acme|public_certificate)_[a-z_]{1,80}", code):
            code = "acme_certificate_unavailable"
        raise SystemExit(code) from None
