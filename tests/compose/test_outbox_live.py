"""Opt-in integration test for real outbox retry and JetStream delivery."""

import json
import os
import subprocess
import time
import unittest
import uuid


@unittest.skipUnless(os.environ.get("OC_BETA_RUN_OUTBOX_INTEGRATION") == "1", "requires disposable Docker services")
class OutboxLiveTests(unittest.TestCase):
    def test_messaging_retry_then_delivery(self):
        base = "oc-outbox-test-" + uuid.uuid4().hex[:12]
        network, pg, broker, relay = (base + suffix for suffix in ("-net", "-pg", "-nats", "-relay"))
        app_image = os.environ.get("OC_BETA_TEST_APPLICATION_IMAGE", "openconnect-beta-app-validation:local")
        outbox_image = os.environ.get("OC_BETA_TEST_OUTBOX_IMAGE", "openconnect-beta-outbox-validation:local")
        password = "fixture-" + uuid.uuid4().hex
        started = []
        network_created = False

        def command(args, **kwargs):
            return subprocess.run(args, check=True, **kwargs)

        try:
            command(["docker", "image", "inspect", app_image, outbox_image], stdout=subprocess.DEVNULL)
            command(["docker", "network", "create", "--internal", network], stdout=subprocess.DEVNULL)
            network_created = True
            command(["docker", "run", "-d", "--rm", "--name", pg, "--network", network, "--network-alias", "postgres",
                     "-e", "POSTGRES_DB=oc_test", "-e", f"POSTGRES_PASSWORD={password}", "postgres:16-alpine"],
                    stdout=subprocess.DEVNULL)
            started.append(pg)
            command(["docker", "run", "-d", "--rm", "--name", broker, "--network", network, "--network-alias", "nats",
                     "nats:2.15.1-alpine3.22", "-js"], stdout=subprocess.DEVNULL)
            started.append(broker)
            for _ in range(60):
                ready = subprocess.run(["docker", "exec", pg, "pg_isready", "-U", "postgres", "-d", "oc_test"],
                                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                if ready.returncode == 0:
                    break
                time.sleep(0.5)
            else:
                self.fail("Disposable PostgreSQL did not become ready")

            connection = f"Host=postgres;Port=5432;Database=oc_test;Username=postgres;Password={password}"
            command(["docker", "run", "--rm", "--network", network, "-e", f"ConnectionStrings__Default={connection}",
                     "--entrypoint", "dotnet", app_image, "/app/OpenConnect.Docs.AssistantHost.dll", "--migrate-only"],
                    stdout=subprocess.DEVNULL)
            nats = ["docker", "run", "--rm", "--network", network, "--entrypoint", "nats", "natsio/nats-box:0.19.7",
                    "--server", "nats://nats:4222"]
            row, event = str(uuid.uuid4()), "msg-" + uuid.uuid4().hex
            subject = "oc.v1.messaging.durable.tenant-1.conv-1"
            payload = json.dumps({"schemaVersion": 1, "eventId": event, "type": "messaging.message.committed",
                                  "conversationId": "conv-1", "sequence": 1, "occurredAt": "2026-01-01T00:00:00Z",
                                  "payload": {"messageId": "fixture", "protocol": "v1", "epoch": 1,
                                              "ciphertext": "YQ==", "nonce": "Yg==", "authTag": "Yw==",
                                              "payloadDigestSha256": "0123456789abcdef" * 4}}, separators=(",", ":"))
            sql = (f'INSERT INTO openconnect."Outbox" ("Id","TenantScope","EventId","Subject","SanitizedPayload",'
                   f'"Status","FencingVersion","CreatedUtc","NextAttemptUtc","Attempts") VALUES '
                   f"('{row}','tenant-1','{event}','{subject}','{payload}','pending',0,now(),now(),0);")
            command(["docker", "exec", pg, "psql", "-U", "postgres", "-d", "oc_test", "-v", "ON_ERROR_STOP=1", "-c", sql],
                    stdout=subprocess.DEVNULL)
            command(["docker", "run", "-d", "--rm", "--name", relay, "--network", network,
                     "-e", "WorkerHosts__Outbox__TenantUlid=01ARZ3NDEKTSV4RRFFQ69G5FAV",
                     "-e", f"WorkerHosts__Outbox__ConnectionString={connection}",
                     "-e", "WorkerHosts__Outbox__NatsUrl=nats://nats:4222",
                     "-e", "WorkerHosts__Outbox__PollingInterval=00:00:00.5", outbox_image], stdout=subprocess.DEVNULL)
            started.append(relay)

            def state():
                query = f'''SELECT "Status" || ':' || "Attempts" FROM openconnect."Outbox" WHERE "Id"='{row}';'''
                result = command(["docker", "exec", pg, "psql", "-U", "postgres", "-d", "oc_test", "-tAc", query],
                                 capture_output=True, text=True)
                return result.stdout.strip()

            for _ in range(80):
                current = state()
                if current.startswith("pending:") and int(current.split(":")[1]) >= 1:
                    break
                self.assertFalse(current.startswith(("delivered:", "quarantined:")), current)
                time.sleep(0.5)
            else:
                self.fail("The failed publish did not remain pending for retry")
            command(nats + ["stream", "add", "OC_TEST", "--subjects", "oc.v1.messaging.durable.>", "--storage", "memory",
                            "--retention", "limits", "--defaults"], stdout=subprocess.DEVNULL)
            for _ in range(80):
                current = state()
                if current.startswith("delivered:"):
                    break
                self.assertFalse(current.startswith("quarantined:"), current)
                time.sleep(0.5)
            else:
                self.fail("The retry did not deliver the message")
            message = command(nats + ["stream", "get", "OC_TEST", "1"], capture_output=True, text=True)
            self.assertIn(event, message.stdout)
        finally:
            for container in reversed(started):
                subprocess.run(["docker", "stop", container], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            if network_created:
                subprocess.run(["docker", "network", "rm", network], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
