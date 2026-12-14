"""Tests for the 12 runtime model cache scenarios in workers-samples-e2e-spec.md §4.2."""

from __future__ import annotations

import concurrent.futures
import hashlib
import json
from pathlib import Path

import pytest

from openconnect_worker_common.models.runtime_cache import (
    RuntimeModelAsset,
    RuntimeModelCacheManager,
    RuntimeModelManifest,
    compute_manifest_fingerprint,
    verify_dockerfile_no_model_downloads,
)

EIGHT_PYTHON_WORKERS = (
    "security",
    "classification",
    "nllb",
    "inference",
    "transcription",
    "realtime-voice",
    "kokoro",
    "mms-tts",
)


def _asset(rel_path: str, content: bytes, kind: str = "weights") -> tuple[RuntimeModelAsset, bytes]:
    digest = hashlib.sha256(content).hexdigest()
    return (
        RuntimeModelAsset(
            relativePath=rel_path,
            sha256=digest,
            sizeBytes=len(content),
            kind=kind,
        ),
        content,
    )


def _manifest_and_blobs(
    worker_kind: str = "kokoro",
    model_id: str = "hexgrad/Kokoro-82M",
    revision: str = "rev-001",
    license_id: str = "apache-2.0",
    weights_bytes: bytes = b"kokoro-weights-v1",
    extra_bytes: bytes = b"af_heart-voice-v1",
    extra_path: str = "voices/af_heart.bin",
    extra_kind: str = "voice",
) -> tuple[RuntimeModelManifest, dict[str, bytes]]:
    w_asset, w_data = _asset("model.safetensors", weights_bytes, "weights")
    e_asset, e_data = _asset(extra_path, extra_bytes, extra_kind)
    manifest = RuntimeModelManifest(
        workerKind=worker_kind,
        modelId=model_id,
        immutableRevision=revision,
        license=license_id,
        assets=[w_asset, e_asset],
        voiceId="af_heart" if worker_kind == "kokoro" else None,
    )
    return manifest, {"model.safetensors": w_data, extra_path: e_data}


def _make_fetcher(blobs: dict[str, bytes], call_counter: list[int]):
    def _fetch(asset: RuntimeModelAsset, target: Path) -> None:
        call_counter.append(1)
        target.write_bytes(blobs[asset.relativePath])

    return _fetch


def _forbid_network(_asset: RuntimeModelAsset, _target: Path) -> None:
    raise AssertionError("network download must not be called in offline / cache-hit scenario")


def _symlink_or_skip(link: Path, target: Path) -> None:
    try:
        link.symlink_to(target, target_is_directory=target.is_dir())
    except OSError as exc:
        pytest.skip(f"symlink creation unavailable: {exc}")


def test_fetcher_cannot_provision_symlink_asset(tmp_path: Path) -> None:
    manifest, blobs = _manifest_and_blobs()
    source = tmp_path / "source"
    source.write_bytes(blobs["model.safetensors"])
    manager = RuntimeModelCacheManager(tmp_path / "cache", "kokoro")

    def fetch(asset: RuntimeModelAsset, target: Path) -> None:
        _symlink_or_skip(target, source)

    result = manager.provision_or_verify(manifest, asset_fetcher=fetch)

    assert not result.ready
    assert result.reason == "provision_failed"


def test_cached_asset_symlink_is_not_ready(tmp_path: Path) -> None:
    manifest, blobs = _manifest_and_blobs()
    manager = RuntimeModelCacheManager(tmp_path / "cache", "kokoro")
    result = manager.provision_or_verify(manifest, asset_fetcher=_make_fetcher(blobs, []))
    assert result.ready and result.revision_dir is not None
    asset = result.revision_dir / "assets" / "model.safetensors"
    source = result.revision_dir / "assets" / "copy"
    source.write_bytes(asset.read_bytes())
    asset.unlink()
    _symlink_or_skip(asset, source)

    checked = manager.verify_for_request(manifest)

    assert not checked.ready
    assert checked.reason == "cache_corrupt"


