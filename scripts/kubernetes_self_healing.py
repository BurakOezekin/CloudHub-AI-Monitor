"""Opt-in, one-shot Kubernetes remediation using PDB-aware eviction."""
import argparse
import json
import re
import sys
from infrastructure_monitor import run, ERRORS

PROTECTED = {"default", "kube-system", "kube-public", "kube-node-lease"}
LABEL = "cloudhub.io/self-healing"


def eligible(pod, namespace):
    m = pod.get("metadata", {})
    s = pod.get("status", {})
    owners = [o for o in m.get("ownerReferences", []) if o.get("controller") is True]
    return (namespace not in PROTECTED and m.get("namespace") == namespace
            and bool(m.get("uid")) and bool(m.get("resourceVersion"))
            and not m.get("deletionTimestamp")
            and m.get("labels", {}).get(LABEL) == "enabled"
            and len(owners) == 1 and owners[0].get("kind") == "ReplicaSet"
            and s.get("phase") == "Running"
            and any(c.get("type") == "Ready" and c.get("status") == "False"
                    for c in s.get("conditions", []))
            and any(c.get("restartCount", 0) >= 5 and
                    c.get("state", {}).get("waiting", {}).get("reason") == "CrashLoopBackOff"
                    for c in s.get("containerStatuses", [])))


def remediate(context, namespace, name, approved_uid=None, runner=None):
    runner = runner or cli_runner
    if (not context or namespace in PROTECTED or
            not re.fullmatch(r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?", namespace)
            or not re.fullmatch(r"[a-z0-9](?:[a-z0-9.-]{0,251}[a-z0-9])?", name)):
        raise ValueError("Explicit non-protected namespace, context and pod required")
    cmd = ["kubectl", "--context=" + context, "--namespace=" + namespace,
           "--request-timeout=5s"]
    pod = json.loads(runner(cmd + ["get", "pod", name, "-o", "json"]))
    m = pod["metadata"]
    if m.get("name") != name or not eligible(pod, namespace):
        return {"status": "blocked", "pod": name}
    uid = m["uid"]
    if approved_uid is None:
        return {"status": "proposed", "pod": name, "uid": uid}
    if approved_uid != uid:
        return {"status": "blocked", "pod": name}
    # Kubernetes itself enforces PDBs atomically at eviction time.
    # No direct pod deletion or fallback is permitted.
    eviction = {"apiVersion": "policy/v1", "kind": "Eviction",
                "metadata": {"name": name, "namespace": namespace},
                "deleteOptions": {"preconditions": {"uid": uid,
                    "resourceVersion": m["resourceVersion"]}}}
    # Use raw API subresource with stdin, never a shell.
    runner(cmd + ["create", "--raw",
                  "/api/v1/namespaces/" + namespace + "/pods/" + name + "/eviction",
                  "-f", "-"], json.dumps(eviction))
    return {"status": "eviction_requested", "pod": name, "uid": uid}


def cli_runner(args, payload=None):
    if payload is None:
        return run(args)
    import subprocess
    return subprocess.run(args, input=payload, text=True, capture_output=True,
                          timeout=8, check=True).stdout


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--context", required=True)
    parser.add_argument("--namespace", required=True)
    parser.add_argument("--pod", required=True)
    parser.add_argument("--approve-uid")
    args = parser.parse_args()
    try:
        result = remediate(args.context, args.namespace, args.pod,
                           args.approve_uid, cli_runner)
        print(json.dumps(result))
        return 2 if result["status"] == "blocked" else 0
    except ERRORS:
        print("Remediation failed or outcome unknown; inspect pod before retrying.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
