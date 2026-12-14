#!/usr/bin/env python3
"""Render docs/compatibility/framework-matrix.md (CF-IMP-017).

Reads real project evidence from the tree (csproj TargetFramework(s),
falling back to Directory.Build.props) and an optional compatibility
manifest JSON (see build/compatibility-report.schema.json). Every cell the
evidence cannot yet prove is rendered as a `pending` placeholder that names
the blocking work (CF-IMP-003 multi-target layout), never as fabricated
PASS data.

Usage:
    python build/scripts/render-compatibility-matrix.py [--manifest FILE] [--out FILE]

Stdlib only (argparse, datetime, json, pathlib, re, xml.etree).
"""

from __future__ import annotations

import argparse
import datetime
import difflib
import json
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
DEFAULT_OUT = REPO / "docs" / "compatibility" / "framework-matrix.md"
TFMS = ("net8.0", "net9.0", "net10.0")
SCHEMA_VERSION = "openconnect.compatibility/v1"
NON_PACKAGE_SDKS = ("Microsoft.NET.Sdk.Worker", "Microsoft.NET.Sdk.Web")
GENERATED_LINE_RE = re.compile(r"^_Generated .* by `build/scripts/render-compatibility-matrix\.py`.*_$")


def expand_props(value: str, props: dict[str, str]) -> str:
    """Expand a single level of $(Prop) references (MSBuild-style)."""

    def repl(m: re.Match) -> str:
        return props.get(m.group(1), m.group(0))

    prev, cur = None, value
    while prev != cur:
        prev, cur = cur, re.sub(r"\$\(([^)]+)\)", repl, cur)
    return cur


def load_msbuild_props(repo_root: Path = REPO) -> dict[str, str]:
    """Read-only view of TFM-related MSBuild properties (owned by CF-IMP-003)."""
    props: dict[str, str] = {}
    for rel in ("build/supported-frameworks.props", "Directory.Build.props"):
        p = repo_root / rel
        if not p.is_file():
            continue
        try:
            root = ET.parse(p).getroot()
        except ET.ParseError:
            continue
        for pg in root.findall(".//PropertyGroup"):
            for child in pg:
                if (
                    child.tag
                    in (
                        "TargetFramework",
                        "TargetFrameworks",
                        "OpenConnectLibraryTargetFrameworks",
                    )
                    and child.text
                ):
                    props[child.tag] = child.text.strip()
    return props


def is_packable_library(csproj: Path) -> bool:
    """Return True iff the csproj represents a packable library (not IsPackable=false or an executable host)."""
    try:
        root = ET.parse(csproj).getroot()
    except ET.ParseError:
        return True
    sdk = (root.attrib.get("Sdk") or "").strip()
    if sdk in NON_PACKAGE_SDKS:
        return False
    is_packable = root.find(".//IsPackable")
    if is_packable is not None and (is_packable.text or "").strip().lower() == "false":
        return False
    output_type = root.find(".//OutputType")
    if output_type is not None and (output_type.text or "").strip().lower() in ("exe", "winexe"):
        return False
    return True


def read_tfms(csproj: Path, props: dict[str, str], inherited: list[str]) -> list[str]:
    try:
        root = ET.parse(csproj).getroot()
    except ET.ParseError:
        return list(inherited)
    for tag in ("TargetFrameworks", "TargetFramework"):
        el = root.find(f".//{tag}")
        if el is not None and el.text and el.text.strip():
            return [
                t.strip() for t in expand_props(el.text, props).split(";") if t.strip()
            ]
    return list(inherited)


def repo_default_tfms(repo_root: Path = REPO) -> list[str]:
    props = repo_root / "Directory.Build.props"
    if not props.is_file():
        return ["net8.0"]
    try:
        root = ET.parse(props).getroot()
    except ET.ParseError:
        return ["net8.0"]
    for tag in ("TargetFrameworks", "TargetFramework"):
        el = root.find(f".//{tag}")
        if el is not None and el.text and el.text.strip():
            return [t.strip() for t in el.text.split(";") if t.strip()]
    return ["net8.0"]