def test_symlinked_revision_is_not_ready(tmp_path: Path) -> None:
    manifest, blobs = _manifest_and_blobs()
    manager = RuntimeModelCacheManager(tmp_path / "cache", "kokoro")
    result = manager.provision_or_verify(manifest, asset_fetcher=_make_fetcher(blobs, []))
    assert result.ready and result.revision_dir is not None
    revision = result.revision_dir
    relocated = tmp_path / "relocated"
    revision.rename(relocated)
    _symlink_or_skip(revision, relocated)

    assert manager.verify_for_request(manifest).reason == "cache_corrupt"
    checked = manager.provision_or_verify(manifest, asset_fetcher=_forbid_network)
    assert not checked.ready and checked.reason == "cache_corrupt"


def test_symlinked_staging_directory_cannot_escape_cache(tmp_path: Path) -> None:
    manifest, _ = _manifest_and_blobs()
    manager = RuntimeModelCacheManager(tmp_path / "cache", "kokoro")
    staging = manager.paths_for(manifest.modelId).staging_root
    staging.parent.mkdir(parents=True)
    outside = tmp_path / "outside"
    outside.mkdir()
    _symlink_or_skip(staging, outside)

    result = manager.provision_or_verify(manifest, asset_fetcher=_forbid_network)
    assert not result.ready and result.reason == "cache_corrupt"
    assert list(outside.iterdir()) == []


@pytest.mark.parametrize("worker", ["../escape", "/absolute", "nested/worker", "..", ""])
def test_worker_kind_cannot_escape_cache(tmp_path: Path, worker: str) -> None:
    with pytest.raises(ValueError, match="invalid worker kind"):
        RuntimeModelCacheManager(tmp_path, worker)


# Scenario 1: Image build with empty cache & Dockerfile audit
@pytest.mark.parametrize("worker", EIGHT_PYTHON_WORKERS)
def test_scenario_01_dockerfile_no_build_downloads(worker: str) -> None:
    repo_root = Path(__file__).resolve().parents[3]
    dockerfile = repo_root / "workers" / worker / "Dockerfile"
    assert dockerfile.is_file()
    violations = verify_dockerfile_no_model_downloads(dockerfile.read_text(encoding="utf-8"))
    assert violations == []


# Scenario 2: Worker disabled -> zero directory creation, zero network calls
@pytest.mark.parametrize("worker", EIGHT_PYTHON_WORKERS)
def test_scenario_02_worker_disabled_creates_nothing(tmp_path: Path, worker: str) -> None:
    mgr = RuntimeModelCacheManager(tmp_path, worker)
    manifest, _ = _manifest_and_blobs(worker_kind=worker)
    res_disabled = mgr.provision_or_verify(
        manifest,
        enabled=False,
        asset_fetcher=_forbid_network,
    )
    assert res_disabled.ready is False
    assert res_disabled.status == "disabled"
    assert res_disabled.downloads_attempted == 0
    assert list(tmp_path.iterdir()) == []

    res_prov_disabled = mgr.provision_or_verify(
        manifest,
        enabled=True,
        provisioning="disabled",
        asset_fetcher=_forbid_network,
    )
    assert res_prov_disabled.ready is False
    assert res_prov_disabled.downloads_attempted == 0
    assert list(tmp_path.iterdir()) == []


