import hashlib
import importlib.util
import json
from pathlib import Path

import pytest

SCRIPT = Path(__file__).resolve().parents[2] / "scripts/beta/provision_clamav.py"
spec = importlib.util.spec_from_file_location("provision_clamav", SCRIPT)
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


def test_import_is_repeatable_and_preserves_mismatched_existing_files(tmp_path):
    source, target = tmp_path / "source", tmp_path / "target"
    source.mkdir()
    target.mkdir()
    files = {}
    for name in ("main.cvd", "daily.cvd"):
        content = f"synthetic-{name}".encode()
        (source / name).write_bytes(content)
        files[name] = "sha256:" + hashlib.sha256(content).hexdigest()
    manifest = tmp_path / "manifest.json"
    manifest.write_text(json.dumps({"files": files}), encoding="utf-8")
    module.provision(source, manifest, target)
    module.provision(source, manifest, target)
    assert (target / "main.cvd").read_bytes() == b"synthetic-main.cvd"
    (target / "daily.cvd").write_bytes(b"existing-data")
    with pytest.raises(ValueError):
        module.provision(source, manifest, target)
    assert (target / "daily.cvd").read_bytes() == b"existing-data"


def test_rejects_missing_unknown_and_duplicate_manifest_fields(tmp_path):
    source, target = tmp_path / "source", tmp_path / "target"
    source.mkdir()
    target.mkdir()
    manifest = tmp_path / "manifest.json"
    for data in ('{"files":{}}', '{"files":{},"files":{}}', '{"files":{},"extra":true}'):
        manifest.write_text(data, encoding="utf-8")
        with pytest.raises(ValueError):
            module.provision(source, manifest, target)
    assert list(target.iterdir()) == []


def test_invalid_source_digest_does_not_partially_import(tmp_path):
    source, target = tmp_path / "source", tmp_path / "target"
    source.mkdir()
    target.mkdir()
    (source / "main.cvd").write_bytes(b"main")
    (source / "daily.cvd").write_bytes(b"tampered")
    manifest = tmp_path / "manifest.json"
    manifest.write_text(json.dumps({"files": {
        "main.cvd": "sha256:" + hashlib.sha256(b"main").hexdigest(),
        "daily.cvd": "sha256:" + hashlib.sha256(b"approved").hexdigest(),
    }}), encoding="utf-8")
    with pytest.raises(ValueError):
        module.provision(source, manifest, target)
    assert list(target.iterdir()) == []
