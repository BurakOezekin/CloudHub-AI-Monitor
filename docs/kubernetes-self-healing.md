# Kubernetes self-healing (experimental)

Run locally with a trusted kubeconfig and a dedicated, namespace-scoped identity. Grant only `get` on pods and `create` on pods/eviction in the intended namespace. Do not grant pod deletion. Configure a PodDisruptionBudget for the workload; without one Kubernetes may allow disruption. Opt in using the pod template label `cloudhub.io/self-healing: enabled`.

Preview (read-only):

```sh
python scripts/kubernetes_self_healing.py --context dev --namespace demo --pod api-123
```

Review the proposed UID and diagnose the crash before explicitly approving:

```sh
python scripts/kubernetes_self_healing.py --context dev --namespace demo --pod api-123 --approve-uid <reviewed-uid>
```

Only one eviction is requested per invocation. Eligibility is rechecked and UID/resourceVersion preconditions protect against replacement or concurrent changes. Kubernetes enforces applicable disruption budgets. No automatic retries, direct deletion, or background loop. Default and Kubernetes system namespaces are blocked. Only opted-in ReplicaSet-controlled running, unready pods with at least five restarts and CrashLoopBackOff qualify. Eviction is not a fix for persistent configuration errors; inspect the replacement and logs manually. This CLI is separate from the read-only dashboard collector. No live cluster testing is included.

Tests: `python -m unittest discover -s tests/infrastructure -v`.
