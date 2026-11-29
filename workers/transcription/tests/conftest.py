"""Test-only env shims so app import (Settings.from_environment at module scope)
succeeds under the fail-closed OC_* defaults.

Defaults configure Meta-first Muse Voice Transcribe (OC_TRANSCRIPTION_FILE_URL,
DEFAULT_TRANSCRIPTION_MODEL_ID=muse-voice-transcribe-1.0), which requires a
secret-mounted key to start. Tests use a dummy value here; individual tests
override via monkeypatch for hermetic coverage. No real credentials.
"""

import os

import pytest

os.environ.setdefault("TRANSCRIPTION_CLOUD_API_KEY", "test-only-dummy-key")


@pytest.fixture(autouse=True)
def _reset_failover_manager():
    """Keep provider circuit breaker and telemetry counters isolated per test."""
    import openconnect_transcription.app as app_module

    app_module.failover_manager.reset()
    yield
    app_module.failover_manager.reset()
