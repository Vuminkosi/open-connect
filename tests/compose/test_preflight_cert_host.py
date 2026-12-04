import json
import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
PREFLIGHT = ROOT / "scripts/beta/preflight.sh"

CANONICAL_IMAGE_DIGESTS = {
    "OC_BETA_RELEASE_INFERENCE_IMAGE_DIGEST": "sha256:" + "1a2b3c4d" * 8,
    "OC_BETA_RELEASE_LIVEUI_IMAGE_DIGEST": "sha256:" + "5e6f7a8b" * 8,
    "OC_BETA_RELEASE_VOICE_IMAGE_DIGEST": "sha256:" + "9c0d1e2f" * 8,
}

VALID_INLINE_META_KEY = "meta-inline-key-0123456789"

REQUIRED_ENV = {
    "OC_BETA_PUBLIC_HOST": "beta.example.com",
    "OC_BETA_IMAGE_TAG": "local",
    "CLOUD_OIDC_AUTHORITY": "https://login.example.com/beta",
    "CLOUD_OIDC_CLIENT_ID": "openconnect-beta-client",
    "CLOUD_OIDC_CLIENT_SECRET": "oidc-client-secret-sentinel",
    "CLOUD_LIVEUI_MODEL_LICENSE_ACCEPTED": "true",
    "CLOUD_LIVEUI_MODEL_ARTIFACT_REVIEWED": "true",
    "OpenConnect__ApiKey": "meta-api-key-sentinel",
    **CANONICAL_IMAGE_DIGESTS,
}


def write_env(path: Path, values: dict) -> Path:
    lines = [f"{key}={value}" for key, value in values.items() if value is not None]
    path.write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")
    return path