# Scenario 3, 4, 5, 6, 7: First start, offline restart, image upgrade, revision change, offline rollback
@pytest.mark.parametrize("worker", EIGHT_PYTHON_WORKERS)
def test_scenarios_03_to_07_lifecycle(tmp_path: Path, worker: str) -> None:
    mgr = RuntimeModelCacheManager(tmp_path, worker)
    manifest_v1, blobs_v1 = _manifest_and_blobs(worker_kind=worker, revision="rev-001")
    fp_v1 = compute_manifest_fingerprint(manifest_v1)

    # Scenario 3: First enabled start
    calls_v1: list[int] = []
    res1 = mgr.provision_or_verify(
        manifest_v1,
        asset_fetcher=_make_fetcher(blobs_v1, calls_v1),
        image_tag="0.1.0",
    )
    assert res1.ready is True
    assert res1.fingerprint == fp_v1
    assert res1.downloads_attempted == 2
    assert len(calls_v1) == 2
    paths = mgr.paths_for(manifest_v1.modelId)
    assert paths.manifest_lock_path(fp_v1).is_file()
    assert paths.verification_path(fp_v1).is_file()
    assert paths.active_path.is_file()
    assert json.loads(paths.active_path.read_text(encoding="utf-8"))["activeFingerprint"] == fp_v1

    # Scenario 4: Offline restart same image -> cache hit, zero downloads
    res_restart = mgr.provision_or_verify(
        manifest_v1,
        offline=True,
        asset_fetcher=_forbid_network,
        image_tag="0.1.0",
    )
    assert res_restart.ready is True
    assert res_restart.cache_hit is True
    assert res_restart.downloads_attempted == 0
    assert res_restart.fingerprint == fp_v1

    # Scenario 5: Upgrade image tag with same manifest -> zero downloads
    res_upgrade = mgr.provision_or_verify(
        manifest_v1,
        offline=True,
        asset_fetcher=_forbid_network,
        image_tag="0.2.0-upgraded",
    )
    assert res_upgrade.ready is True
    assert res_upgrade.cache_hit is True
    assert res_upgrade.downloads_attempted == 0
    assert res_upgrade.fingerprint == fp_v1

    # Scenario 6: Model revision change -> preserves v1, promotes v2
    manifest_v2, blobs_v2 = _manifest_and_blobs(
        worker_kind=worker,
        revision="rev-002",
        weights_bytes=b"kokoro-weights-v2-updated",
    )
    fp_v2 = compute_manifest_fingerprint(manifest_v2)
    assert fp_v2 != fp_v1
    calls_v2: list[int] = []
    res_v2 = mgr.provision_or_verify(
        manifest_v2,
        asset_fetcher=_make_fetcher(blobs_v2, calls_v2),
    )
    assert res_v2.ready is True
    assert res_v2.revision == "rev-002"
    assert res_v2.fingerprint == fp_v2
    assert paths.revision_dir(fp_v1).is_dir()  # v1 preserved!
    assert paths.revision_dir(fp_v2).is_dir()
    assert json.loads(paths.active_path.read_text(encoding="utf-8"))["activeFingerprint"] == fp_v2

    # Scenario 7: Revert revision offline -> reuses preserved v1 with zero downloads
    res_revert = mgr.provision_or_verify(
        manifest_v1,
        offline=True,
        asset_fetcher=_forbid_network,
    )
    assert res_revert.ready is True
    assert res_revert.revision == "rev-001"
    assert res_revert.fingerprint == fp_v1
    assert res_revert.downloads_attempted == 0
    assert json.loads(paths.active_path.read_text(encoding="utf-8"))["activeFingerprint"] == fp_v1


# Scenario 8: Tamper / corrupt file rejected
def test_scenario_08_tamper_corrupt_rejected(tmp_path: Path) -> None:
    mgr = RuntimeModelCacheManager(tmp_path, "nllb")
    manifest, blobs = _manifest_and_blobs(
        worker_kind="nllb",
        model_id="facebook/nllb-200-distilled-600M",
        extra_path="tokenizer.json",
        extra_kind="tokenizer",
    )
    calls: list[int] = []
    res = mgr.provision_or_verify(manifest, asset_fetcher=_make_fetcher(blobs, calls))
    assert res.ready is True and res.fingerprint is not None

    # Corrupt tokenizer file in place
    paths = mgr.paths_for(manifest.modelId)
    tok_path = paths.assets_dir(res.fingerprint) / "tokenizer.json"
    tok_path.write_bytes(b"corrupted-tokenizer")

    corrupt_check = mgr.provision_or_verify(manifest, offline=True, asset_fetcher=_forbid_network)
    assert corrupt_check.ready is False
    assert corrupt_check.reason == "tokenizer_mismatch"

    # Corrupt weights file in place
    tok_path.write_bytes(blobs["tokenizer.json"])
    weights_path = paths.assets_dir(res.fingerprint) / "model.safetensors"
    weights_path.write_bytes(b"corrupted-weights")
    corrupt_weights = mgr.provision_or_verify(manifest, offline=True, asset_fetcher=_forbid_network)
    assert corrupt_weights.ready is False
    assert corrupt_weights.reason == "cache_corrupt"


