"""Optional shared push-relay registry binding company credentials and opaque handles.

In relay mode (ADR-IMSG-003), company gateways NEVER submit raw FCM destination
tokens. They authenticate with out-of-band provisioned tenant credentials and
reference an opaque ``registrationHandle`` bound to ``(tenantId, applicationId)``.
"""

from __future__ import annotations

import json
import os
import threading
from dataclasses import asdict, dataclass
from pathlib import Path


@dataclass(frozen=True)
class RelayTenantCredential:
    """Out-of-band provisioned credential for a company gateway using the shared push relay."""

    tenant_id: str
    application_id: str
    bearer_token: str
    signing_keys: dict[str, bytes]


@dataclass(frozen=True)
class RelayRegistration:
    """Opaque handle binding an installation's push token to (tenant_id, application_id)."""

    registration_handle: str
    tenant_id: str
    application_id: str
    provider: str
    target_token: str


class PushRelayRegistry:
    """Thread-safe registry for authorized relay tenants and opaque push registrations.

    When ``storage_path`` is provided, registrations are durably persisted across restarts
    using atomic file replacement.
    """

    def __init__(self, *, storage_path: Path | None = None) -> None:
        self._lock = threading.Lock()
        self._storage_path = storage_path
        self._tenants: dict[tuple[str, str], RelayTenantCredential] = {}
        self._registrations: dict[str, RelayRegistration] = {}
        if self._storage_path is not None:
            self._load_persisted()

    def _load_persisted(self) -> None:
        if self._storage_path is None or not self._storage_path.is_file():
            return
        try:
            raw = json.loads(self._storage_path.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            return
        if not isinstance(raw, list):
            return
        for item in raw:
            if not isinstance(item, dict):
                continue
            try:
                reg = RelayRegistration(
                    registration_handle=str(item["registration_handle"]),
                    tenant_id=str(item["tenant_id"]),
                    application_id=str(item["application_id"]),
                    provider=str(item["provider"]),
                    target_token=str(item["target_token"]),
                )
            except KeyError:
                continue
            self._registrations[reg.registration_handle] = reg

    def _persist_locked(self) -> None:
        if self._storage_path is None:
            return
        self._storage_path.parent.mkdir(parents=True, exist_ok=True)
        payload = json.dumps(
            [asdict(reg) for reg in self._registrations.values()],
            separators=(",", ":"),
        )
        tmp_path = self._storage_path.with_suffix(self._storage_path.suffix + ".tmp")
        tmp_path.write_text(payload, encoding="utf-8")
        os.replace(tmp_path, self._storage_path)

    def register_tenant(self, credential: RelayTenantCredential) -> None:
        with self._lock:
            self._tenants[(credential.tenant_id, credential.application_id)] = credential

    def get_tenant(self, tenant_id: str, application_id: str) -> RelayTenantCredential | None:
        with self._lock:
            return self._tenants.get((tenant_id, application_id))

    def bind_registration(self, registration: RelayRegistration) -> None:
        with self._lock:
            self._registrations[registration.registration_handle] = registration
            self._persist_locked()

    def revoke_registration(self, registration_handle: str) -> None:
        with self._lock:
            removed = self._registrations.pop(registration_handle, None)
            if removed is not None:
                self._persist_locked()

    def resolve_for_tenant(
        self,
        *,
        tenant_id: str,
        application_id: str,
        registration_handle: str,
    ) -> RelayRegistration | None:
        """Resolve an opaque registration handle ONLY if bound to the exact (tenant, app)."""
        with self._lock:
            reg = self._registrations.get(registration_handle)
            if reg is None:
                return None
            if reg.tenant_id != tenant_id or reg.application_id != application_id:
                return None
            return reg
