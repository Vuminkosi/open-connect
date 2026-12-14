#!/usr/bin/env python3
"""Resolve Docker image tags for OpenConnect releases (#91).

Rules:
- Every valid build receives `<namespace>/<image>:<version>`.
- Pre-release versions (e.g. `1.2.0-rc.1`, `1.0.0-ci.42`) NEVER receive `:latest`,
  even if `--force-latest` is passed.
- Stable versions (`X.Y.Z` with no pre-release suffix) receive `:latest` only when
  no higher stable version tag exists among existing release tags, or when
  `--force-latest` is explicitly requested.

Stdlib only (argparse, pathlib, re, subprocess, sys).
"""

from __future__ import annotations

import argparse
import re
import subprocess
import sys
from pathlib import Path

SEMVER_DOCKER_RE = re.compile(
    r"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-([0-9A-Za-z.-]+))?$"
)
STABLE_TAG_RE = re.compile(r"^v?(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$")


def parse_docker_semver(version: str) -> tuple[tuple[int, int, int], str | None]:
    """Parse a Docker-safe SemVer string (no '+' build metadata)."""
    m = SEMVER_DOCKER_RE.fullmatch(version.strip())
    if not m:
        raise ValueError(
            f"Version '{version}' is not valid Docker-safe SemVer (MAJOR.MINOR.PATCH[-prerelease])."
        )
    core = (int(m.group(1)), int(m.group(2)), int(m.group(3)))
    return core, m.group(4)


def parse_existing_stable_versions(tags: list[str]) -> list[tuple[int, int, int]]:
    """Extract stable (major, minor, patch) tuples from git/release tag names."""
    versions: list[tuple[int, int, int]] = []
    for raw in tags:
        m = STABLE_TAG_RE.fullmatch(raw.strip())
        if m:
            versions.append((int(m.group(1)), int(m.group(2)), int(m.group(3))))
    return versions


def list_git_tags(repo_dir: Path | None = None) -> list[str]:
    """Read `v*` git tags from the local repository."""
    result = subprocess.run(
        ["git", "tag", "--list", "v*"],
        cwd=str(repo_dir) if repo_dir else None,
        capture_output=True,
        text=True,
        check=True,
    )
    return [line.strip() for line in result.stdout.splitlines() if line.strip()]


def resolve_tags(
    image: str,
    version: str,
    existing_tags: list[str],
    *,
    namespace: str = "vuminkosimatibe",
    force_latest: bool = False,
) -> tuple[list[str], bool, str]:
    """Compute Docker image tags, whether `:latest` is included, and a reason string."""
    core, prerelease = parse_docker_semver(version)
    clean_version = version.strip()
    tags = [f"{namespace}/{image}:{clean_version}"]

    if prerelease is not None:
        return tags, False, "pre-release versions never receive :latest"

    stable_existing = parse_existing_stable_versions(existing_tags)
    highest = max(stable_existing) if stable_existing else None

    if force_latest:
        tags.append(f"{namespace}/{image}:latest")
        return tags, True, "explicitly requested via promote_latest"

    if highest is None or core >= highest:
        tags.append(f"{namespace}/{image}:latest")
        if highest is None:
            return tags, True, "first stable release"
        return tags, True, f"highest stable version (>= v{highest[0]}.{highest[1]}.{highest[2]})"

    return (
        tags,
        False,
        f"lower than existing stable tag v{highest[0]}.{highest[1]}.{highest[2]}",
    )


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Resolve Docker release image tags.")
    ap.add_argument("--image", required=True, help="Image repository name (e.g. openconnect-worker-security)")
    ap.add_argument("--version", required=True, help="Docker-safe SemVer version")
    ap.add_argument("--namespace", default="vuminkosimatibe", help="Docker Hub namespace")
    ap.add_argument(
        "--existing-tag",
        action="append",
        default=[],
        help="Existing release tag (repeatable, e.g. v1.1.0)",
    )
    ap.add_argument(
        "--git-tags",
        action="store_true",
        help="Also read existing v* tags from git",
    )
    ap.add_argument(
        "--force-latest",
        action="store_true",
        help="Force :latest for a stable lower version (ignored for pre-releases)",
    )
    ap.add_argument(
        "--github-output",
        default=None,
        help="Optional GITHUB_OUTPUT file to append `tags` and `is_latest`",
    )
    args = ap.parse_args(argv)

    existing = list(args.existing_tag)
    if args.git_tags:
        existing.extend(list_git_tags())

    try:
        tags, is_latest, reason = resolve_tags(
            args.image,
            args.version,
            existing,
            namespace=args.namespace,
            force_latest=args.force_latest,
        )
    except ValueError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1

    print(f"Image tags: {', '.join(tags)} (latest={str(is_latest).lower()}; reason: {reason})")

    if args.github_output:
        delimiter = "IMAGETAGS_EOF"
        out_path = Path(args.github_output)
        with out_path.open("a", encoding="utf-8", newline="\n") as fh:
            fh.write(f"tags<<{delimiter}\n")
            for tag in tags:
                fh.write(f"{tag}\n")
            fh.write(f"{delimiter}\n")
            fh.write(f"is_latest={str(is_latest).lower()}\n")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
