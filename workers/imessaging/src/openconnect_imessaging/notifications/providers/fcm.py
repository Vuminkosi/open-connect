"""Firebase Cloud Messaging (FCM) HTTP v1 opaque wake-up provider.

Uses only FCM HTTP v1 (never legacy server keys) and strictly allowlisted
``PushWakeupPayload`` fields. No plaintext content, identities, URLs, or tokens
may appear in the outbound notification payload.

Supports Google service-account OAuth2 JWT assertion exchange with cached
token refresh (RS256 PKCS#1 v1.5 over PKCS#8 / PKCS#1 PEM RSA keys) as well
as an injectable ``access_token_provider`` for tests.
"""

from __future__ import annotations

import base64
import hashlib
import json
import threading
import time
from collections.abc import Callable
from dataclasses import dataclass
from pathlib import Path

import httpx

from openconnect_imessaging.contracts.models import PushWakeupPayload
from openconnect_imessaging.notifications.providers.base import (
    PushDeliveryResult,
    PushProvider,
    PushProviderStatus,
)

FCM_V1_ENDPOINT_TEMPLATE = "https://fcm.googleapis.com/v1/projects/{project_id}/messages:send"
DEFAULT_GOOGLE_TOKEN_URI = "https://oauth2.googleapis.com/token"
FCM_OAUTH_SCOPE = "https://www.googleapis.com/auth/firebase.messaging"
_JWT_GRANT_TYPE = "urn:ietf:params:oauth:grant-type:jwt-bearer"
_REFRESH_SKEW_SECONDS = 60.0

# ASN.1 DigestInfo prefix for SHA-256 per RFC 8017 Section 9.2
_SHA256_DIGEST_INFO_PREFIX = bytes.fromhex("3031300d060960864801650304020105000420")


@dataclass(frozen=True)
class _ServiceAccountCredentials:
    project_id: str
    client_email: str
    token_uri: str
    modulus_n: int
    private_exponent_d: int
    key_byte_length: int


