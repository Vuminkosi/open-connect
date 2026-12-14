"""Runtime configuration, sourced only from environment variables."""

from dataclasses import dataclass
import os
from pathlib import Path

from openconnect_classification.engine_mode import (
    fake_requested,
    is_production,
    parse_device,
    parse_offline,
    parse_provisioning,
    resolve_cache_dir,
    resolve_environment,
    validate_startup,
)


def _as_bool(value: str | None) -> bool:
    return value is not None and value.strip().lower() in {"1", "true", "yes", "on"}


@dataclass(frozen=True)
class Settings:
    """Worker configuration; auth must be configured before serving requests."""

    worker_token: str | None
    model_dir: Path
    fake_engine: bool
    is_production: bool
    model_device: str
    label_set_version: str | None
    max_text_chars: int
    license_accepted: bool
    provisioning: str = "first-start-if-missing"
    environment: str = "Production"
    model_offline: bool = False

    @classmethod
    def from_environment(cls) -> "Settings":
        token = os.environ.get("OPENCONNECT_WORKER_TOKEN")
        model_dir = Path(
            resolve_cache_dir(os.environ.get("OC_MODEL_CACHE_DIR"), os.environ.get("MODEL_DIR"))
        )
        fake = fake_requested()
        validate_startup(fake=fake)
        raw_label_set = os.environ.get("LABEL_SET_VERSION")
        label_set = raw_label_set.strip() if raw_label_set and raw_label_set.strip() else None
        try:
            max_chars = int(os.environ.get("MAX_TEXT_CHARS", "20000"))
        except ValueError:
            max_chars = 20000
        accepted = _as_bool(os.environ.get("LICENSE_ACCEPTED"))
        return cls(
            worker_token=token if token else None,
            model_dir=model_dir,
            fake_engine=fake,
            is_production=is_production(),
            model_device=parse_device(os.environ.get("OC_MODEL_DEVICE")),
            label_set_version=label_set,
            max_text_chars=max(1, max_chars),
            license_accepted=accepted,
            provisioning=parse_provisioning(os.environ.get("OC_MODEL_PROVISIONING")),
            environment=resolve_environment(),
            model_offline=parse_offline(os.environ.get("OC_MODEL_OFFLINE")),
        )
