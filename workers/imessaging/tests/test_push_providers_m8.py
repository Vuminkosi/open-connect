"""Unit tests for M8 push provider honesty, FCM OAuth2 token refresh, and relay persistence."""

from __future__ import annotations

import base64
import json
from pathlib import Path

import httpx

from openconnect_imessaging.contracts.models import PushWakeupPayload
from openconnect_imessaging.notifications.providers.base import (
    PushDeliveryResult,
    PushProviderStatus,
)
from openconnect_imessaging.notifications.providers.fcm import FcmPushProvider
from openconnect_imessaging.notifications.providers.webpush import WebPushProvider
from openconnect_imessaging.notifications.relay import PushRelayRegistry, RelayRegistration


def _der_len(length: int) -> bytes:
    if length < 0x80:
        return bytes([length])
    encoded = length.to_bytes((length.bit_length() + 7) // 8, "big")
    return bytes([0x80 | len(encoded)]) + encoded


def _der_tlv(tag: int, body: bytes) -> bytes:
    return bytes([tag]) + _der_len(len(body)) + body


def _der_int(value: int) -> bytes:
    raw = value.to_bytes((value.bit_length() + 8) // 8, "big")
    return _der_tlv(0x02, raw)


def _generate_test_rsa_pkcs8_pem() -> str:
    """Build a valid 512-bit RSA PKCS#8 PEM key using stdlib math (test fixture only)."""
    # Two 256-bit primes for fast deterministic test key generation
    p = (1 << 255) + 95
    while pow(2, p - 1, p) != 1:
        p += 2
    q = (1 << 255) + 401
    while pow(2, q - 1, q) != 1 or q == p:
        q += 2
    n = p * q
    e = 65537
    phi = (p - 1) * (q - 1)
    d = pow(e, -1, phi)
    pkcs1 = _der_tlv(
        0x30,
        _der_int(0)
        + _der_int(n)
        + _der_int(e)
        + _der_int(d)
        + _der_int(p)
        + _der_int(q)
        + _der_int(d % (p - 1))
        + _der_int(d % (q - 1))
        + _der_int(pow(q, -1, p)),
    )
    rsa_oid = bytes.fromhex("300d06092a864886f70d0101010500")
    pkcs8 = _der_tlv(0x30, _der_int(0) + rsa_oid + _der_tlv(0x04, pkcs1))
    b64 = base64.b64encode(pkcs8).decode("ascii")
    return "-----BEGIN PRIVATE KEY-----\n" + b64 + "\n-----END PRIVATE KEY-----\n"


def _sample_wakeup() -> PushWakeupPayload:
    return PushWakeupPayload(
        schemaVersion=1,
        notificationId="notif-001",
        profileHandle="prof-acme-01",
        eventClass="message",
        displayTitle="New message",
        displayBody="Open app to view",
        ttlSeconds=120,
    )


def test_fcm_oauth2_service_account_exchanges_caches_and_refreshes_token(tmp_path: Path) -> None:
    sa_path = tmp_path / "service-account.json"
    sa_path.write_text(
        json.dumps(
            {
                "type": "service_account",
                "project_id": "acme-prod",
                "client_email": "fcm@acme-prod.iam.gserviceaccount.com",
                "private_key": _generate_test_rsa_pkcs8_pem(),
                "token_uri": "https://oauth2.googleapis.com/token",
            }
        ),
        encoding="utf-8",
    )

    now = [1000.0]
    token_requests = 0
    fcm_tokens_seen: list[str] = []

    def handler(request: httpx.Request) -> httpx.Response:
        nonlocal token_requests
        if str(request.url) == "https://oauth2.googleapis.com/token":
            token_requests += 1
            body_text = request.content.decode("utf-8")
            assert "grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Ajwt-bearer" in body_text
            assert "assertion=" in body_text
            return httpx.Response(
                200,
                json={"access_token": f"oauth-tok-{token_requests}", "expires_in": 300},
            )
        assert str(request.url) == "https://fcm.googleapis.com/v1/projects/acme-prod/messages:send"
        auth = request.headers.get("Authorization", "")
        fcm_tokens_seen.append(auth)
        # Simulate token rejection on the 3rd FCM call to verify 401 refresh-and-retry
        if len(fcm_tokens_seen) == 3:
            return httpx.Response(401, json={"error": {"status": "UNAUTHENTICATED"}})
        return httpx.Response(200, json={"name": f"projects/acme-prod/messages/{len(fcm_tokens_seen)}"})

    provider = FcmPushProvider(
        enabled=True,
        project_id="acme-prod",
        credentials_path=sa_path,
        http_transport=httpx.MockTransport(handler),
        clock=lambda: now[0],
        wall_clock=lambda: 1764374400.0,
    )

    assert provider.is_ready() is True

    # Two sends within cache TTL reuse a single OAuth2 token exchange
    r1 = provider.send_wakeup(target_token="fcm-device-token-1234567890", payload=_sample_wakeup())
    r2 = provider.send_wakeup(target_token="fcm-device-token-1234567890", payload=_sample_wakeup())
    assert r1.status == PushProviderStatus.SENT
    assert r2.status == PushProviderStatus.SENT
    assert token_requests == 1
    assert fcm_tokens_seen == ["Bearer oauth-tok-1", "Bearer oauth-tok-1"]

    # 3rd send gets HTTP 401 -> forces immediate OAuth2 refresh and succeeds on retry!
    r3 = provider.send_wakeup(target_token="fcm-device-token-1234567890", payload=_sample_wakeup())
    assert r3.status == PushProviderStatus.SENT
    assert token_requests == 2
    assert fcm_tokens_seen[-1] == "Bearer oauth-tok-2"

    # Advance monotonic clock past expiry -> refreshes automatically
    now[0] += 301.0
    r4 = provider.send_wakeup(target_token="fcm-device-token-1234567890", payload=_sample_wakeup())
    assert r4.status == PushProviderStatus.SENT
    assert token_requests == 3
    assert fcm_tokens_seen[-1] == "Bearer oauth-tok-3"


def test_fcm_rejects_malformed_service_account_private_key(tmp_path: Path) -> None:
    bad_path = tmp_path / "bad-sa.json"
    bad_path.write_text(
        json.dumps(
            {
                "type": "service_account",
                "project_id": "acme-prod",
                "client_email": "fcm@acme-prod.iam.gserviceaccount.com",
                "private_key": "not-a-valid-pem-key",
            }
        ),
        encoding="utf-8",
    )
    provider = FcmPushProvider(enabled=True, project_id="acme-prod", credentials_path=bad_path)
    assert provider.is_ready() is False


def test_webpush_not_ready_without_bound_sender() -> None:
    unbound = WebPushProvider(
        enabled=True,
        vapid_public_key="pub-key",
        vapid_private_key="priv-key",
        vapid_subject="mailto:ops@acme.example",
        sender=None,
    )
    assert unbound.is_ready() is False
    result = unbound.send_wakeup(target_token="https://push.example/sub/1234567890", payload=_sample_wakeup())
    assert result.status == PushProviderStatus.DISABLED

    bound = WebPushProvider(
        enabled=True,
        vapid_public_key="pub-key",
        vapid_private_key="priv-key",
        vapid_subject="mailto:ops@acme.example",
        sender=lambda _tok, _payload: PushDeliveryResult(status=PushProviderStatus.SENT, provider_message_id="wp-1"),
    )
    assert bound.is_ready() is True
    ok = bound.send_wakeup(target_token="https://push.example/sub/1234567890", payload=_sample_wakeup())
    assert ok.status == PushProviderStatus.SENT


def test_push_relay_registry_persists_bind_and_revoke_across_restart(tmp_path: Path) -> None:
    store_file = tmp_path / "relay-registrations.json"
    reg = RelayRegistration(
        registration_handle="handle-001",
        tenant_id="tenant-a",
        application_id="crm",
        provider="fcm",
        target_token="fcm-token-secret-1234567890",
    )

    first = PushRelayRegistry(storage_path=store_file)
    first.bind_registration(reg)

    restarted = PushRelayRegistry(storage_path=store_file)
    resolved = restarted.resolve_for_tenant(
        tenant_id="tenant-a",
        application_id="crm",
        registration_handle="handle-001",
    )
    assert resolved == reg

    restarted.revoke_registration("handle-001")
    after_revoke = PushRelayRegistry(storage_path=store_file)
    assert (
        after_revoke.resolve_for_tenant(
            tenant_id="tenant-a",
            application_id="crm",
            registration_handle="handle-001",
        )
        is None
    )
