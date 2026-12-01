import json
import pathlib
import subprocess
import sys
import unittest

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[2] / "scripts"))
from kubernetes_self_healing import remediate


class HealingTests(unittest.TestCase):
    def setUp(self):
        self.calls = []
        self.pod = {"metadata": {"name": "api", "namespace": "demo", "uid": "u1",
                    "resourceVersion": "42", "labels": {"cloudhub.io/self-healing": "enabled"},
                    "ownerReferences": [{"kind": "ReplicaSet", "controller": True}]},
                    "status": {"phase": "Running", "conditions": [{"type": "Ready", "status": "False"}],
                    "containerStatuses": [{"restartCount": 5,
                    "state": {"waiting": {"reason": "CrashLoopBackOff"}}}]}}

    def runner(self, args, payload=None):
        self.calls.append((args, payload))
        return json.dumps(self.pod) if payload is None else "{}"

    def heal(self, uid=None):
        return remediate("dev", "demo", "api", uid, self.runner)

    def test_default_is_read_only(self):
        self.assertEqual(self.heal()["status"], "proposed")
        self.assertEqual(len(self.calls), 1)

    def test_approved_eviction_has_preconditions(self):
        self.assertEqual(self.heal("u1")["status"], "eviction_requested")
        args, payload = self.calls[-1]
        self.assertIn("/api/v1/namespaces/demo/pods/api/eviction", args)
        self.assertEqual(json.loads(payload)["deleteOptions"]["preconditions"],
                         {"uid": "u1", "resourceVersion": "42"})

    def test_stale_approval(self):
        self.assertEqual(self.heal("old")["status"], "blocked")
        self.assertEqual(len(self.calls), 1)

    def test_no_opt_in(self):
        self.pod["metadata"]["labels"] = {}
        self.assertEqual(self.heal("u1")["status"], "blocked")

    def test_healthy_pod(self):
        self.pod["status"]["conditions"][0]["status"] = "True"
        self.assertEqual(self.heal("u1")["status"], "blocked")

    def test_unmanaged_pod(self):
        self.pod["metadata"]["ownerReferences"] = []
        self.assertEqual(self.heal("u1")["status"], "blocked")

    def test_protected_namespace(self):
        with self.assertRaises(ValueError):
            remediate("dev", "kube-system", "api", "u1", self.runner)
        self.assertEqual(self.calls, [])

    def test_eviction_failure_no_fallback(self):
        def denied(args, payload=None):
            result = self.runner(args, payload)
            if payload is not None:
                raise subprocess.CalledProcessError(1, args)
            return result
        with self.assertRaises(subprocess.CalledProcessError):
            remediate("dev", "demo", "api", "u1", denied)
        self.assertEqual(len(self.calls), 2)


if __name__ == "__main__":
    unittest.main()
