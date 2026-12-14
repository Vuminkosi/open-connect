#!/usr/bin/env python3
"""Verify Docker release matrix coverage against production Compose and workers/*/Dockerfile (#92).

Checks:
1. Every matrix entry in `.github/workflows/docker_release.yml` has a unique image
   name, an existing build context directory, and an existing Dockerfile.
2. Every `vuminkosimatibe/openconnect-*` image in `docker-compose-beta-prod.yml`
   is covered by the release matrix, and production Compose has no `build:` blocks.
3. Every `workers/*/Dockerfile` in the repository is either in the release matrix
   or explicitly listed in `EXCLUDED_WORKER_DOCKERFILES` with a documented reason.

Stdlib only (argparse, pathlib, re, sys).
"""

from __future__ import annotations

import argparse
import re
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]

# Explicit exclusion list for `workers/*/Dockerfile` files that are intentionally
# NOT published directly from their `workers/<name>/Dockerfile` path.
EXCLUDED_WORKER_DOCKERFILES: dict[str, str] = {
    "workers/analytics-inference/Dockerfile": "local-build-only cloud analytics inference worker (not in docker-compose-beta-prod.yml)",
    "workers/outbox/Dockerfile": "superseded by src/OpenConnect.WorkerHosts.Outbox/Dockerfile (published as openconnect-worker-outbox)",
    "workers/vision/Dockerfile": "local-build-only vision UDS worker (not in docker-compose-beta-prod.yml)",
}

MATRIX_ENTRY_RE = re.compile(
    r"\{\s*name:\s*([^,]+),\s*context:\s*([^,]+),\s*dockerfile:\s*([^ }\n]+)\s*\}"
)


def parse_matrix_entries(workflow_text: str) -> list[tuple[str, str, str]]:
    """Return list of (name, context, dockerfile) from docker_release.yml."""
    entries: list[tuple[str, str, str]] = []
    for name, context, dockerfile in MATRIX_ENTRY_RE.findall(workflow_text):
        entries.append((name.strip().strip("'\""), context.strip().strip("'\""), dockerfile.strip().strip("'\"")))
    return entries


def verify_repository(
    repo_root: Path,
    *,
    excluded_worker_dockerfiles: dict[str, str] | None = None,
) -> list[str]:
    """Validate docker_release.yml against production Compose and workers/*/Dockerfile."""
    errors: list[str] = []
    exclusions = (
        EXCLUDED_WORKER_DOCKERFILES
        if excluded_worker_dockerfiles is None
        else excluded_worker_dockerfiles
    )

    workflow_path = repo_root / ".github" / "workflows" / "docker_release.yml"
    production_path = repo_root / "docker-compose-beta-prod.yml"

    if not workflow_path.is_file():
        return [f"Missing workflow file: {workflow_path}"]
    if not production_path.is_file():
        return [f"Missing production compose file: {production_path}"]

    workflow_text = workflow_path.read_text(encoding="utf-8")
    production_text = production_path.read_text(encoding="utf-8")

    entries = parse_matrix_entries(workflow_text)
    if not entries:
        return ["No image matrix entries found in .github/workflows/docker_release.yml."]

    names = [name for name, _, _ in entries]
    if len(names) != len(set(names)):
        seen: set[str] = set()
        dups = sorted({n for n in names if n in seen or seen.add(n)})
        errors.append(f"Duplicate image names in matrix: {dups}")

    matrix_dockerfiles: set[str] = set()
    for name, context, dockerfile in entries:
        if not (repo_root / context).is_dir():
            errors.append(f"{name}: missing build context '{context}'")
        if not (repo_root / dockerfile).is_file():
            errors.append(f"{name}: missing Dockerfile '{dockerfile}'")
        matrix_dockerfiles.add(dockerfile.replace("\\", "/"))

    required_prod = set(
        re.findall(
            r"^\s*image:\s*vuminkosimatibe/(openconnect-[a-z0-9-]+):latest\s*$",
            production_text,
            re.MULTILINE,
        )
    )
    if not required_prod:
        errors.append("No production OpenConnect images found in docker-compose-beta-prod.yml.")
    if re.search(r"^\s*build:", production_text, re.MULTILINE):
        errors.append("Production Compose must not contain build: directives.")
    missing_prod = sorted(required_prod - set(names))
    if missing_prod:
        errors.append(f"Production images missing from matrix: {missing_prod}")

    workers_dir = repo_root / "workers"
    if workers_dir.is_dir():
        discovered = sorted(
            p.relative_to(repo_root).as_posix()
            for p in workers_dir.glob("*/Dockerfile")
            if p.is_file()
        )
        uncovered = [
            df for df in discovered if df not in matrix_dockerfiles and df not in exclusions
        ]
        if uncovered:
            errors.append(
                "Worker Dockerfile(s) neither in docker_release.yml matrix nor in "
                f"EXCLUDED_WORKER_DOCKERFILES: {uncovered}"
            )
        stale_exclusions = sorted(
            df for df in exclusions if df not in discovered or df in matrix_dockerfiles
        )
        if stale_exclusions:
            errors.append(
                "Stale EXCLUDED_WORKER_DOCKERFILES entry (missing file or already in matrix): "
                f"{stale_exclusions}"
            )

    return errors


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(
        description="Verify Docker release matrix coverage."
    )
    ap.add_argument(
        "--repo-root",
        default=str(REPO_ROOT),
        help="Repository root directory",
    )
    args = ap.parse_args(argv)
    root = Path(args.repo_root).resolve()

    errors = verify_repository(root)
    if errors:
        for err in errors:
            print(f"ERROR: {err}", file=sys.stderr)
        return 1

    entries = parse_matrix_entries(
        (root / ".github" / "workflows" / "docker_release.yml").read_text(encoding="utf-8")
    )
    worker_dfs = sorted((root / "workers").glob("*/Dockerfile")) if (root / "workers").is_dir() else []
    print(
        f"Docker release matrix verification PASSED: {len(entries)} matrix entries, "
        f"{len(worker_dfs)} worker Dockerfiles ({len(EXCLUDED_WORKER_DOCKERFILES)} explicitly excluded)."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
