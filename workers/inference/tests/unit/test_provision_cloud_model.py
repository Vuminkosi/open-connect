import hashlib

import pytest

import openconnect_inference.provision_cloud_model as importer
from openconnect_inference.provision_cloud_model import provision


def test_import_uses_approved_digest_and_preserves_existing_model(tmp_path):
    source = tmp_path / "source.gguf"
    source.write_bytes(b"approved-model")
    target = tmp_path / "cache" / "inference.gguf"
    digest = "sha256:" + hashlib.sha256(source.read_bytes()).hexdigest()
    with pytest.raises(ValueError, match="configuration"):
        provision(source, target, digest, license_accepted=False, artifact_reviewed=True)
    with pytest.raises(ValueError, match="digest"):
        provision(source, target, "sha256:" + "0" * 64, license_accepted=True, artifact_reviewed=True)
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
    digest = "sha256:" + hashlib.sha256(b"model").hexdigest()
    with pytest.raises(ValueError, match="configuration"):
        provision(source, tmp_path / "cache" / "inference.gguf", digest,
                  license_accepted=True, artifact_reviewed=True)


@pytest.mark.parametrize("concurrent_content", [b"model", b"different"])
def test_concurrent_import_preserves_existing_model(tmp_path, monkeypatch, concurrent_content):
    source = tmp_path / "source.gguf"
    source.write_bytes(b"model")
    target = tmp_path / "cache" / "model.gguf"
    digest = "sha256:" + hashlib.sha256(b"model").hexdigest()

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