def package_id(csproj: Path) -> str:
    try:
        root = ET.parse(csproj).getroot()
        el = root.find(".//PackageId")
        if el is not None and el.text and el.text.strip():
            return el.text.strip()
    except ET.ParseError:
        pass
    return csproj.stem


def tests_supported_label(manifest_pkg: dict) -> str | None:
    """Return `supported (tests: Nx3)` iff all 3 TFMs show passed+skipped==total, failed==0."""
    suites = manifest_pkg.get("testSuites")
    if not isinstance(suites, dict):
        return None
    totals: list[int] = []
    for tfm in TFMS:
        entry = suites.get(tfm)
        if not isinstance(entry, dict):
            return None
        try:
            passed = int(entry.get("passed"))
            total = int(entry.get("total"))
        except (TypeError, ValueError):
            return None
        failed = entry.get("failed", 0)
        skipped = entry.get("skipped", 0)
        try:
            failed = int(failed)
            skipped = int(skipped)
        except (TypeError, ValueError):
            return None
        if total <= 0 or passed <= 0 or failed != 0:
            return None
        if passed + skipped != total:
            return None
        totals.append(total)
    if len(totals) != 3:
        return None
    if totals[0] == totals[1] == totals[2]:
        return f"supported (tests: {totals[0]}x3)"
    return f"supported (tests: {totals[0]}/{totals[1]}/{totals[2]})"


def strip_timestamp_lines(text: str) -> list[str]:
    """Normalize rendered markdown for drift comparison by ignoring the timestamp line."""
    return [
        "<GENERATED_TIMESTAMP>" if GENERATED_LINE_RE.match(line) else line
        for line in text.splitlines()
    ]


