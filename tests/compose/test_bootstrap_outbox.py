import json
import os
from pathlib import Path
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts/beta"))
import bootstrap_outbox as outbox
import bootstrap_state


@unittest.skipUnless(os.name == "posix" and os.geteuid() == 0, "root-owned Linux volumes are required")
class BootstrapOutboxTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name) / "state"
        self.output = Path(self.temp.name) / "export"
        bootstrap_state.initialize(self.root)
        (self.root / "postgres-identity.json").write_text(json.dumps({"existingData": False}))
        (self.root / "postgres-identity.json").chmod(0o600)

    def tearDown(self):
        self.temp.cleanup()

    def test_fresh_identity_is_stable_and_conflicts_fail_closed(self):
        outbox.publish(self.root, self.output)
        first = (self.output / "tenant-ulid").read_text()
        self.assertTrue(outbox._valid(first))
        identity = json.loads((self.root / "state/identity.json").read_text())
        self.assertEqual(outbox._encode(identity["supervisor-tenant"]), first)
        outbox.publish(self.root, self.output)
        self.assertEqual(first, (self.output / "tenant-ulid").read_text())
        with self.assertRaisesRegex(ValueError, "outbox_identity_conflict"):
            outbox.publish(self.root, self.output, "01ARZ3NDEKTSV4RRFFQ69G5FAV")
        self.assertEqual(first, (self.output / "tenant-ulid").read_text())

    def test_existing_install_requires_original_id_and_preserves_it(self):
        (self.root / "state/outbox-generation-allowed").unlink()
        with self.assertRaisesRegex(ValueError, "outbox_legacy_identity_required"):
            outbox.publish(self.root, self.output)
        legacy = "01ARZ3NDEKTSV4RRFFQ69G5FAV"
        outbox.publish(self.root, self.output, legacy)
        outbox.publish(self.root, self.output)
        self.assertEqual(legacy, (self.output / "tenant-ulid").read_text())
        (self.root / "outbox-supervisor-ulid").unlink()
        (self.output / "tenant-ulid").unlink()
        with self.assertRaisesRegex(ValueError, "outbox_state_missing"):
            outbox.publish(self.root, self.output)

    def test_existing_database_cannot_generate_a_new_identity(self):
        (self.root / "postgres-identity.json").write_text(json.dumps({"existingData": True}))
        with self.assertRaisesRegex(ValueError, "outbox_legacy_identity_required"):
            outbox.publish(self.root, self.output)

    def test_reconciles_drifted_export(self):
        outbox.publish(self.root, self.output)
        expected = (self.output / "tenant-ulid").read_text()
        (self.output / "tenant-ulid").write_text("01ARZ3NDEKTSV4RRFFQ69G5FAV")
        outbox.publish(self.root, self.output)
        self.assertEqual(expected, (self.output / "tenant-ulid").read_text())


if __name__ == "__main__":
    unittest.main()
