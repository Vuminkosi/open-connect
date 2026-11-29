"""Initialize internal PKI and publish per-service credentials."""

from pathlib import Path
import hashlib
import json
import os
import re

import bootstrap_deployment_bindings
import bootstrap_pki
import bootstrap_pki_exports
import bootstrap_state


EXISTING_PIN_VARIABLES = {
    "gateway-authority-client": ("CLOUD_GATEWAY_TRUST_CERT_SHA256", "REQUIRED_GATEWAY_CERT_SHA256"),
    "inference-authority-client": ("CLOUD_INFERENCE_WORKER_CERT_SHA256", "REQUIRED_INFERENCE_CERT_SHA256"),
    "liveui-authority-client": ("CLOUD_LIVEUI_WORKER_CERT_SHA256", "REQUIRED_LIVEUI_CERT_SHA256"),
    "voice-authority-client": ("CLOUD_VOICE_WORKER_CERT_SHA256", "REQUIRED_VOICE_CERT_SHA256"),
    "privacy-authority-client": ("CLOUD_HOST_PRIVACY_CERT_SHA256", "REQUIRED_HOST_PRIVACY_CERT_SHA256"),
}


def _fingerprint(pki_state: Path, identity: str) -> str:
    certificate = pki_state / "identities" / identity / "tls.crt"
    der = bootstrap_pki._openssl("x509", "-in", str(certificate), "-outform", "DER")
    return hashlib.sha256(der).hexdigest()


def _settings(state: Path, deployment_ids: dict[str, str], secret: bytes) -> dict[str, bytes]:
    docs = {
        "Kestrel": {"Certificates": {"Default": {
            "Path": "/run/openconnect-pki-docs/current/server.pfx",
            "Password": bootstrap_pki_exports.pfx_password("docs-server", secret).decode("ascii"),
        }}},
        "OpenConnect": {"Cloud": {
            "GatewayTrust": {"Enabled": True, "ClientCertificateSha256": [_fingerprint(state, "gateway-authority-client")]},
            "WorkerTrust": {"Enabled": True, "Certificates": [
                {"DeploymentId": deployment_ids[name],
                 "ClientCertificateSha256": _fingerprint(state, name + "-authority-client")}
                for name in ("inference", "liveui", "voice")
            ]},
            "HostPrivacyTrust": {"Enabled": True, "ClientCertificateSha256": [_fingerprint(state, "privacy-authority-client")]},
        }},
    }
    app = {"OpenConnect": {
        "CloudPrivacy": {
            "CertificatePath": "/run/openconnect-pki-privacy/current/client.pfx",
            "CertificatePassword": bootstrap_pki_exports.pfx_password("host-privacy", secret).decode("ascii"),
        },
        "Assistant": {
            "DataProtectionCertificatePath": "/run/openconnect-pki-app/current/certificate.pfx",
            "DataProtectionCertificatePasswordFile": "/run/openconnect-pki-app/current/password",
        },
    }}
    bindings = {"CLOUD_INFERENCE_DEPLOYMENT_ID": deployment_ids["inference"],
                "CLOUD_LIVEUI_DEPLOYMENT_ID": deployment_ids["liveui"],
                "CLOUD_VOICE_DEPLOYMENT_ID": deployment_ids["voice"]}
    return {"docs-server": json.dumps(docs, sort_keys=True, separators=(",", ":")).encode("ascii"),
            "app-data-protection": json.dumps(app, sort_keys=True, separators=(",", ":")).encode("ascii"),
            "deployment-bindings": json.dumps(bindings, sort_keys=True, separators=(",", ":")).encode("ascii")}


def initialize(state_root: Path, pki_root: Path, exports_root: Path,
               overrides: dict[str, str] | None = None,
               existing_pins: dict[str, str] | None = None) -> None:
    if (not exports_root.is_absolute() or not exports_root.is_dir() or
            any(p.is_symlink() for p in (exports_root, *exports_root.parents))):
        raise ValueError("pki_orchestration_path_invalid")
    roles = (*bootstrap_pki_exports.ROLES, *bootstrap_pki_exports.PFX_ROLES, *bootstrap_pki_exports.DATA_ROLES)
    for role in roles:
        output = exports_root / role
        if not output.is_dir() or output.is_symlink():
            raise ValueError("pki_orchestration_volume_missing")
    pins = existing_pins or {}
    if not set(pins) <= set(EXISTING_PIN_VARIABLES):
        raise ValueError("pki_existing_pin_invalid")
    for value in pins.values():
        if not re.fullmatch(r"[0-9a-fA-F]{64}", value) or not int(value, 16):
            raise ValueError("pki_existing_pin_invalid")
    if pins and not (pki_root / "state").is_dir():
        raise ValueError("pki_existing_trust_import_required")
    bootstrap_state.initialize(state_root)
    bootstrap_pki.initialize(pki_root)
    state = pki_root / "state"
    if any(_fingerprint(state, name) != value.lower() for name, value in pins.items()):
        raise ValueError("pki_existing_pin_conflict")
    deployments = bootstrap_deployment_bindings.initialize(state_root, overrides)
    password = state_root / "state" / "secrets" / "certificate-password"
    configurations = _settings(state, deployments, password.read_bytes())
    for role in roles:
        output = exports_root / role
        bootstrap_pki_exports.publish(state, output, role, password_key=password, settings=configurations.get(role))


if __name__ == "__main__":
    try:
        variables = {"inference": "CLOUD_INFERENCE_DEPLOYMENT_ID", "liveui": "CLOUD_LIVEUI_DEPLOYMENT_ID",
                     "voice": "CLOUD_VOICE_DEPLOYMENT_ID"}
        overrides = {name: value for name, variable in variables.items()
                     if (value := os.environ.get(variable))}
        pins = {identity: value for identity, (variable, placeholder) in EXISTING_PIN_VARIABLES.items()
                if (value := os.environ.get(variable)) and value != placeholder}
        initialize(Path("/bootstrap-state"), Path("/bootstrap-pki"), Path("/exports"), overrides, pins)
        print("pki_exports_ready")
    except Exception as exc:
        code = str(exc)
        if not re.fullmatch(r"(?:bootstrap|deployment_binding|pki)_[a-z_]{1,80}", code):
            code = "pki_orchestration_unavailable"
        raise SystemExit(code) from None