def render_matrix(
    repo_root: Path,
    manifest: dict,
    *,
    stamp: str | None = None,
) -> tuple[str, int]:
    """Render the framework compatibility matrix markdown and return (markdown, row_count)."""
    manifest_pkgs = {p.get("id", ""): p for p in manifest.get("packages", [])}

    inherited = repo_default_tfms(repo_root)
    props = load_msbuild_props(repo_root)
    projects = sorted((repo_root / "src").glob("*/*.csproj"))
    rows: list[tuple[str, dict[str, str], str]] = []
    for csproj in projects:
        if not is_packable_library(csproj):
            continue
        pid = package_id(csproj)
        tfms = read_tfms(csproj, props, inherited)
        cells: dict[str, str] = {}
        note = ""
        manifest_pkg = manifest_pkgs.get(pid, {})
        suite_label = tests_supported_label(manifest_pkg)
        for tfm in TFMS:
            if tfm in tfms:
                smoke = (manifest_pkg.get("consumerSmoke") or {}).get(tfm)
                if smoke == "pass":
                    cells[tfm] = "supported (consumer smoke: pass)"
                elif suite_label is not None:
                    cells[tfm] = suite_label
                else:
                    cells[tfm] = "targeted — evidence: pending (CF-IMP-003)"
            else:
                cells[tfm] = "not targeted"
        if len(tfms) == 1 and not tfms[0].startswith("net"):
            note = f"unresolved TFM expression ({tfms[0]}); needs manifest evidence"
        elif not any(t in TFMS for t in tfms):
            note = f"TFMs ({', '.join(tfms)}) outside net8/9/10 matrix scope"
        rows.append((pid, cells, note))

    if stamp is None:
        stamp = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%d %H:%M UTC")
    lines = [
        "# Framework Compatibility Matrix",
        "",
        f"_Generated {stamp} by `build/scripts/render-compatibility-matrix.py` "
        f"(schema `{SCHEMA_VERSION}`). Do not hand-edit cells; re-run the script. "
        "Cells marked `pending` are evidence placeholders, not results._",
        "",
        f"Repo default TFM(s) (Directory.Build.props): `{', '.join(inherited)}`.",
        "See `docs/compatibility/runtime-support-policy.md` for the support policy.",
        "",
        "| Package | net8.0 | net9.0 | net10.0 | Notes |",
        "|---|---|---|---|---|",
    ]
    for pid, cells, note in rows:
        lines.append(
            f"| `{pid}` | {cells['net8.0']} | {cells['net9.0']} | {cells['net10.0']} | {note} |"
        )
    lines += [
        "",
        "## Legend",
        "",
        "- `supported (consumer smoke: pass)` — manifest evidence (pack + per-TFM consumer run) recorded.",
        "- `supported (tests: Nx3)` — manifest `testSuites` evidence: per-TFM suite passed+skipped==total with 0 failed on all 3 TFMs (N per TFM). Consumer smoke keeps precedence where present.",
        "- `targeted — evidence: pending (CF-IMP-003)` — csproj targets the TFM but no CI evidence recorded yet.",
        "- `not targeted` — csproj does not list the TFM.",
        "",
    ]
    cross = manifest.get("crossTfm") if isinstance(manifest, dict) else None
    if isinstance(cross, dict):
        fwd = cross.get("forward", {})
        rev = cross.get("reverse", {})
        har = cross.get("harness", {})
        lines += [
            "## Cross-TFM client/host smoke",
            "",
            f"- forward: client `{fwd.get('clientTfm', '?')}` against host `{fwd.get('hostTfm', '?')}` → `{fwd.get('result', '?')}` (commit `{fwd.get('commit', '?')}`).",
            f"- reverse: client `{rev.get('clientTfm', '?')}` against host `{rev.get('hostTfm', '?')}` → `{rev.get('result', '?')}` (commit `{rev.get('commit', '?')}`).",
            f"- harness: `{har.get('script', '?')}` @ `{har.get('commit', '?')}` → `{har.get('result', '?')}`.",
            "",
        ]
    top_notes = manifest.get("notes") if isinstance(manifest, dict) else None
    if isinstance(top_notes, str) and top_notes.strip():
        lines += [
            "## Notes",
            "",
            top_notes.strip(),
            "",
        ]
    lines += [
        "## Open questions",
        "",
        "- Test-project partition per TFM is reconciled once CF-IMP-003 lands (see CF-IMP-017 handoff).",
        "- Nightly OS/RID matrix expansion is out of scope for CF-IMP-017.",
        "",
    ]
    return "\n".join(lines), len(rows)


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(
        description="Render the framework compatibility matrix."
    )
    ap.add_argument(
        "--manifest", default=None, help="Optional compatibility manifest JSON"
    )
    ap.add_argument("--out", default=str(DEFAULT_OUT), help="Markdown output path")
    ap.add_argument(
        "--repo-root", default=str(REPO), help="Repository root containing src/ and Directory.Build.props"
    )
    ap.add_argument(
        "--check",
        action="store_true",
        help="Verify --out matches the rendered matrix (ignoring the generated timestamp line) without writing.",
    )
    args = ap.parse_args(argv)

    manifest: dict = {}
    if args.manifest:
        manifest = json.loads(Path(args.manifest).read_text(encoding="utf-8"))
        if manifest.get("schemaVersion") != SCHEMA_VERSION:
            print(
                f"ERROR: manifest schemaVersion must be {SCHEMA_VERSION!r}",
                file=sys.stderr,
            )
            return 2

    repo_root = Path(args.repo_root).resolve()
    rendered, row_count = render_matrix(repo_root, manifest)
    out = Path(args.out)

    if args.check:
        if not out.is_file():
            print(f"ERROR: matrix file not found: {out}", file=sys.stderr)
            return 1
        committed = out.read_text(encoding="utf-8")
        expected_lines = strip_timestamp_lines(rendered)
        actual_lines = strip_timestamp_lines(committed)
        if actual_lines != expected_lines:
            diff = "\n".join(
                difflib.unified_diff(
                    actual_lines,
                    expected_lines,
                    fromfile=str(out),
                    tofile="rendered",
                    lineterm="",
                )
            )
            print(
                "ERROR: framework compatibility matrix is out of date. "
                "Re-run: python3 build/scripts/render-compatibility-matrix.py "
                "--manifest build/compatibility-manifest.json\n" + diff,
                file=sys.stderr,
            )
            return 1
        print(f"Compatibility matrix check PASSED ({row_count} package row(s)).")
        return 0

    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_text(rendered, encoding="utf-8")
    print(f"Wrote {out} ({row_count} package row(s)).")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
