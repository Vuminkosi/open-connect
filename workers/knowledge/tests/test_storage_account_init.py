from types import SimpleNamespace
import json
from pathlib import Path

import pytest

from openconnect_knowledge import storage_account_init as init


def test_policy_limits_objects_to_the_two_document_prefixes():
    policy = init.policy_for(["quarantine-documents", "result-documents"])
    assert set(policy["Statement"][1]["Resource"]) == {
        "arn:aws:s3:::quarantine-documents/v1/tenants/*/documents/*",
        "arn:aws:s3:::result-documents/v1/tenants/*/documents/*",
    }
    assert all(not action.startswith("admin:") for statement in policy["Statement"] for action in statement["Action"])
    with pytest.raises(ValueError):
        init.policy_for(["same-bucket", "same-bucket"])
    with pytest.raises(ValueError):
        init.policy_for(["valid-bucket", "invalid/*"])


def test_attachment_policy_is_separate_and_limited_to_attachment_paths():
    policy = init.attachment_policy_for(["messaging-attachments"])
    assert policy["Statement"][0]["Resource"] == ["arn:aws:s3:::messaging-attachments"]
    assert "s3:ListBucket" in policy["Statement"][0]["Action"]
    assert policy["Statement"][1]["Resource"] == [
        "arn:aws:s3:::messaging-attachments/v1/tenants/*/applications/*/attachments/*"]
    assert all(not action.startswith("admin:") for statement in policy["Statement"] for action in statement["Action"])
    for invalid in ([], ["one-bucket", "other-bucket"], ["invalid/*"]):
        with pytest.raises(ValueError):
            init.attachment_policy_for(invalid)


def test_attachment_identity_requires_exact_policy_without_modifying_document_policy(monkeypatch):
    buckets = ["messaging-attachments"]
    expected = init.attachment_policy_for(buckets)
    calls = []

    class Client:
        def __init__(self, endpoint, *, access_key, secret_key, secure, http_client):
            self.access_key = access_key

        def get_bucket_versioning(self, bucket):
            calls.append((self.access_key, bucket))
            return SimpleNamespace(status="Enabled")

    monkeypatch.setattr(init, "Minio", Client)
    monkeypatch.setattr(init, "storage_pool", lambda **kwargs: object())
    monkeypatch.setattr(init, "ensure_bucket", lambda client, bucket: None)
    monkeypatch.setattr(init, "_mc", lambda args, env: ([{"status": "success", "accessKey": "attachment-user"}]
        if "ls" in args else [{"status": "success", "accessKey": "attachment-user", "parentUser": "root-user",
                               "accountStatus": "on", "policy": expected}]))
    init.initialize("worker-tls:9443", "/ca.pem", "root-user", "root-secret", "attachment-user", "attachment-secret", buckets,
                    profile="attachments")
    assert calls == [("attachment-user", "messaging-attachments")]
    with pytest.raises(ValueError, match="storage_identity_invalid"):
        init.initialize("worker-tls:9443", "/ca.pem", "root-user", "root-secret", "attachment-user", "attachment-secret", buckets,
                        profile="unknown")


def test_attachment_policy_upgrade_is_limited_to_the_exact_previous_policy(monkeypatch):
    buckets = ["messaging-attachments"]
    current = init.attachment_policy_for(buckets)
    legacy = init.attachment_policy_for(buckets)
    legacy["Statement"][0]["Action"].remove("s3:ListBucket")
    info = {"status": "success", "accessKey": "attachment-user", "parentUser": "root-user",
            "accountStatus": "on", "policy": legacy}
    edits = []

    class Client:
        def __init__(self, *args, **kwargs):
            pass

        def get_bucket_versioning(self, bucket):
            return SimpleNamespace(status="Enabled")

    def mc(args, env):
        if "ls" in args:
            return [{"status": "success", "accessKey": "attachment-user"}]
        if "edit" in args:
            edits.append(json.loads(Path(args[-1]).read_text(encoding="ascii")))
            info["policy"] = current
            return [{"status": "success"}]
        return [info]

    monkeypatch.setattr(init, "Minio", Client)
    monkeypatch.setattr(init, "storage_pool", lambda **kwargs: object())
    monkeypatch.setattr(init, "ensure_bucket", lambda client, bucket: None)
    monkeypatch.setattr(init, "_mc", mc)
    args = ("worker-tls:9443", "/ca.pem", "root-user", "root-secret", "attachment-user", "attachment-secret", buckets)
    init.initialize(*args, profile="attachments")
    init.initialize(*args, profile="attachments")
    assert edits == [current]
    info["policy"] = {"Version": "2012-10-17", "Statement": [{"Effect": "Allow", "Action": ["s3:*"], "Resource": ["*"]}]}
    with pytest.raises(ValueError, match="storage_account_policy_conflict"):
        init.initialize(*args, profile="attachments")
    assert edits == [current]