def _b64url(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode("ascii")


def _read_der_length(data: bytes, offset: int) -> tuple[int, int]:
    if offset >= len(data):
        raise ValueError("Truncated DER length")
    first = data[offset]
    offset += 1
    if first < 0x80:
        return first, offset
    num_bytes = first & 0x7F
    if num_bytes == 0 or offset + num_bytes > len(data):
        raise ValueError("Invalid DER length")
    length = int.from_bytes(data[offset : offset + num_bytes], "big")
    return length, offset + num_bytes


def _read_der_tlv(data: bytes, offset: int, expected_tag: int | None = None) -> tuple[int, bytes, int]:
    if offset >= len(data):
        raise ValueError("Truncated DER TLV")
    tag = data[offset]
    if expected_tag is not None and tag != expected_tag:
        raise ValueError(f"Unexpected DER tag 0x{tag:02x}, expected 0x{expected_tag:02x}")
    length, body_start = _read_der_length(data, offset + 1)
    body_end = body_start + length
    if body_end > len(data):
        raise ValueError("DER value extends past buffer")
    return tag, data[body_start:body_end], body_end


def _parse_rsa_private_key_pem(pem_text: str) -> tuple[int, int, int]:
    """Parse a PKCS#8 (PRIVATE KEY) or PKCS#1 (RSA PRIVATE KEY) PEM key into (n, d, byte_len)."""
    lines = [
        line.strip()
        for line in pem_text.strip().splitlines()
        if line.strip() and not line.strip().startswith("-----")
    ]
    if not lines:
        raise ValueError("Empty PEM key")
    der = base64.b64decode("".join(lines), validate=True)

    # Outer SEQUENCE
    _, seq_body, _ = _read_der_tlv(der, 0, expected_tag=0x30)
    # First element: INTEGER version
    _, _ver, pos = _read_der_tlv(seq_body, 0, expected_tag=0x02)

    # Detect PKCS#8 (version, AlgorithmIdentifier SEQUENCE, privateKey OCTET STRING)
    # vs PKCS#1 (version, n INTEGER, e INTEGER, d INTEGER, ...)
    next_tag = seq_body[pos]
    if next_tag == 0x30:
        # PKCS#8 PrivateKeyInfo
        _, _alg_id, pos = _read_der_tlv(seq_body, pos, expected_tag=0x30)
        _, inner_pkcs1, _ = _read_der_tlv(seq_body, pos, expected_tag=0x04)
        _, pkcs1_body, _ = _read_der_tlv(inner_pkcs1, 0, expected_tag=0x30)
        _, _inner_ver, pos = _read_der_tlv(pkcs1_body, 0, expected_tag=0x02)
        rsa_body = pkcs1_body
    elif next_tag == 0x02:
        rsa_body = seq_body
    else:
        raise ValueError("Unsupported RSA private key DER structure")

    _, n_bytes, pos = _read_der_tlv(rsa_body, pos, expected_tag=0x02)
    _, _e_bytes, pos = _read_der_tlv(rsa_body, pos, expected_tag=0x02)
    _, d_bytes, _ = _read_der_tlv(rsa_body, pos, expected_tag=0x02)

    n = int.from_bytes(n_bytes, "big")
    d = int.from_bytes(d_bytes, "big")
    if n <= 0 or d <= 0:
        raise ValueError("Invalid RSA key parameters")
    key_byte_len = (n.bit_length() + 7) // 8
    if key_byte_len < 64:
        raise ValueError("RSA key size is too small")
    return n, d, key_byte_len


def _sign_rs256_pkcs1v15(message: bytes, n: int, d: int, key_byte_len: int) -> bytes:
    """Sign message using RSASSA-PKCS1-v1_5 with SHA-256 (RFC 8017 Section 8.2)."""
    digest = hashlib.sha256(message).digest()
    t = _SHA256_DIGEST_INFO_PREFIX + digest
    ps_len = key_byte_len - len(t) - 3
    if ps_len < 8:
        raise ValueError("RSA modulus too short for SHA-256 PKCS#1 v1.5 signature")
    em = b"\x00\x01" + (b"\xff" * ps_len) + b"\x00" + t
    m = int.from_bytes(em, "big")
    s = pow(m, d, n)
    return s.to_bytes(key_byte_len, "big")


def build_fcm_v1_body(target_token: str, payload: PushWakeupPayload) -> dict[str, object]:
    """Serialize a strict opaque wake-up payload into an FCM HTTP v1 message body."""
    data: dict[str, str] = {
        "schemaVersion": str(payload.schemaVersion),
        "notificationId": payload.notificationId,
        "profileHandle": payload.profileHandle,
        "eventClass": payload.eventClass,
    }
    android: dict[str, object] = {
        "ttl": f"{payload.ttlSeconds}s",
        "priority": "HIGH" if payload.eventClass == "call" else "NORMAL",
    }
    if payload.collapseKey:
        android["collapse_key"] = payload.collapseKey

    return {
        "message": {
            "token": target_token,
            "notification": {
                "title": payload.displayTitle,
                "body": payload.displayBody,
            },
            "data": data,
            "android": android,
        }
    }


def _load_service_account(path: Path | None) -> _ServiceAccountCredentials | None:
    if path is None or not path.is_file():
        return None
    try:
        raw = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None
    if not isinstance(raw, dict) or raw.get("type") != "service_account":
        return None
    project_id = raw.get("project_id")
    client_email = raw.get("client_email")
    private_key = raw.get("private_key")
    token_uri = raw.get("token_uri") or DEFAULT_GOOGLE_TOKEN_URI
    if (
        not isinstance(project_id, str)
        or not project_id.strip()
        or not isinstance(client_email, str)
        or not client_email.strip()
        or not isinstance(private_key, str)
        or not private_key.strip()
        or not isinstance(token_uri, str)
        or not token_uri.startswith("https://")
    ):
        return None
    try:
        n, d, key_len = _parse_rsa_private_key_pem(private_key)
    except ValueError:
        return None
    return _ServiceAccountCredentials(
        project_id=project_id.strip(),
        client_email=client_email.strip(),
        token_uri=token_uri.strip(),
        modulus_n=n,
        private_exponent_d=d,
        key_byte_length=key_len,
    )


def _validate_service_account_file(path: Path | None) -> bool:
    return _load_service_account(path) is not None


class FcmPushProvider(PushProvider):
    """FCM HTTP v1 push provider with OAuth2 service-account token exchange, caching, and refresh."""

    def __init__(
        self,
        *,
        enabled: bool,
        project_id: str | None = None,
        credentials_path: Path | None = None,
        access_token_provider: Callable[[], str | None] | None = None,
        http_transport: httpx.BaseTransport | None = None,
        timeout_seconds: float = 5.0,
        clock: Callable[[], float] = time.monotonic,
        wall_clock: Callable[[], float] = time.time,
    ) -> None:
        self._enabled = enabled
        self._project_id = project_id.strip() if project_id else None
        self._credentials_path = credentials_path
        self._access_token_provider = access_token_provider
        self._http_transport = http_transport
        self._timeout_seconds = timeout_seconds
        self._clock = clock
        self._wall_clock = wall_clock
        self._token_lock = threading.Lock()
        self._cached_token: str | None = None
        self._cached_token_expires_at: float = 0.0

    @property
    def provider_id(self) -> str:
        return "fcm"

    @property
    def capability_id(self) -> str:
        return "messaging.push.fcm"

    def is_ready(self) -> bool:
        if not self._enabled or not self._project_id:
            return False
        if self._access_token_provider is not None:
            return bool(self._access_token_provider())
        return _load_service_account(self._credentials_path) is not None

    def _build_jwt_assertion(self, creds: _ServiceAccountCredentials) -> str:
        iat = int(self._wall_clock())
        exp = iat + 3600
        header = _b64url(json.dumps({"alg": "RS256", "typ": "JWT"}, separators=(",", ":")).encode("utf-8"))
        claims = _b64url(
            json.dumps(
                {
                    "iss": creds.client_email,
                    "sub": creds.client_email,
                    "scope": FCM_OAUTH_SCOPE,
                    "aud": creds.token_uri,
                    "iat": iat,
                    "exp": exp,
                },
                separators=(",", ":"),
            ).encode("utf-8")
        )
        signing_input = f"{header}.{claims}".encode("ascii")
        sig = _sign_rs256_pkcs1v15(
            signing_input,
            creds.modulus_n,
            creds.private_exponent_d,
            creds.key_byte_length,
        )
        return f"{header}.{claims}.{_b64url(sig)}"

    def _get_bearer_token(self, *, force_refresh: bool = False) -> str | None:
        if self._access_token_provider is not None:
            return self._access_token_provider()

        creds = _load_service_account(self._credentials_path)
        if creds is None:
            return None

        now = self._clock()
        with self._token_lock:
            if (
                not force_refresh
                and self._cached_token
                and now < (self._cached_token_expires_at - _REFRESH_SKEW_SECONDS)
            ):
                return self._cached_token

            assertion = self._build_jwt_assertion(creds)
            try:
                with httpx.Client(
                    transport=self._http_transport,
                    timeout=self._timeout_seconds,
                    follow_redirects=False,
                ) as client:
                    resp = client.post(
                        creds.token_uri,
                        data={
                            "grant_type": _JWT_GRANT_TYPE,
                            "assertion": assertion,
                        },
                        headers={"Content-Type": "application/x-www-form-urlencoded"},
                    )
            except httpx.HTTPError:
                return None

            if resp.status_code != 200:
                return None

            try:
                payload = resp.json()
            except ValueError:
                return None

            token = payload.get("access_token")
            expires_in = payload.get("expires_in", 3600)
            if not isinstance(token, str) or not token.strip():
                return None
            ttl = float(expires_in) if isinstance(expires_in, (int, float)) and expires_in > 0 else 3600.0
            self._cached_token = token.strip()
            self._cached_token_expires_at = self._clock() + ttl
            return self._cached_token

    def _post_fcm(self, url: str, body: dict[str, object], bearer: str) -> httpx.Response:
        with httpx.Client(
            transport=self._http_transport,
            timeout=self._timeout_seconds,
            follow_redirects=False,
        ) as client:
            return client.post(
                url,
                json=body,
                headers={
                    "Authorization": f"Bearer {bearer}",
                    "Content-Type": "application/json",
                },
            )

    def send_wakeup(
        self,
        *,
        target_token: str,
        payload: PushWakeupPayload,
    ) -> PushDeliveryResult:
        if not self.is_ready():
            return PushDeliveryResult(
                status=PushProviderStatus.DISABLED,
                reason_code="fcm_not_configured",
            )
        if not target_token or len(target_token) < 16:
            return PushDeliveryResult(
                status=PushProviderStatus.INVALID_TOKEN,
                reason_code="invalid_fcm_token",
            )

        bearer = self._get_bearer_token(force_refresh=False)
        if not bearer:
            return PushDeliveryResult(
                status=PushProviderStatus.PROVIDER_UNAVAILABLE,
                reason_code="fcm_oauth_token_unavailable",
            )

        url = FCM_V1_ENDPOINT_TEMPLATE.format(project_id=self._project_id)
        body = build_fcm_v1_body(target_token, payload)
        try:
            response = self._post_fcm(url, body, bearer)
            # If the cached OAuth2 token was rejected with 401, refresh once and retry.
            if response.status_code == 401 and self._access_token_provider is None:
                refreshed = self._get_bearer_token(force_refresh=True)
                if refreshed:
                    response = self._post_fcm(url, body, refreshed)
        except httpx.HTTPError:
            return PushDeliveryResult(
                status=PushProviderStatus.PROVIDER_UNAVAILABLE,
                reason_code="fcm_network_error",
            )

        if response.status_code == 200:
            msg_id: str | None = None
            try:
                msg_id = str(response.json().get("name"))
            except ValueError:
                msg_id = None
            return PushDeliveryResult(
                status=PushProviderStatus.SENT,
                provider_message_id=msg_id,
            )
        if response.status_code in {400, 404}:
            text = response.text.upper()
            if "UNREGISTERED" in text or "INVALID_ARGUMENT" in text or response.status_code == 404:
                return PushDeliveryResult(
                    status=PushProviderStatus.INVALID_TOKEN,
                    reason_code="fcm_unregistered_token",
                )
        if response.status_code == 429:
            return PushDeliveryResult(
                status=PushProviderStatus.QUOTA_EXCEEDED,
                reason_code="fcm_quota_exceeded",
            )
        return PushDeliveryResult(
            status=PushProviderStatus.PROVIDER_UNAVAILABLE,
            reason_code=f"fcm_http_{response.status_code}",
        )
