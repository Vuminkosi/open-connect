import importlib.util
import json
from pathlib import Path
import subprocess
import sys
import tempfile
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

    def test_bundle_includes_the_operator_environment_template(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            compose = root / "compose.yml"
            compose.write_text(self.compose, encoding="utf-8")
            records = root / "records"
            records.mkdir()
            (records / "image.json").write_text(json.dumps(self.record), encoding="utf-8")
            template = root / "environment.example"
            template.write_text("OC_BETA_PUBLIC_HOST=\nOpenConnect__ApiKey=\nCLOUD_OPERATOR_SUBJECT=\n", encoding="utf-8")
            output = root / "bundle"
            subprocess.run([sys.executable, str(ROOT / "scripts/beta/render_release_bundle.py"), "--compose", str(compose),
                            "--records", str(records), "--environment-template", str(template), "--revision", self.revision,
                            "--output", str(output)], check=True, capture_output=True, text=True)
            self.assertEqual(template.read_text(encoding="utf-8"), (output / "env.beta-prod.example").read_text(encoding="utf-8"))
            self.assertTrue((output / "docker-compose-beta-prod.yml").is_file())
            self.assertTrue((output / "release-metadata.json").is_file())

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

    def test_catalog_is_bound_to_published_worker_digests(self):
        records = [self.record]
        compose = self.compose + "  catalog-manifest-init:\n    image: vuminkosimatibe/openconnect-docs:latest\n    environment:\n"
        for index, (marker, image) in enumerate(release.CATALOG_DIGESTS.items(), start=2):
            records.append(dict(self.record, name=image, digest="sha256:" + str(index) * 64))
            compose += f"      KEY{index}: {marker}\n"
            compose += f"  worker{index}:\n    image: vuminkosimatibe/{image}:latest\n"
        rendered, _ = release.render(compose, records, self.revision)
        for marker, image in release.CATALOG_DIGESTS.items():
            digest = next(record["digest"] for record in records if record["name"] == image)
            self.assertNotIn(marker, rendered)
            self.assertEqual(2, rendered.count(digest))
        with self.assertRaisesRegex(ValueError, "release_catalog_image_coverage_invalid"):
            release.render(compose.replace(next(iter(release.CATALOG_DIGESTS)), "missing"), records, self.revision)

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
