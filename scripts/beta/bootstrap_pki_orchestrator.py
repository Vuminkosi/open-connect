"""Initialize internal PKI and publish per-service credentials."""

from pathlib import Path
import os
import re

import bootstrap_deployment_bindings
import bootstrap_pki
import bootstrap_pki_exports
import bootstrap_state


def initialize(state_root: Path, pki_root: Path, exports_root: Path,
               overrides: dict[str, str] | None = None) -> None:
    if (not exports_root.is_absolute() or not exports_root.is_dir() or
            any(p.is_symlink() for p in (exports_root, *exports_root.parents))):
        raise ValueError("pki_orchestration_path_invalid")
    roles = (*bootstrap_pki_exports.ROLES, *bootstrap_pki_exports.PFX_ROLES)
    for role in roles:
        output = exports_root / role
        if not output.is_dir() or output.is_symlink():
            raise ValueError("pki_orchestration_volume_missing")
    bootstrap_state.initialize(state_root)
    bootstrap_deployment_bindings.initialize(state_root, overrides)
    bootstrap_pki.initialize(pki_root)
    password = state_root / "state" / "secrets" / "certificate-password"
    state = pki_root / "state"
    for role in roles:
        output = exports_root / role
        bootstrap_pki_exports.publish(state, output, role, password_key=password)


if __name__ == "__main__":
    try:
        variables = {"inference": "CLOUD_INFERENCE_DEPLOYMENT_ID", "liveui": "CLOUD_LIVEUI_DEPLOYMENT_ID",
                     "voice": "CLOUD_VOICE_DEPLOYMENT_ID"}
        overrides = {name: value for name, variable in variables.items()
                     if (value := os.environ.get(variable))}
        initialize(Path("/bootstrap-state"), Path("/bootstrap-pki"), Path("/exports"), overrides)
        print("pki_exports_ready")
    except Exception as exc:
        code = str(exc)
        if not re.fullmatch(r"(?:bootstrap|deployment_binding|pki)_[a-z_]{1,80}", code):
            code = "pki_orchestration_unavailable"
        raise SystemExit(code) from None
