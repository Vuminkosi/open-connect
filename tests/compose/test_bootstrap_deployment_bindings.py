import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
import uuid
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts" / "beta"))
import bootstrap_deployment_bindings as bindings
import bootstrap_state


class DeploymentBindingTests(unittest.TestCase):
    def test_existing_deployment_ids_are_adopted_without_changing_installation_identity(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "state"
            bootstrap_state.initialize(root)
            identity_path = root / "state/identity.json"
            original = identity_path.read_bytes()
            existing = {name: str(uuid.uuid4()) for name in bindings.NAMES}
            self.assertEqual(existing, bindings.initialize(root, existing))
            self.assertEqual(original, identity_path.read_bytes())
            self.assertEqual(existing, bindings.initialize(root))
            with self.assertRaisesRegex(ValueError, "deployment_binding_conflict"):
                bindings.initialize(root, {"inference": str(uuid.uuid4())})
            self.assertEqual(existing, bindings.initialize(root))

    def test_fresh_bindings_are_distinct_and_stable(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "state"
            first = bindings.initialize(root)
            self.assertEqual(first, bindings.initialize(root))
            identity = json.loads((root / "state/identity.json").read_text(encoding="ascii"))
            self.assertEqual({name: identity[name] for name in bindings.NAMES}, first)
            self.assertEqual(len(bindings.NAMES), len(set(first.values())))
            if os.name != "nt":
                self.assertEqual(0o600, (root / "deployment-bindings.json").stat().st_mode & 0o777)

    def test_missing_or_corrupt_bindings_fail_closed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "state"
            first = bindings.initialize(root)
            path = root / "deployment-bindings.json"
            path.write_text('{"inference":"invalid","inference":"duplicate"}', encoding="ascii")
            with self.assertRaisesRegex(ValueError, "deployment_binding_invalid"):
                bindings.initialize(root)
            path.unlink()
            with self.assertRaisesRegex(ValueError, "deployment_binding_missing"):
                bindings.initialize(root)
            self.assertFalse(path.exists())
            self.assertTrue(first)

    def test_interrupted_publish_recovers_without_replacing_bindings(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "state"
            bootstrap_state.initialize(root)
            with patch.object(bindings, "_marker", side_effect=OSError("interrupted")):
                with self.assertRaises(OSError):
                    bindings.initialize(root)
            saved = (root / "deployment-bindings.json").read_bytes()
            result = bindings.initialize(root)
            self.assertEqual(saved, (root / "deployment-bindings.json").read_bytes())
            self.assertEqual(result, json.loads(saved))

    def test_duplicate_and_invalid_override_values_are_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "state"
            with self.assertRaisesRegex(ValueError, "deployment_binding_invalid"):
                bindings.initialize(root, {"inference": "not-a-uuid"})
            duplicated = str(uuid.uuid4())
            with self.assertRaisesRegex(ValueError, "deployment_binding_invalid"):
                bindings.initialize(root, {"inference": duplicated, "voice": duplicated})
            self.assertFalse((root / "deployment-bindings.json").exists())

    def test_concurrent_conflicting_imports_never_replace_the_winner(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / "state"
            candidates = [str(uuid.uuid4()), str(uuid.uuid4())]
            code = ("import sys; from pathlib import Path; import bootstrap_deployment_bindings as b; "
                    "b.initialize(Path(sys.argv[1]), {'inference': sys.argv[2]})")
            env = dict(os.environ, PYTHONPATH=str(Path(__file__).resolve().parents[2] / "scripts/beta"))
            processes = [subprocess.Popen([sys.executable, "-c", code, str(root), value], env=env,
                                          stdout=subprocess.PIPE, stderr=subprocess.PIPE) for value in candidates]
            for process in processes:
                process.communicate(timeout=30)
            self.assertEqual([0, 1], sorted(process.returncode for process in processes))
            result = bindings.initialize(root)
            self.assertIn(result["inference"], candidates)
            self.assertEqual(result, bindings.initialize(root))


if __name__ == "__main__":
    unittest.main()