class PreflightOperatorContractTests(unittest.TestCase):
    def _shell(self) -> str:
        sh = shutil.which("sh")
        if not sh:
            git = shutil.which("git")
            if git:
                candidate = Path(git).resolve().parent.parent / "bin" / "bash.exe"
                if candidate.is_file():
                    sh = str(candidate)
        if not sh:
            self.skipTest("A local POSIX shell is required")
        return sh

    def _run(self, env_file: Path, *args: str):
        return subprocess.run(
            [self._shell(), str(PREFLIGHT), "--env-file", str(env_file), *args],
            capture_output=True,
            text=True,
            timeout=30,
        )

    def _run_with(self, shell: str, env_file: Path, environment: dict | None = None):
        return subprocess.run(
            [shell, str(PREFLIGHT), "--env-file", str(env_file)],
            capture_output=True,
            text=True,
            timeout=30,
            env=environment,
        )

    def _dash(self) -> str | None:
        dash = shutil.which("dash")
        if dash:
            return dash
        # Git for Windows ships a genuine dash at usr/bin even though it is not on
        # PATH. That binary is real dash coverage; bash is never substituted for it.
        git = shutil.which("git")
        if git:
            git_root = Path(git).resolve().parent.parent
            for relative in ("usr/bin/dash.exe", "bin/dash.exe"):
                candidate = git_root / relative
                if candidate.is_file():
                    return str(candidate)
        return None

    def _dash_environment(self) -> dict:
        # dash.exe needs the MSYS coreutils (awk, grep, tr) reachable on PATH.
        environment = dict(os.environ)
        git = shutil.which("git")
        if git:
            git_root = Path(git).resolve().parent.parent
            extra = [str(git_root / "usr" / "bin"), str(git_root / "bin")]
            environment["PATH"] = os.pathsep.join(extra + [environment.get("PATH", "")])
        return environment

    def _compose_value(self, env_file: Path, name: str) -> str | None:
        docker = shutil.which("docker")
        if not docker:
            return None
        compose_file = env_file.parent / "compose.yaml"
        compose_file.write_text(
            "services:\n"
            "  probe:\n"
            "    image: busybox:latest\n"
            "    environment:\n"
            f"      {name}: ${{{name}-unset}}\n",
            encoding="utf-8",
            newline="\n",
        )
        result = subprocess.run(
            [docker, "compose", "--env-file", str(env_file), "-f", str(compose_file),
             "config", "--format", "json"],
            capture_output=True,
            text=True,
            timeout=60,
        )
        if result.returncode != 0:
            return None
        try:
            return json.loads(result.stdout)["services"]["probe"]["environment"][name]
        except (KeyError, ValueError):
            return None

    def test_minimal_production_contract_passes(self):
        with tempfile.TemporaryDirectory() as directory:
            env_file = write_env(Path(directory) / "environment", REQUIRED_ENV)
            result = self._run(env_file)
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
            self.assertIn("preflight: OK", result.stdout)
            self.assertNotIn("oidc-client-secret-sentinel", result.stdout + result.stderr)

    def test_public_host_must_be_a_dns_name(self):
        with tempfile.TemporaryDirectory() as directory:
            env_file = Path(directory) / "environment"
            for host in ("oc-beta.example.com", "beta.eu.example.co.uk"):
                write_env(env_file, dict(REQUIRED_ENV, OC_BETA_PUBLIC_HOST=host))
                result = self._run(env_file)
                self.assertEqual(0, result.returncode, (host, result.stdout + result.stderr))
            for host in ("https://beta.example.com", "203.0.113.10", "beta.example.com:443",
                         "beta.example.com/app", "localhost"):
                write_env(env_file, dict(REQUIRED_ENV, OC_BETA_PUBLIC_HOST=host))
                result = self._run(env_file)
                self.assertEqual(1, result.returncode, (host, result.stdout + result.stderr))
                self.assertIn("OC_BETA_PUBLIC_HOST must be a DNS name without a scheme, port, or path",
                              result.stderr)
                self.assertNotIn(host, result.stderr, (host, result.stderr))

    def test_each_required_value_has_an_actionable_failure(self):
        with tempfile.TemporaryDirectory() as directory:
            env_file = Path(directory) / "environment"
            for key in REQUIRED_ENV:
                values = dict(REQUIRED_ENV)
                values.pop(key)
                write_env(env_file, values)
                result = self._run(env_file)
                self.assertEqual(1, result.returncode, (key, result.stdout + result.stderr))
                self.assertIn(key, result.stderr, (key, result.stderr))
                if key == "OpenConnect__ApiKey":
                    self.assertIn("Set exactly one Meta credential source", result.stderr, (key, result.stderr))
                else:
                    self.assertIn("must be set", result.stderr, (key, result.stderr))
                self.assertNotIn("oidc-client-secret-sentinel", result.stderr)
                self.assertNotIn("meta-api-key-sentinel", result.stderr)

    def test_each_image_digest_is_required_and_actionable(self):
        with tempfile.TemporaryDirectory() as directory:
            env_file = Path(directory) / "environment"
            for key in CANONICAL_IMAGE_DIGESTS:
                values = dict(REQUIRED_ENV)
                del values[key]
                write_env(env_file, values)
                result = self._run(env_file)
                self.assertEqual(1, result.returncode, (key, result.stdout + result.stderr))
                self.assertIn(f"{key} must be set and non-empty", result.stderr, (key, result.stderr))
                for other, digest in CANONICAL_IMAGE_DIGESTS.items():
                    if other != key:
                        self.assertNotIn(digest, result.stdout + result.stderr, (key, other))

    def test_image_digest_format_is_canonical(self):
        key = "OC_BETA_RELEASE_INFERENCE_IMAGE_DIGEST"
        body = CANONICAL_IMAGE_DIGESTS[key][len("sha256:"):]
        invalid = {
            "uppercase hex": "sha256:" + body.upper(),
            "missing sha256 prefix": body,
            "63 hex characters": "sha256:" + body[:63],
            "65 hex characters": "sha256:" + body + "f",
            "non-hex characters": "sha256:" + body[:63] + "z",
        }
        with tempfile.TemporaryDirectory() as directory:
            env_file = Path(directory) / "environment"
            for case, value in invalid.items():
                write_env(env_file, {**REQUIRED_ENV, key: value})
                result = self._run(env_file)
                self.assertEqual(1, result.returncode, (case, result.stdout + result.stderr))
                self.assertIn(f"{key} must be a canonical sha256:<64 lowercase hex> digest",
                              result.stderr, (case, result.stderr))
                self.assertNotIn(value, result.stdout + result.stderr, (case, result.stdout + result.stderr))

    def test_every_image_digest_is_format_checked(self):
        with tempfile.TemporaryDirectory() as directory:
            env_file = Path(directory) / "environment"
            for key, canonical in CANONICAL_IMAGE_DIGESTS.items():
                value = "sha256:" + canonical[len("sha256:"):].upper()
                write_env(env_file, {**REQUIRED_ENV, key: value})
                result = self._run(env_file)
                self.assertEqual(1, result.returncode, (key, result.stdout + result.stderr))
                self.assertIn(f"{key} must be a canonical sha256:<64 lowercase hex> digest",
                              result.stderr, (key, result.stderr))
                self.assertNotIn(value, result.stdout + result.stderr, (key, result.stdout + result.stderr))

    def test_image_digest_must_not_be_all_zero(self):
        with tempfile.TemporaryDirectory() as directory:
            env_file = Path(directory) / "environment"
            all_zero = "sha256:" + "0" * 64
            for key in CANONICAL_IMAGE_DIGESTS:
                write_env(env_file, {**REQUIRED_ENV, key: all_zero})
                result = self._run(env_file)
                self.assertEqual(1, result.returncode, (key, result.stdout + result.stderr))
                self.assertIn(f"{key} must not be an all-zero digest", result.stderr, (key, result.stderr))
                self.assertNotIn(all_zero, result.stdout + result.stderr, (key, result.stdout + result.stderr))

    def test_liveui_acknowledgements_require_the_exact_literal_true(self):
        with tempfile.TemporaryDirectory() as directory:
            env_file = Path(directory) / "environment"
            for key in ("CLOUD_LIVEUI_MODEL_LICENSE_ACCEPTED",
                        "CLOUD_LIVEUI_MODEL_ARTIFACT_REVIEWED"):
                write_env(env_file, REQUIRED_ENV)
                self.assertEqual(0, self._run(env_file).returncode, key)
                for value in ("false", "True", "1", "yes", '" "'):
                    write_env(env_file, {**REQUIRED_ENV, key: value})
                    result = self._run(env_file)
                    self.assertEqual(1, result.returncode, (key, value, result.stdout + result.stderr))
                    self.assertIn(f"{key} must be exactly true", result.stderr, (key, value, result.stderr))
                write_env(env_file, {**REQUIRED_ENV, key: ""})
                result = self._run(env_file)
                self.assertEqual(1, result.returncode, (key, result.stdout + result.stderr))
                self.assertIn(f"{key} must be set to true", result.stderr, (key, result.stderr))

    def test_meta_inline_key_shape_is_printable_ascii(self):
        message = "OpenConnect__ApiKey must be a printable ASCII API key of 1 to 4096 characters"
        with tempfile.TemporaryDirectory() as directory:
            env_file = Path(directory) / "environment"
            key = "OpenConnect__ApiKey"

            # A valid unquoted key and the 4096-character upper bound pass.
            for value in (VALID_INLINE_META_KEY, "a" * 4096):
                write_env(env_file, {**REQUIRED_ENV, key: value})
                result = self._run(env_file)
                self.assertEqual(0, result.returncode, (len(value), result.stdout + result.stderr))

            # Quoted padding is preserved by Compose and must be rejected; tabs,
            # non-ASCII bytes, whitespace-only quoted values, and 4097 characters
            # are likewise outside the worker's printable-ASCII contract.
            for value in ('" abc "', '" "', "a\tb", "caf\u00e9-key", "a" * 4097):
                write_env(env_file, {**REQUIRED_ENV, key: value})
                result = self._run(env_file)
                self.assertEqual(1, result.returncode, (repr(value)[:12], result.stdout + result.stderr))
                self.assertIn(message, result.stderr, (repr(value)[:12], result.stderr))
                self.assertNotIn(value, result.stdout + result.stderr, (repr(value)[:12], result.stdout + result.stderr))

            # Unquoted surrounding whitespace follows Compose and is trimmed, so the
            # key stays valid; a whitespace-only value collapses to the no-source rule.
            write_env(env_file, {**REQUIRED_ENV, key: "  abc  "})
            result = self._run(env_file)
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
            write_env(env_file, {**REQUIRED_ENV, key: "   "})
            result = self._run(env_file)
            self.assertEqual(1, result.returncode, result.stdout + result.stderr)
            self.assertIn("Set exactly one Meta credential source", result.stderr)

    def test_valid_inline_meta_key_passes_under_sh(self):
        with tempfile.TemporaryDirectory() as directory:
            env_file = write_env(Path(directory) / "environment",
                                 {**REQUIRED_ENV, "OpenConnect__ApiKey": VALID_INLINE_META_KEY})
            result = self._run(env_file)
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)

    def test_valid_inline_meta_key_passes_under_dash(self):
        dash = self._dash()
        if not dash:
            self.skipTest(
                "dash is unavailable in this environment; POSIX dash portability for "
                "OpenConnect__ApiKey is NOT verified (bash is never substituted for dash)"
            )
        with tempfile.TemporaryDirectory() as directory:
            env_file = write_env(Path(directory) / "environment",
                                 {**REQUIRED_ENV, "OpenConnect__ApiKey": VALID_INLINE_META_KEY})
            result = self._run_with(dash, env_file, self._dash_environment())
            self.assertEqual(0, result.returncode, (dash, result.stdout + result.stderr))

    def test_leading_space_hash_value_agrees_with_compose(self):
        with tempfile.TemporaryDirectory() as directory:
            env_file = write_env(Path(directory) / "environment",
                                 {**REQUIRED_ENV, "OpenConnect__ApiKey": " #value"})
            result = self._run(env_file)
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
            composed = self._compose_value(env_file, "OpenConnect__ApiKey")
            if composed is not None:
                self.assertEqual("#value", composed,
                                 "preflight and Compose must agree that `KEY= #value` is `#value`")

    def test_secret_placeholder_and_strength_rules_do_not_leak_values(self):
        with tempfile.TemporaryDirectory() as directory:
            env_file = Path(directory) / "environment"
            for secret, expected in (
                ("changeme-oidc-secret", "contains a forbidden placeholder"),
                ("short", "must be at least 12 characters"),
            ):
                write_env(env_file, dict(REQUIRED_ENV, CLOUD_OIDC_CLIENT_SECRET=secret))
                result = self._run(env_file)
                self.assertEqual(1, result.returncode, (secret, result.stdout + result.stderr))
                self.assertIn("CLOUD_OIDC_CLIENT_SECRET (secret)", result.stderr)
                self.assertIn(expected, result.stderr)
                self.assertNotIn(secret, result.stderr)

    def test_optional_host_paths_may_be_omitted(self):
        with tempfile.TemporaryDirectory() as directory:
            env_file = write_env(Path(directory) / "environment", REQUIRED_ENV)
            result = self._run(env_file)
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
            self.assertIn("preflight: OK", result.stdout)

    def test_optional_edge_tls_directory_is_checked_only_when_set(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            env_file = root / "environment"
            write_env(env_file, REQUIRED_ENV)
            self.assertEqual(0, self._run(env_file).returncode, "the certificate import must stay optional")
            write_env(env_file, dict(REQUIRED_ENV, OC_BETA_EDGE_TLS_DIR="/dev/null"))
            self.assertEqual(0, self._run(env_file).returncode, "/dev/null disables the optional import")
            existing = root / "edge-tls"
            existing.mkdir()
            write_env(env_file, dict(REQUIRED_ENV, OC_BETA_EDGE_TLS_DIR=str(existing)))
            self.assertEqual(0, self._run(env_file).returncode)
            missing = root / "missing-edge-tls"
            write_env(env_file, dict(REQUIRED_ENV, OC_BETA_EDGE_TLS_DIR=str(missing)))
            result = self._run(env_file)
            self.assertEqual(1, result.returncode, result.stdout + result.stderr)
            self.assertIn("OC_BETA_EDGE_TLS_DIR must identify an existing directory when set", result.stderr)
            self.assertFalse(missing.exists(), "preflight must never create host paths")

    def test_cli_retains_argument_errors_and_the_skip_flag(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            sh = self._shell()
            missing_env = subprocess.run([sh, str(PREFLIGHT)], capture_output=True, text=True, timeout=30)
            self.assertEqual(2, missing_env.returncode, missing_env.stdout + missing_env.stderr)
            self.assertIn("--env-file", missing_env.stderr)

            env_file = write_env(root / "environment", REQUIRED_ENV)
            unknown = subprocess.run([sh, str(PREFLIGHT), "--env-file", str(env_file), "--unknown-flag"],
                                     capture_output=True, text=True, timeout=30)
            self.assertEqual(2, unknown.returncode, unknown.stdout + unknown.stderr)
            self.assertIn("unknown argument: --unknown-flag", unknown.stderr)

            # File checks are skippable, and the result must not claim deployment readiness.
            missing_dir = root / "missing-edge-tls"
            write_env(env_file, dict(REQUIRED_ENV, OC_BETA_EDGE_TLS_DIR=str(missing_dir)))
            skipped = subprocess.run(
                [sh, str(PREFLIGHT), "--env-file", str(env_file), "--skip-file-checks"],
                capture_output=True, text=True, timeout=30,
            )
            self.assertEqual(0, skipped.returncode, skipped.stdout + skipped.stderr)
            self.assertIn("file checks skipped", skipped.stdout)
            self.assertFalse(missing_dir.exists())


if __name__ == "__main__":
    unittest.main()
