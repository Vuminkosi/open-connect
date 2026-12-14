"""Opt-in test of broker initialization against disposable JetStream."""

import json
import os
from pathlib import Path
import subprocess
import time
import unittest
import uuid


@unittest.skipUnless(os.environ.get("OC_BETA_RUN_BROKER_INTEGRATION") == "1", "requires disposable Docker services")
class BrokerBootstrapLiveTests(unittest.TestCase):
    def test_repeat_startup_preserves_incompatible_existing_stream_and_message(self):
        broker = "oc-broker-test-" + uuid.uuid4().hex[:12]
        script = Path(__file__).resolve().parents[2] / "scripts" / "beta" / "bootstrap.sh"

        def run(args, **kwargs):
            return subprocess.run(args, check=True, **kwargs)

        try:
            run(["docker", "run", "-d", "--rm", "--name", broker, "nats:2.15.1-alpine3.22", "-js"],
                stdout=subprocess.DEVNULL)
            shared = ["docker", "run", "--rm", "--network", f"container:{broker}"]
            bootstrap = shared + ["-v", f"{script}:/bootstrap.sh:ro", "-e", "NATS_URL=nats://127.0.0.1:4222",
                                  "-e", "NATS_BOOTSTRAP_USER=fixture", "-e", "NATS_BOOTSTRAP_PASSWORD=fixture",
                                  "--entrypoint", "sh", "natsio/nats-box:0.19.7", "/bootstrap.sh", "--mode", "broker"]
            nats = shared + ["--entrypoint", "nats", "natsio/nats-box:0.19.7", "--server", "nats://127.0.0.1:4222"]
            for _ in range(30):
                if subprocess.run(nats + ["stream", "ls", "--json"], capture_output=True).returncode == 0:
                    break
                time.sleep(0.5)
            else:
                self.fail("Disposable JetStream did not become ready")
            run(bootstrap, capture_output=True)
            run(bootstrap, capture_output=True)
            run(nats + ["stream", "edit", "OC_NOTIFICATIONS", "--max-msgs", "123", "--force"], capture_output=True)
            run(nats + ["pub", "oc.v1.notifications.inapp", "fixture"], capture_output=True)
            rejected = subprocess.run(bootstrap, capture_output=True, text=True)
            self.assertNotEqual(0, rejected.returncode)
            self.assertIn("incompatible settings", rejected.stderr)
            info = run(nats + ["stream", "info", "OC_NOTIFICATIONS", "--json"], capture_output=True, text=True)
            state = json.loads(info.stdout)
            self.assertEqual(123, state["config"]["max_msgs"])
            self.assertEqual(1, state["state"]["messages"])
        finally:
            subprocess.run(["docker", "stop", broker], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
