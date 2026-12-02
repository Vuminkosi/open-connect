import hashlib
import io
import sys

import pytest

import openconnect_kokoro.provision_local as importer


def test_legacy_placeholder_resolves_only_for_pinned_model(tmp_path, monkeypatch):
    calls = []
    monkeypatch.setattr(importer, "download", lambda *args: calls.append(args))
    monkeypatch.setattr(sys, "argv", ["provision", "--mode", "first-start-if-missing", "--cache", str(tmp_path),
                                    "--model-id", importer.MODEL_ID, "--model-digest", "REQUIRED_KOKORO_ASSET_SHA256"])
    importer.main()
    assert calls == [(tmp_path, importer.MODEL_ID, "sha256:" + importer.MODEL_SHA256)]


def test_download_recovers_corrupt_cache_and_reuses_verified_files(tmp_path, monkeypatch):
    payload = b"approved model"
    digest = hashlib.sha256(payload).hexdigest()
    monkeypatch.setattr(importer, "ARTIFACT_URLS", {"model.pth": ("unused", digest)})
    monkeypatch.setattr(importer, "MODEL_SHA256", digest)
    target = tmp_path / "model.pth"
    target.write_bytes(b"corrupt")
    calls = []

    class Opener:
        def open(self, request, timeout):
            calls.append(request.full_url)
            if len(calls) == 1:
                raise OSError("interrupted")
            return io.BytesIO(payload)

    monkeypatch.setattr(importer.urllib.request, "build_opener", lambda *args: Opener())
    monkeypatch.setattr(importer.time, "sleep", lambda _: None)
    importer.download(tmp_path, importer.MODEL_ID, "sha256:" + digest)
    assert target.read_bytes() == payload
    assert len(calls) == 2
    importer.download(tmp_path, importer.MODEL_ID, "sha256:" + digest)
    assert len(calls) == 2
    assert list(tmp_path.iterdir()) == [target]
    importer.verify(tmp_path, importer.MODEL_ID, "sha256:" + digest)
    target.write_bytes(b"corrupt-again")
    with pytest.raises(ValueError, match="digest"):
        importer.verify(tmp_path, importer.MODEL_ID, "sha256:" + digest)


def test_import_verifies_every_asset_before_changing_cache(tmp_path, monkeypatch):
    source = tmp_path / "source"
    source.mkdir()
    files = {"kokoro-v1_0.pth": b"model", "config.json": b"config", "voices/af_heart.pt": b"voice"}
    for name, content in files.items():
        path = source / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(content)
    hashes = {name: ("unused", hashlib.sha256(content).hexdigest()) for name, content in files.items()}
    monkeypatch.setattr(importer, "ARTIFACT_URLS", hashes)
    monkeypatch.setattr(importer, "MODEL_SHA256", hashes["kokoro-v1_0.pth"][1])
    digest = "sha256:" + hashes["kokoro-v1_0.pth"][1]
    cache = tmp_path / "cache"
    with pytest.raises(ValueError, match="identity"):
        importer.provision(source, cache, "other", digest)
    assert not cache.exists()
    (source / "voices/af_heart.pt").write_bytes(b"wrong")
    with pytest.raises(ValueError, match="digest"):
        importer.provision(source, cache, importer.MODEL_ID, digest)
    assert not cache.exists()
    (source / "voices/af_heart.pt").write_bytes(files["voices/af_heart.pt"])
    importer.provision(source, cache, importer.MODEL_ID, digest)
    for name, content in files.items():
        assert (cache / name).read_bytes() == content
    importer.provision(source, cache, importer.MODEL_ID, digest)
    (source / "config.json").write_bytes(b"changed")
    with pytest.raises(ValueError, match="digest"):
        importer.provision(source, cache, importer.MODEL_ID, digest)
    for name, content in files.items():
        assert (cache / name).read_bytes() == content


def test_import_rejects_source_symlink_outside_directory(tmp_path, monkeypatch):
    source = tmp_path / "source"
    source.mkdir()
    outside = tmp_path / "outside"
    outside.write_bytes(b"model")
    try:
        (source / "model").symlink_to(outside)
    except OSError:
        pytest.skip("creating symlinks is not available")
    digest = hashlib.sha256(b"model").hexdigest()
    monkeypatch.setattr(importer, "ARTIFACT_URLS", {"model": ("unused", digest)})
    monkeypatch.setattr(importer, "MODEL_SHA256", digest)
    with pytest.raises(ValueError, match="outside"):
        importer.provision(source, tmp_path / "cache", importer.MODEL_ID, "sha256:" + digest)


def test_import_preserves_conflicting_cached_asset(tmp_path, monkeypatch):
    source = tmp_path / "source"
    source.mkdir()
    (source / "model").write_bytes(b"approved")
    cache = tmp_path / "cache"
    cache.mkdir()
    (cache / "model").write_bytes(b"existing")
    digest = hashlib.sha256(b"approved").hexdigest()
    monkeypatch.setattr(importer, "ARTIFACT_URLS", {"model": ("unused", digest)})
    monkeypatch.setattr(importer, "MODEL_SHA256", digest)

    with pytest.raises(ValueError, match="preserve"):
        importer.provision(source, cache, importer.MODEL_ID, "sha256:" + digest)
    assert (cache / "model").read_bytes() == b"existing"


@pytest.mark.parametrize("concurrent_content", [b"approved", b"other"])
def test_import_does_not_replace_concurrent_asset(tmp_path, monkeypatch, concurrent_content):
    source = tmp_path / "source"
    source.mkdir()
    (source / "model").write_bytes(b"approved")
    cache = tmp_path / "cache"
    digest = hashlib.sha256(b"approved").hexdigest()
    monkeypatch.setattr(importer, "ARTIFACT_URLS", {"model": ("unused", digest)})
    monkeypatch.setattr(importer, "MODEL_SHA256", digest)

    def concurrent_publish(_temporary, target):
        target.write_bytes(concurrent_content)
        raise FileExistsError()

    monkeypatch.setattr(importer.os, "link", concurrent_publish)
    if concurrent_content == b"approved":
        importer.provision(source, cache, importer.MODEL_ID, "sha256:" + digest)
    else:
        with pytest.raises(ValueError, match="preserve"):
            importer.provision(source, cache, importer.MODEL_ID, "sha256:" + digest)
    assert (cache / "model").read_bytes() == concurrent_content
    assert list(cache.iterdir()) == [cache / "model"]