# Scenario 9: Interrupted download / disk full preserves active prior revision
def test_scenario_09_interrupted_download_preserves_active(tmp_path: Path) -> None:
    mgr = RuntimeModelCacheManager(tmp_path, "classification")
    manifest_v1, blobs_v1 = _manifest_and_blobs(worker_kind="classification", revision="rev-1")
    res_v1 = mgr.provision_or_verify(manifest_v1, asset_fetcher=_make_fetcher(blobs_v1, []))
    assert res_v1.ready is True

    manifest_v2, _ = _manifest_and_blobs(
        worker_kind="classification",
        revision="rev-2",
        weights_bytes=b"new-weights",
    )

    def _failing_fetcher(_asset: RuntimeModelAsset, _target: Path) -> None:
        raise OSError("ENOSPC: simulated disk full / interrupted download")

    res_v2 = mgr.provision_or_verify(manifest_v2, asset_fetcher=_failing_fetcher)
    assert res_v2.ready is False
    assert res_v2.reason == "provision_failed"

    # Active revision is still v1 and usable offline!
    active = mgr.read_active(manifest_v1.modelId)
    assert active is not None and active["activeFingerprint"] == res_v1.fingerprint
    verify_v1 = mgr.verify_for_request(manifest_v1)
    assert verify_v1.ready is True and verify_v1.revision == "rev-1"


# Scenario 10: Concurrent startup uses lock so only one provisioner downloads
def test_scenario_10_concurrent_startup_single_writer(tmp_path: Path) -> None:
    mgr = RuntimeModelCacheManager(tmp_path, "inference")
    manifest, blobs = _manifest_and_blobs(worker_kind="inference", model_id="org/local-llm")
    calls: list[int] = []
    fetcher = _make_fetcher(blobs, calls)

    with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
        futures = [
            pool.submit(mgr.provision_or_verify, manifest, asset_fetcher=fetcher)
            for _ in range(4)
        ]
        results = [f.result() for f in futures]

    assert all(r.ready for r in results)
    # Only the winning contender downloaded the 2 assets; the other 3 hit the verified cache!
    assert sum(r.downloads_attempted for r in results) == 2
    assert len(calls) == 2


# Scenario 11: Offline with no matching revision -> typed unready, zero network calls
def test_scenario_11_offline_no_matching_revision(tmp_path: Path) -> None:
    mgr = RuntimeModelCacheManager(tmp_path, "transcription")
    manifest, _ = _manifest_and_blobs(worker_kind="transcription", model_id="org/whisper-small")
    res = mgr.provision_or_verify(manifest, offline=True, asset_fetcher=_forbid_network)
    assert res.ready is False
    assert res.reason == "model_unavailable"
    assert res.downloads_attempted == 0


# Scenario 12: Request handler never downloads models + license gate
def test_scenario_12_request_handler_never_downloads_and_license_gate(tmp_path: Path) -> None:
    mgr = RuntimeModelCacheManager(tmp_path, "mms-tts")
    manifest, _ = _manifest_and_blobs(
        worker_kind="mms-tts",
        model_id="facebook/mms-tts-eng",
        license_id="cc-by-nc-4.0",
    )
    # Request-time verification on empty cache returns model_unavailable with zero downloads
    req_res = mgr.verify_for_request(manifest, license_accepted=True, commercial_use=False)
    assert req_res.ready is False
    assert req_res.reason == "model_unavailable"
    assert req_res.downloads_attempted == 0

    # Commercial use with non-commercial license is blocked before provisioning
    lic_res = mgr.provision_or_verify(
        manifest,
        license_accepted=True,
        commercial_use=True,
        asset_fetcher=_forbid_network,
    )
    assert lic_res.ready is False
    assert lic_res.reason == "license_denied"
    assert lic_res.downloads_attempted == 0


_VENDORED_RUNTIME_CACHE_WORKERS: tuple[str, ...] = (
    "classification",
    "inference",
    "mms-tts",
    "nllb",
    "realtime-voice",
    "security",
    "transcription",
)


def _load_vendored_runtime_cache(worker_dir: str):
    import importlib.util
    import sys

    workers_root = Path(__file__).resolve().parents[2]
    matches = sorted((workers_root / worker_dir / "src").glob("*/runtime_cache.py"))
    assert len(matches) == 1, f"expected one runtime_cache.py in workers/{worker_dir}"
    module_path = matches[0]
    module_name = f"vendored_runtime_cache_{worker_dir.replace('-', '_')}"
    spec = importlib.util.spec_from_file_location(module_name, module_path)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[module_name] = module
    spec.loader.exec_module(module)
    return module


