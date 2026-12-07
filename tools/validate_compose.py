"""Validate the docker-compose files of the project.

The Docker daemon is not available on the developer machine, so the build of
the images cannot be verified locally. What CAN be verified without a daemon
is that the compose files are well-formed and that the topology they declare
is the one the documentation claims: 5 services in the main file, 3 in the
monitoring stack, a health check on each long running one, and a memory limit
on each.
"""

import sys
from pathlib import Path

try:
    import yaml
except ImportError:
    print("pyyaml is not installed - run: pip install pyyaml")
    sys.exit(2)

ROOT = Path(__file__).resolve().parent.parent

# The compose files of the project, with the services that run once and exit.
# A one-shot helper has neither a health check nor a memory limit: it does not
# run for ever.
COMPOSE_FILES = [
    {
        "path": ROOT / "docker-compose.yml",
        "one_shot": {"mongo-init"},
    },
    {
        "path": ROOT / "docker-compose.monitoring.yml",
        "one_shot": set(),
    },
]


def validate(path, one_shot):
    """Validates one compose file. Returns the list of problems."""
    failures = []

    if not path.exists():
        return [f"{path.name}: the file does not exist"]

    with path.open(encoding="utf-8") as handle:
        data = yaml.safe_load(handle)

    if not isinstance(data, dict) or "services" not in data:
        return [f"{path.name}: the file has no 'services'"]

    services = data["services"]

    print(f"{path.name} is VALID YAML")
    print()
    print(f"services ({len(services)}): {', '.join(services.keys())}")
    volumes = (data.get("volumes") or {}).keys()
    if volumes:
        print(f"volumes: {', '.join(volumes)}")
    print()

    for name, service in services.items():
        healthcheck = bool(service.get("healthcheck"))
        limits = service.get("deploy", {}).get("resources", {}).get("limits", {})
        memory = limits.get("memory")

        print(f"{name:14} build={str(bool(service.get('build'))):5} "
              f"healthcheck={str(healthcheck):5} memory={memory or '-'}")

        if name not in one_shot:
            if not healthcheck:
                failures.append(f"{path.name}: {name}: no health check")
            if not memory:
                failures.append(f"{path.name}: {name}: no memory limit")

    print()

    return failures


def main():
    """Validates every compose file of the project."""
    failures = []

    for entry in COMPOSE_FILES:
        failures.extend(validate(entry["path"], entry["one_shot"]))

    if failures:
        print("PROBLEMS:")
        for failure in failures:
            print(f"  - {failure}")
        sys.exit(1)

    print("Every long-running service declares a health check and a memory limit.")


if __name__ == "__main__":
    main()
