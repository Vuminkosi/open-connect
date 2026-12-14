import importlib.util
import json
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).resolve().parents[2] / "build" / "scripts" / "render-compatibility-matrix.py"
SPEC = importlib.util.spec_from_file_location("render_compatibility_matrix", SCRIPT)
MOD = importlib.util.module_from_spec(SPEC)
assert SPEC.loader is not None
SPEC.loader.exec_module(MOD)


class RenderCompatibilityMatrixTests(unittest.TestCase):
    def _create_fixture_repo(self, root: Path) -> Path:
        (root / "build").mkdir(parents=True)
        (root / "build" / "supported-frameworks.props").write_text(
            "<Project><PropertyGroup>"
            "<OpenConnectLibraryTargetFrameworks>net8.0;net9.0;net10.0</OpenConnectLibraryTargetFrameworks>"
            "</PropertyGroup></Project>\n",
            encoding="utf-8",
        )
        (root / "Directory.Build.props").write_text(
            "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n",
            encoding="utf-8",
        )

        # 1. Packable library (with manifest evidence)
        lib_a = root / "src" / "OpenConnect.Alpha"
        lib_a.mkdir(parents=True)
        (lib_a / "OpenConnect.Alpha.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<TargetFrameworks>$(OpenConnectLibraryTargetFrameworks)</TargetFrameworks>"
            "</PropertyGroup></Project>\n",
            encoding="utf-8",
        )

        # 2. Packable library (no manifest evidence -> pending)
        lib_b = root / "src" / "OpenConnect.Beta"
        lib_b.mkdir(parents=True)
        (lib_b / "OpenConnect.Beta.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<TargetFrameworks>$(OpenConnectLibraryTargetFrameworks)</TargetFrameworks>"
            "</PropertyGroup></Project>\n",
            encoding="utf-8",
        )

        # 3. Non-packable CLI tool (IsPackable=false + OutputType=Exe) -> skipped
        tool = root / "src" / "OpenConnect.Tool"
        tool.mkdir(parents=True)
        (tool / "OpenConnect.Tool.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<OutputType>Exe</OutputType><IsPackable>false</IsPackable><TargetFramework>net8.0</TargetFramework>"
            "</PropertyGroup></Project>\n",
            encoding="utf-8",
        )

        # 4. Worker host executable (Microsoft.NET.Sdk.Worker) -> skipped
        host = root / "src" / "OpenConnect.WorkerHost"
        host.mkdir(parents=True)
        (host / "OpenConnect.WorkerHost.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk.Worker"><PropertyGroup>'
            "<TargetFramework>net10.0</TargetFramework>"
            "</PropertyGroup></Project>\n",
            encoding="utf-8",
        )

        manifest_path = root / "build" / "compatibility-manifest.json"
        manifest_path.write_text(
            json.dumps(
                {
                    "schemaVersion": "openconnect.compatibility/v1",
                    "packages": [
                        {
                            "id": "OpenConnect.Alpha",
                            "consumerSmoke": {"net8.0": "pass", "net9.0": "pass", "net10.0": "pass"},
                        }
                    ],
                }
            ),
            encoding="utf-8",
        )
        return manifest_path

    def test_skips_non_packable_and_hosts_and_marks_missing_evidence_pending(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            manifest_path = self._create_fixture_repo(root)
            out_path = root / "docs" / "compatibility" / "framework-matrix.md"
            rc = MOD.main(
                [
                    "--repo-root",
                    str(root),
                    "--manifest",
                    str(manifest_path),
                    "--out",
                    str(out_path),
                ]
            )
            self.assertEqual(rc, 0)
            content = out_path.read_text(encoding="utf-8")
            self.assertIn("Repo default TFM(s) (Directory.Build.props): `net10.0`.", content)
            self.assertIn("| `OpenConnect.Alpha` | supported (consumer smoke: pass) |", content)
            self.assertIn("| `OpenConnect.Beta` | targeted — evidence: pending (CF-IMP-003) |", content)
            self.assertNotIn("OpenConnect.Tool", content)
            self.assertNotIn("OpenConnect.WorkerHost", content)

            # --check succeeds even when the timestamp line differs
            modified_stamp = content.replace("Generated ", "Generated 2000-01-01 00:00 UTC // ")
            out_path.write_text(modified_stamp, encoding="utf-8")
            rc_check = MOD.main(
                [
                    "--repo-root",
                    str(root),
                    "--manifest",
                    str(manifest_path),
                    "--out",
                    str(out_path),
                    "--check",
                ]
            )
            self.assertEqual(rc_check, 0)

            # --check fails on substantive drift
            out_path.write_text(content.replace("OpenConnect.Beta", "OpenConnect.Drifted"), encoding="utf-8")
            rc_drift = MOD.main(
                [
                    "--repo-root",
                    str(root),
                    "--manifest",
                    str(manifest_path),
                    "--out",
                    str(out_path),
                    "--check",
                ]
            )
            self.assertEqual(rc_drift, 1)


if __name__ == "__main__":
    unittest.main()