def test_vendored_runtime_cache_modules_match_common() -> None:
    """Fail when any worker's vendored runtime_cache.py drifts from workers/common."""
    workers_root = Path(__file__).resolve().parents[2]
    canonical = (
        workers_root / "common" / "src" / "openconnect_worker_common" / "models" / "runtime_cache.py"
    )
    canonical_bytes = canonical.read_bytes()
    vendored = sorted(workers_root.glob("*/src/*/runtime_cache.py"))
    discovered_workers = tuple(path.relative_to(workers_root).parts[0] for path in vendored)
    assert discovered_workers == _VENDORED_RUNTIME_CACHE_WORKERS
    for path in vendored:
        assert path.read_bytes() == canonical_bytes, (
            f"{path.relative_to(workers_root)} drifted from workers/common runtime_cache.py"
        )


@pytest.mark.parametrize("worker_dir", _VENDORED_RUNTIME_CACHE_WORKERS)
def test_vendored_runtime_cache_rejects_symlinks_and_unsafe_worker_kind(
    tmp_path: Path, worker_dir: str
) -> None:
    """Every vendored worker enforces the same symlink, staging, and worker_kind confinement."""
    mod = _load_vendored_runtime_cache(worker_dir)
    for bad_worker in ("../escape", "/absolute", "nested/worker", "..", ""):
        with pytest.raises(ValueError, match="invalid worker kind"):
            mod.RuntimeModelCacheManager(tmp_path, bad_worker)

    weights = b"vendored-weights-v1"
    config = b'{"model":"test"}'
    manifest = mod.RuntimeModelManifest(
        workerKind=worker_dir,
        modelId="org/test-model",
        immutableRevision="rev-001",
        license="apache-2.0",
        assets=[
            mod.RuntimeModelAsset(
                relativePath="model.safetensors",
                sha256=hashlib.sha256(weights).hexdigest(),
                sizeBytes=len(weights),
                kind="weights",
            ),
            mod.RuntimeModelAsset(
                relativePath="config.json",
                sha256=hashlib.sha256(config).hexdigest(),
                sizeBytes=len(config),
                kind="config",
            ),
        ],
    )
    blobs = {"model.safetensors": weights, "config.json": config}

    def fetch(asset, target: Path) -> None:
        target.write_bytes(blobs[asset.relativePath])

    # 1. Cached asset symlink is rejected with cache_corrupt.
    mgr1 = mod.RuntimeModelCacheManager(tmp_path / "c1", worker_dir)
    res1 = mgr1.provision_or_verify(manifest, asset_fetcher=fetch)
    assert res1.ready and res1.revision_dir is not None
    asset = res1.revision_dir / "assets" / "model.safetensors"
    copy = res1.revision_dir / "assets" / "copy"
    copy.write_bytes(asset.read_bytes())
    asset.unlink()
    _symlink_or_skip(asset, copy)
    checked1 = mgr1.verify_for_request(manifest)
    assert not checked1.ready and checked1.reason == "cache_corrupt"

    # 2. Symlinked revision directory is rejected with cache_corrupt.
    mgr2 = mod.RuntimeModelCacheManager(tmp_path / "c2", worker_dir)
    res2 = mgr2.provision_or_verify(manifest, asset_fetcher=fetch)
    assert res2.ready and res2.revision_dir is not None
    relocated = tmp_path / "relocated"
    res2.revision_dir.rename(relocated)
    _symlink_or_skip(res2.revision_dir, relocated)
    assert mgr2.verify_for_request(manifest).reason == "cache_corrupt"
    checked2 = mgr2.provision_or_verify(manifest, asset_fetcher=_forbid_network)
    assert not checked2.ready and checked2.reason == "cache_corrupt"

    # 3. Symlinked staging directory cannot escape cache.
    mgr3 = mod.RuntimeModelCacheManager(tmp_path / "c3", worker_dir)
    staging = mgr3.paths_for(manifest.modelId).staging_root
    staging.parent.mkdir(parents=True)
    outside = tmp_path / "outside"
    outside.mkdir()
    _symlink_or_skip(staging, outside)
    checked3 = mgr3.provision_or_verify(manifest, asset_fetcher=_forbid_network)
    assert not checked3.ready and checked3.reason == "cache_corrupt"
    assert list(outside.iterdir()) == []

