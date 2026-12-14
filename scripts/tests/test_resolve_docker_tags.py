import importlib.util
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).resolve().parents[2] / "build" / "scripts" / "resolve-docker-tags.py"
SPEC = importlib.util.spec_from_file_location("resolve_docker_tags", SCRIPT)
MOD = importlib.util.module_from_spec(SPEC)
assert SPEC.loader is not None
SPEC.loader.exec_module(MOD)


class ResolveDockerTagsTests(unittest.TestCase):
    def test_prerelease_never_receives_latest(self):
        tags, is_latest, reason = MOD.resolve_tags(
            "openconnect-worker-security",
            "1.2.0-rc.1",
            ["v1.0.0", "v1.1.0"],
        )
        self.assertEqual(tags, ["vuminkosimatibe/openconnect-worker-security:1.2.0-rc.1"])
        self.assertFalse(is_latest)
        self.assertIn("pre-release", reason)

    def test_prerelease_never_receives_latest_even_with_force_latest(self):
        tags, is_latest, _ = MOD.resolve_tags(
            "openconnect-worker-security",
            "1.0.0-ci.42",
            [],
            force_latest=True,
        )
        self.assertEqual(tags, ["vuminkosimatibe/openconnect-worker-security:1.0.0-ci.42"])
        self.assertFalse(is_latest)

    def test_stable_highest_receives_latest(self):
        tags, is_latest, _ = MOD.resolve_tags(
            "openconnect-worker-security",
            "1.2.0",
            ["v1.0.0", "v1.1.0", "v2.0.0-rc.1"],
        )
        self.assertEqual(
            tags,
            [
                "vuminkosimatibe/openconnect-worker-security:1.2.0",
                "vuminkosimatibe/openconnect-worker-security:latest",
            ],
        )
        self.assertTrue(is_latest)

    def test_stable_equal_to_highest_receives_latest(self):
        tags, is_latest, _ = MOD.resolve_tags(
            "openconnect-worker-security",
            "1.1.0",
            ["v1.0.0", "v1.1.0"],
        )
        self.assertTrue(is_latest)
        self.assertIn("vuminkosimatibe/openconnect-worker-security:latest", tags)

    def test_stable_first_release_receives_latest(self):
        tags, is_latest, _ = MOD.resolve_tags(
            "openconnect-worker-security",
            "1.0.0",
            [],
        )
        self.assertTrue(is_latest)
        self.assertEqual(len(tags), 2)

    def test_stable_lower_version_omits_latest(self):
        tags, is_latest, reason = MOD.resolve_tags(
            "openconnect-worker-security",
            "1.0.4",
            ["v1.0.3", "v1.1.0"],
        )
        self.assertEqual(tags, ["vuminkosimatibe/openconnect-worker-security:1.0.4"])
        self.assertFalse(is_latest)
        self.assertIn("1.1.0", reason)

    def test_stable_lower_version_with_force_latest_includes_latest(self):
        tags, is_latest, reason = MOD.resolve_tags(
            "openconnect-worker-security",
            "1.0.4",
            ["v1.0.3", "v1.1.0"],
            force_latest=True,
        )
        self.assertEqual(
            tags,
            [
                "vuminkosimatibe/openconnect-worker-security:1.0.4",
                "vuminkosimatibe/openconnect-worker-security:latest",
            ],
        )
        self.assertTrue(is_latest)
        self.assertIn("promote_latest", reason)

    def test_invalid_semver_with_build_metadata_fails(self):
        with self.assertRaises(ValueError):
            MOD.resolve_tags("openconnect-worker-security", "1.2.0+build.1", [])

    def test_cli_writes_github_output(self):
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp) / "github_output.txt"
            rc = MOD.main(
                [
                    "--image",
                    "openconnect-worker-security",
                    "--version",
                    "1.2.0-rc.1",
                    "--existing-tag",
                    "v1.1.0",
                    "--github-output",
                    str(out),
                ]
            )
            self.assertEqual(rc, 0)
            content = out.read_text(encoding="utf-8")
            self.assertIn("vuminkosimatibe/openconnect-worker-security:1.2.0-rc.1", content)
            self.assertNotIn(":latest", content)
            self.assertIn("is_latest=false", content)


if __name__ == "__main__":
    unittest.main()
