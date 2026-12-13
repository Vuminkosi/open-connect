import hashlib
import io

import pytest

import app.provision_local as importer
from app.provision_local import provision


@pytest.mark.parametrize(
    ("accepted", "reviewed", "reason"),
    [(False, True, "liveui_model_license_not_accepted"),
     (True, False, "liveui_model_artifact_not_reviewed")],
)
def test_download_requires_model_approvals_before_network(tmp_path, monkeypatch, accepted, reviewed, reason):
    def unexpected_network(*args, **kwargs):
        pytest.fail("network access before model approval")

    monkeypatch.setattr(importer.urllib.request, "build_opener", unexpected_network)
    with pytest.raises(ValueError, match=reason):
        importer.download(tmp_path / "model.gguf", "a" * 64, model_id="owner/model",
                          revision="b" * 40, filename="model.gguf",
                          license_accepted=accepted, artifact_reviewed=reviewed)
    assert not list(tmp_path.iterdir())


def test_download_verifies_retries_recovers_and_reuses_cache(tmp_path, monkeypatch):
    target = tmp_path / "model.gguf"
    target.write_bytes(b"corrupt")
    digest = hashlib.sha256(b"verified-model").hexdigest()
    calls = []

    class Opener:
        def open(self, request, timeout):
            calls.append(request.full_url)
            if len(calls) == 1:
                raise OSError("interrupted")
            return io.BytesIO(b"verified-model")

    monkeypatch.setattr(importer.urllib.request, "build_opener", lambda *args: Opener())
    monkeypatch.setattr(importer.time, "sleep", lambda _: None)
    options = dict(model_id="owner/model", revision="a" * 40, filename="model.gguf",
                   license_accepted=True, artifact_reviewed=True)
    importer.download(target, digest, **options)
    assert target.read_bytes() == b"verified-model"
    assert len(calls) == 2
    importer.download(target, digest, **options)
    assert len(calls) == 2
    assert list(tmp_path.iterdir()) == [target]


def test_download_rejects_digest_mismatch_without_publishing(tmp_path, monkeypatch):
    class Opener:
        def open(self, request, timeout):
            return io.BytesIO(b"wrong")

    monkeypatch.setattr(importer.urllib.request, "build_opener", lambda *args: Opener())
    with pytest.raises(ValueError, match="verification"):
        importer.download(tmp_path / "model.gguf", "a" * 64, model_id="owner/model",
                          revision="b" * 40, filename="model.gguf", license_accepted=True,
                          artifact_reviewed=True, attempts=1)
    assert not list(tmp_path.iterdir())


def test_import_uses_approved_digest_and_preserves_existing_model(tmp_path):
    source = tmp_path / "source.gguf"
    source.write_bytes(b"approved-model")
    target = tmp_path / "cache" / "inference.gguf"
    digest = hashlib.sha256(source.read_bytes()).hexdigest()
    with pytest.raises(ValueError, match="configuration"):
        provision(source, target, digest, license_accepted=False, artifact_reviewed=True)
    with pytest.raises(ValueError, match="digest"):
        provision(source, target, "0" * 64, license_accepted=True, artifact_reviewed=True)
    assert not target.exists()
    provision(source, target, digest, license_accepted=True, artifact_reviewed=True)
    assert target.read_bytes() == b"approved-model"
    provision(source, target, digest, license_accepted=True, artifact_reviewed=True)
    target.write_bytes(b"existing-other-model")
    with pytest.raises(ValueError, match="preserve"):
        provision(source, target, digest, license_accepted=True, artifact_reviewed=True)
    assert target.read_bytes() == b"existing-other-model"


def test_import_rejects_symlink_source(tmp_path):
    real = tmp_path / "real.gguf"
    real.write_bytes(b"model")
    source = tmp_path / "link.gguf"
    try:
        source.symlink_to(real)
    except OSError:
        pytest.skip("creating symlinks is not available")
    digest = hashlib.sha256(b"model").hexdigest()
    with pytest.raises(ValueError, match="configuration"):
        provision(source, tmp_path / "cache" / "inference.gguf", digest,
                  license_accepted=True, artifact_reviewed=True)


@pytest.mark.asyncio
async def test_imported_file_is_accepted_by_cloud_worker_without_download(tmp_path, monkeypatch):
    from app.inference import ensure_model
    from app.settings import Settings

    source = tmp_path / "source.gguf"
    source.write_bytes(b"approved-model")
    target = tmp_path / "cache" / "liveui.gguf"
    digest = hashlib.sha256(source.read_bytes()).hexdigest()
    provision(source, target, digest, license_accepted=True, artifact_reviewed=True)
    monkeypatch.setenv("OPENCONNECT_CLOUD_LIVEUI_ENABLED", "true")
    settings = Settings(True, "owner/model", "a" * 40, "model.gguf", digest, target,
                        2048, 1, 1, 1, 5, "worker-token")
    assert await ensure_model(settings) == target
    target.write_bytes(b"tampered")
    with pytest.raises(RuntimeError, match="checksum"):
        await ensure_model(settings)


@pytest.mark.parametrize("concurrent_content", [b"model", b"different"])
def test_concurrent_import_preserves_existing_model(tmp_path, monkeypatch, concurrent_content):
    source = tmp_path / "source.gguf"
    source.write_bytes(b"model")
    target = tmp_path / "cache" / "model.gguf"
    digest = hashlib.sha256(b"model").hexdigest()

    def publish_other(_temporary, destination):
        destination.write_bytes(concurrent_content)
        raise FileExistsError()

    monkeypatch.setattr(importer.os, "link", publish_other)
    if concurrent_content == b"model":
        provision(source, target, digest, license_accepted=True, artifact_reviewed=True)
    else:
        with pytest.raises(ValueError, match="preserve"):
            provision(source, target, digest, license_accepted=True, artifact_reviewed=True)
    assert target.read_bytes() == concurrent_content
    assert list(target.parent.iterdir()) == [target]
