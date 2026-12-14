import importlib.util
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).resolve().parents[2] / "build" / "scripts" / "verify-docker-release-matrix.py"
SPEC = importlib.util.spec_from_file_location("verify_docker_release_matrix", SCRIPT)
MOD = importlib.util.module_from_spec(SPEC)
assert SPEC.loader is not None
SPEC.loader.exec_module(MOD)


class VerifyDockerReleaseMatrixTests(unittest.TestCase):
    def _create_fixture_repo(self, root: Path, *, include_extra_worker: bool = False) -> None:
        wf_dir = root / ".github" / "workflows"
        wf_dir.mkdir(parents=True)
        (root / "workers" / "alpha").mkdir(parents=True)
        (root / "workers" / "alpha" / "Dockerfile").write_text("FROM scratch\n", encoding="utf-8")
        (root / "workers" / "excluded").mkdir(parents=True)
        (root / "workers" / "excluded" / "Dockerfile").write_text("FROM scratch\n", encoding="utf-8")
        if include_extra_worker:
            (root / "workers" / "untracked").mkdir(parents=True)
            (root / "workers" / "untracked" / "Dockerfile").write_text("FROM scratch\n", encoding="utf-8")

        (wf_dir / "docker_release.yml").write_text(
            "      matrix:\n"
            "        image:\n"
            "          - { name: openconnect-worker-alpha, context: workers/alpha, dockerfile: workers/alpha/Dockerfile }\n",
            encoding="utf-8",
        )
        (root / "docker-compose-beta-prod.yml").write_text(
            "services:\n"
            "  alpha:\n"
            "    image: vuminkosimatibe/openconnect-worker-alpha:latest\n",
            encoding="utf-8",
        )

    def test_passes_when_all_workers_are_in_matrix_or_excluded(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            self._create_fixture_repo(root)
            errors = MOD.verify_repository(
                root,
                excluded_worker_dockerfiles={"workers/excluded/Dockerfile": "local-only"},
            )
            self.assertEqual(errors, [])

    def test_fails_when_worker_dockerfile_is_uncovered(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            self._create_fixture_repo(root, include_extra_worker=True)
            errors = MOD.verify_repository(
                root,
                excluded_worker_dockerfiles={"workers/excluded/Dockerfile": "local-only"},
            )
            self.assertTrue(any("workers/untracked/Dockerfile" in e for e in errors), errors)

    def test_real_repository_passes(self):
        repo_root = Path(__file__).resolve().parents[2]
        errors = MOD.verify_repository(repo_root)
        self.assertEqual(errors, [])


if __name__ == "__main__":
    unittest.main()
