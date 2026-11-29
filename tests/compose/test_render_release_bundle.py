import importlib.util
from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("render_release_bundle", ROOT / "scripts/beta/render_release_bundle.py")
release = importlib.util.module_from_spec(spec)
spec.loader.exec_module(release)


class RenderReleaseBundleTests(unittest.TestCase):
    def setUp(self):
        self.revision = "a" * 40
        self.record = {"name": "openconnect-docs", "digest": "sha256:" + "1" * 64,
                       "revision": self.revision, "version": "1.2.9"}
        self.compose = "services:\n  docs:\n    image: vuminkosimatibe/openconnect-docs:latest\n"

    def test_pins_each_reference_and_records_provenance(self):
        compose = self.compose + "  init:\n    image: vuminkosimatibe/openconnect-docs:latest\n"
        rendered, metadata = release.render(compose, [self.record], self.revision)
        image = "docker.io/vuminkosimatibe/openconnect-docs:1.2.9@sha256:" + "1" * 64
        self.assertEqual(2, rendered.count(image))
        self.assertNotIn(":latest", rendered)
        self.assertEqual(self.revision, metadata["revision"])
        self.assertEqual(self.record["digest"], metadata["images"]["openconnect-docs"])

    def test_rejects_missing_mismatched_or_duplicate_provenance(self):
        invalid = [[], [dict(self.record, revision="b" * 40)], [dict(self.record, digest="sha256:" + "0" * 64)],
                   [self.record, self.record], [dict(self.record, name="openconnect-other")],
                   [dict(self.record, version="1.0.0+build")]]
        for records in invalid:
            with self.subTest(records=records), self.assertRaises(ValueError):
                release.render(self.compose, records, self.revision)
        with self.assertRaises(ValueError):
            release.render(self.compose + "    build: .\n", [self.record], self.revision)
        with self.assertRaises(ValueError):
            release.render(self.compose.replace(":latest", ":other"), [self.record], self.revision)
        with self.assertRaises(ValueError):
            release.render(self.compose + "  other:\n    image: ghcr.io/else/openconnect-other:latest\n",
                           [self.record], self.revision)

    def test_rejects_duplicate_json_fields(self):
        with self.assertRaisesRegex(ValueError, "release_record_invalid"):
            release.unique_object([("name", "one"), ("name", "two")])

    def test_release_workflow_collects_only_published_image_digests(self):
        workflow = (ROOT / ".github/workflows/docker_release.yml").read_text(encoding="utf-8")
        self.assertIn("IMAGE_DIGEST: ${{ steps.image-build.outputs.digest }}", workflow)
        self.assertIn("SOURCE_REVISION: ${{ github.sha }}", workflow)
        self.assertIn("pattern: image-digest-*", workflow)
        self.assertIn("--revision \"$GITHUB_SHA\"", workflow)
        self.assertIn("needs: build", workflow)
        self.assertIn("if: ${{ inputs.publish == true }}", workflow)


if __name__ == "__main__":
    unittest.main()