def test_existing_service_account_must_have_exact_scoped_policy(monkeypatch):
    buckets = ["quarantine-documents", "result-documents"]
    expected = init.policy_for(buckets)
    calls = []

    class Client:
        def __init__(self, endpoint, *, access_key, secret_key, secure, http_client):
            self.access_key = access_key

        def get_bucket_versioning(self, bucket):
            return SimpleNamespace(status="Enabled")

    monkeypatch.setattr(init, "Minio", Client)
    monkeypatch.setattr(init, "storage_pool", lambda **kwargs: object())
    monkeypatch.setattr(init, "ensure_bucket", lambda client, bucket: calls.append((client.access_key, bucket)))
    info = {"status": "success", "accessKey": "app-user", "parentUser": "root-user", "accountStatus": "on", "policy": expected}

    def mc(args, env):
        if "ls" in args:
            return [{"status": "success", "accessKey": "app-user"}]
        assert "info" in args
        return [info]

    monkeypatch.setattr(init, "_mc", mc)
    args = ("worker-tls:9443", "/ca.pem", "root-user", "root-secret", "app-user", "app-secret", buckets)
    init.initialize(*args)
    assert calls == [("root-user", buckets[0]), ("root-user", buckets[1])]
    info["policy"] = {"Version": "2012-10-17", "Statement": [{"Effect": "Allow", "Action": ["s3:*"], "Resource": ["*"]}]}
    with pytest.raises(ValueError, match="storage_account_policy_conflict"):
        init.initialize(*args)


def test_policy_parser_rejects_conditions_extra_actions_and_wildcards():
    value = init.policy_for(["quarantine-documents", "result-documents"])
    expected = init._canonical_policy(value)
    value["Statement"][0]["Condition"] = {"StringEquals": {"s3:prefix": "x"}}
    with pytest.raises(ValueError, match="storage_account_policy_conflict"):
        init._canonical_policy(value)
    value["Statement"][0]["Condition"] = {}
    value["Statement"][1]["Action"].append("s3:*")
    assert init._canonical_policy(value) != expected


def test_missing_service_account_is_created_with_inline_policy_then_verified(monkeypatch):
    buckets = ["quarantine-documents", "result-documents"]
    expected = init.policy_for(buckets)
    calls = []

    class Client:
        def __init__(self, endpoint, *, access_key, secret_key, secure, http_client):
            self.access_key = access_key

        def get_bucket_versioning(self, bucket):
            assert self.access_key == "app-user"
            calls.append(("verify", bucket))
            return SimpleNamespace(status="Enabled")

    monkeypatch.setattr(init, "Minio", Client)
    monkeypatch.setattr(init, "storage_pool", lambda **kwargs: object())
    monkeypatch.setattr(init, "ensure_bucket", lambda client, bucket: None)

    def mc(args, env):
        if "ls" in args:
            return []
        if "add" in args:
            assert json.loads(Path(args[args.index("--policy") + 1]).read_text(encoding="ascii")) == expected
            calls.append(("created", args[args.index("--access-key") + 1]))
            return [{"status": "success"}]
        return [{"status": "success", "accessKey": "app-user", "parentUser": "root-user",
                 "accountStatus": "on", "policy": expected}]

    monkeypatch.setattr(init, "_mc", mc)
    init.initialize("worker-tls:9443", "/ca.pem", "root-user", "root-secret", "app-user", "app-secret", buckets)
    assert calls == [("created", "app-user"), ("verify", buckets[0]), ("verify", buckets[1])]
