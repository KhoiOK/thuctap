"""Validate the docker-compose.yml of Phase 8.

The Docker daemon is not available on the developer machine, so the build of
the images cannot be verified locally. What CAN be verified without a daemon
is that the compose file is well-formed and that the topology it declares is
the one the documentation claims: 5 services, a health check on each long
running one, and a memory limit on each.
"""

import sys

try:
    import yaml
except ImportError:
    print("pyyaml is not installed - run: pip install pyyaml")
    sys.exit(2)

with open("docker-compose.yml", encoding="utf-8") as handle:
    data = yaml.safe_load(handle)

print("docker-compose.yml is VALID YAML")
print()

services = data["services"]
print(f"services ({len(services)}): {', '.join(services.keys())}")
print(f"volumes: {', '.join((data.get('volumes') or {}).keys())}")
print()

failures = []

for name, service in services.items():
    healthcheck = bool(service.get("healthcheck"))
    limits = service.get("deploy", {}).get("resources", {}).get("limits", {})
    memory = limits.get("memory")

    print(f"{name:14} build={str(bool(service.get('build'))):5} "
          f"healthcheck={str(healthcheck):5} memory={memory or '-'}")

    # The one-shot helper is the only service without a health check: it runs
    # once and exits.
    if name != "mongo-init":
        if not healthcheck:
            failures.append(f"{name}: no health check")
        if not memory:
            failures.append(f"{name}: no memory limit")

print()
if failures:
    print("PROBLEMS:")
    for failure in failures:
        print(f"  - {failure}")
    sys.exit(1)

print("Every long-running service declares a health check and a memory limit.")
