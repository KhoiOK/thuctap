#!/usr/bin/env python3
"""Validates the alerting rules of the project (F-05).

The rules are configuration, and configuration fails silently: a rule that
refers to a metric that does not exist never fires, and nobody notices until
the outage it was supposed to catch has passed.

So this validator does three things:

1. it parses the rules, the Prometheus configuration and the dashboard;
2. it extracts EVERY metric name that they mention, and checks that the
   application really exposes it - by reading the source of the metric
   registry, which is the single source of truth;
3. it checks the shape of the rules: every alert has a severity, a summary,
   a description and a runbook, and the alerts that must not fire on an idle
   system really carry the condition that prevents it.

It is run by the CI (the "quality" job) and it can be run locally:

    python tools/validate_alerts.py
"""

from __future__ import annotations

import json
import re
import sys
from pathlib import Path
from typing import Any, Dict, List, Set, Tuple

try:
    import yaml
except ImportError:  # pragma: no cover - the CI installs PyYAML
    print("PyYAML is not installed. Run: pip install pyyaml", file=sys.stderr)
    sys.exit(2)


ROOT = Path(__file__).resolve().parent.parent

ALERTS_FILE = ROOT / "deploy" / "prometheus" / "alerts.yml"
PROMETHEUS_FILE = ROOT / "deploy" / "prometheus" / "prometheus.yml"
ALERTMANAGER_FILE = ROOT / "deploy" / "prometheus" / "alertmanager.example.yml"
DASHBOARD_FILE = ROOT / "deploy" / "grafana" / "dashboards" / "user-management-api.json"

API_METRICS_SOURCE = ROOT / "SRC" / "UserManagement.Api" / "Observability" / "ApiMetrics.cs"
OCR_METRICS_SOURCE = ROOT / "services" / "paddleocr" / "app" / "metrics.py"

# The identifiers of PromQL that are not metric names.
PROMQL_FUNCTIONS = {
    "abs", "absent", "absent_over_time", "avg", "avg_over_time", "ceil",
    "changes", "clamp_max", "clamp_min", "count", "count_over_time",
    "day_of_month", "day_of_week", "days_in_month", "delta", "deriv",
    "exp", "floor", "histogram_quantile", "holt_winters", "hour",
    "idelta", "increase", "irate", "label_join", "label_replace",
    "last_over_time", "ln", "log10", "log2", "max", "max_over_time",
    "min", "min_over_time", "minute", "month", "offset", "predict_linear",
    "present_over_time", "quantile_over_time", "rate", "resets", "round",
    "scalar", "sort", "sort_desc", "sqrt", "stddev_over_time",
    "stdvar_over_time", "sum", "sum_over_time", "time", "timestamp",
    "vector", "year",
}

PROMQL_KEYWORDS = {
    "and", "or", "unless", "by", "without", "on", "ignoring",
    "group_left", "group_right", "bool", "offset",
}

# The label names of the expressions - never metric names.
LABEL_NAMES = {
    "method", "status", "route", "outcome", "policy", "le", "service", "tier",
    "stage", "side", "job", "instance", "command",
}

# The suffixes that the exposition format adds to a histogram. The metric that
# the rules mention is the base one: "api_request_duration_milliseconds_bucket"
# is the bucket series of "api_request_duration_milliseconds".
HISTOGRAM_SUFFIXES = ("_bucket", "_sum", "_count")


class ValidationError(Exception):
    """A problem that makes the alerting configuration invalid."""


def read_metric_names_from_csharp() -> Set[str]:
    """Reads the metric names out of the C# registry.

    The names are the string literals of the calls to ``Counter(``,
    ``Gauge(`` and ``Histogram(``. Reading the source is deliberate: the
    registry is the single source of truth, and a validator that kept its own
    list would drift from it.
    """
    if not API_METRICS_SOURCE.exists():
        raise ValidationError(f"The metric source {API_METRICS_SOURCE} does not exist.")

    text = API_METRICS_SOURCE.read_text(encoding="utf-8")

    names = set(re.findall(r'Registry\.\w+\(\s*"([a-zA-Z_:][a-zA-Z0-9_:]*)"', text))

    if not names:
        raise ValidationError("No metric name was found in the C# registry.")

    return names


def read_metric_names_from_python() -> Set[str]:
    """Reads the metric names out of the Python registry of the OCR service."""
    if not OCR_METRICS_SOURCE.exists():
        raise ValidationError(f"The metric source {OCR_METRICS_SOURCE} does not exist.")

    text = OCR_METRICS_SOURCE.read_text(encoding="utf-8")

    names = set(re.findall(r'REGISTRY\.\w+\(\s*\n?\s*"([a-zA-Z_:][a-zA-Z0-9_:]*)"', text))

    if not names:
        raise ValidationError("No metric name was found in the Python registry.")

    return names


def extract_metric_names(expression: str) -> Set[str]:
    """Extracts the metric names that a PromQL expression mentions.

    A metric name is an identifier that is NOT a function (it is followed by
    a parenthesis), NOT a keyword of the language and NOT a label name.
    """
    # The strings are removed first: an identifier inside a string is a value,
    # not a metric.
    stripped = re.sub(r'"[^"]*"', '""', expression)

    # The duration units of a range selector ("[5m]", "[30m]") are not metrics.
    # They are a number followed by a unit, and the unit is a single letter.
    stripped = re.sub(r"\b\d+(?:ms|s|m|h|d|w|y)\b", " ", stripped)

    # The identifiers are read with a scanner instead of a regex with a
    # backtracking look-behind: a look-behind of a variable width is not
    # allowed in Python, and the naive pattern cut the identifiers in the
    # middle ("rate" became "rat", "max" became "ma").
    names: Set[str] = set()

    for match in re.finditer(r"[a-zA-Z_:][a-zA-Z0-9_:]*", stripped):
        candidate = match.group(0)

        if candidate in PROMQL_FUNCTIONS or candidate in PROMQL_KEYWORDS:
            continue
        if candidate in LABEL_NAMES:
            continue

        # A function is an identifier that is IMMEDIATELY followed by a
        # parenthesis (no space between them is the PromQL convention).
        tail = stripped[match.end():]
        if tail.lstrip().startswith("("):
            continue

        # The series of a histogram are derived from the base metric.
        for suffix in HISTOGRAM_SUFFIXES:
            if candidate.endswith(suffix):
                candidate = candidate[: -len(suffix)]
                break

        names.add(candidate)

    return names


def load_yaml(path: Path) -> Any:
    """Reads a YAML file, with a readable error message."""
    if not path.exists():
        raise ValidationError(f"The file {path} does not exist.")

    try:
        return yaml.safe_load(path.read_text(encoding="utf-8"))
    except yaml.YAMLError as exc:
        raise ValidationError(f"{path.name} is not valid YAML: {exc}") from exc


def validate_alerts(known_metrics: Set[str]) -> Tuple[List[str], Set[str]]:
    """Validates the alerting rules.

    Returns the list of problems and the set of the names of the alerts.
    """
    problems: List[str] = []

    document = load_yaml(ALERTS_FILE)

    if not isinstance(document, dict) or "groups" not in document:
        raise ValidationError("The alerting rules must have a 'groups' key.")

    groups = document["groups"]
    if not isinstance(groups, list) or not groups:
        raise ValidationError("The alerting rules must hold at least one group.")

    seen: Set[str] = set()

    for group in groups:
        group_name = group.get("name", "<unnamed>")

        if "interval" not in group:
            problems.append(f"The group '{group_name}' has no evaluation interval.")

        for rule in group.get("rules", []):
            alert_name = rule.get("alert")
            expression = rule.get("expr", "")

            if not alert_name:
                problems.append(f"A rule of the group '{group_name}' has no name.")
                continue

            if alert_name in seen:
                problems.append(f"The alert '{alert_name}' is declared more than once.")
            seen.add(alert_name)

            for metric in sorted(extract_metric_names(expression)):
                if metric not in known_metrics:
                    problems.append(
                        f"The alert '{alert_name}' refers to the metric '{metric}', which "
                        f"the application does not expose. The rule would never fire."
                    )

            labels = rule.get("labels", {})
            annotations = rule.get("annotations", {})

            for label in ("severity", "service"):
                if not labels.get(label):
                    problems.append(f"The alert '{alert_name}' has no label '{label}'.")

            if labels.get("severity") not in {"critical", "warning", "info"}:
                problems.append(
                    f"The alert '{alert_name}' has an unknown severity "
                    f"'{labels.get('severity')}'. It must be critical, warning or info."
                )

            for annotation in ("summary", "description", "runbook"):
                if not annotations.get(annotation):
                    problems.append(f"The alert '{alert_name}' has no '{annotation}'.")

            if "for" not in rule:
                problems.append(
                    f"The alert '{alert_name}' has no 'for'. An alert without a 'for' "
                    f"fires on a single evaluation - a blip becomes a page."
                )

    problems.extend(validate_special_rules(document))

    return problems, seen


def validate_special_rules(document: Dict[str, Any]) -> List[str]:
    """Checks the rules whose PURPOSE is to not fire when they should not.

    These checks are the reason the validator exists: the conditions are the
    whole point of the rules, and a copy-paste error in them would page the
    on-call engineer every night.
    """
    problems: List[str] = []

    rules: Dict[str, Any] = {}
    for group in document.get("groups", []):
        for rule in group.get("rules", []):
            if rule.get("alert"):
                rules[rule["alert"]] = rule

    # --- the OCR rule must not fire on an idle system ---
    ocr = rules.get("OcrServiceDown")
    if ocr is None:
        problems.append("The alert 'OcrServiceDown' is missing.")
    else:
        expression = ocr.get("expr", "")
        if "api_business_requests_total" not in expression:
            problems.append(
                "The alert 'OcrServiceDown' must require the business traffic. Without that "
                "condition it fires on every idle night, and the on-call engineer learns to "
                "ignore it."
            )
        if "api_ocr_scans_total" not in expression:
            problems.append("The alert 'OcrServiceDown' must watch the OCR scans.")

    # --- the memory rule must use the RATIO, not an absolute number ---
    memory = rules.get("MemoryPressure")
    if memory is None:
        problems.append("The alert 'MemoryPressure' is missing.")
    else:
        expression = memory.get("expr", "")
        if "api_container_memory_usage_ratio" not in expression:
            problems.append(
                "The alert 'MemoryPressure' must compare the memory against the limit of the "
                "container (api_container_memory_usage_ratio), not against an absolute number "
                "of bytes: the limit differs between the development machine and the production."
            )

    # --- the pipeline rule must compare with the PAST ---
    stalled = rules.get("AuditPipelineStalled")
    if stalled is None:
        problems.append("The alert 'AuditPipelineStalled' is missing.")
    else:
        expression = stalled.get("expr", "")
        if "offset" not in expression:
            problems.append(
                "The alert 'AuditPipelineStalled' must compare the depth of the queue with its "
                "own value of the past (an 'offset'). A queue that is deep but draining is not "
                "a stall."
            )

    return problems


def validate_prometheus_config() -> List[str]:
    """Validates the Prometheus configuration."""
    problems: List[str] = []

    document = load_yaml(PROMETHEUS_FILE)

    scrapes = document.get("scrape_configs", [])
    if not scrapes:
        problems.append("The Prometheus configuration has no scrape configuration.")

    for scrape in scrapes:
        if not scrape.get("job_name"):
            problems.append("A scrape configuration has no job name.")

    if not document.get("rule_files"):
        problems.append(
            "The Prometheus configuration loads no rule file. The alerting rules would "
            "never be evaluated."
        )

    return problems


def validate_alertmanager_config(alert_names: Set[str]) -> List[str]:
    """Validates the Alertmanager configuration.

    The check that matters: every receiver the routes point at must EXIST. A
    route to a receiver that does not exist is silently ignored by the
    Alertmanager - the alerts are evaluated, they go through, and they reach
    nobody. The page is lost exactly when it was needed.
    """
    problems: List[str] = []

    if not ALERTMANAGER_FILE.exists():
        raise ValidationError(f"The Alertmanager configuration {ALERTMANAGER_FILE} does not exist.")

    document = load_yaml(ALERTMANAGER_FILE)

    receivers = document.get("receivers", [])
    if not receivers:
        problems.append("The Alertmanager configuration has no receiver.")

    receiver_names = {receiver.get("name") for receiver in receivers if receiver.get("name")}

    route = document.get("route", {})
    default_receiver = route.get("receiver")

    if not default_receiver:
        problems.append("The Alertmanager route has no default receiver.")
    elif default_receiver not in receiver_names:
        problems.append(
            f"The default receiver '{default_receiver}' does not exist. The alerts that "
            f"no other route matches would reach nobody."
        )

    for child in route.get("routes", []):
        receiver = child.get("receiver")

        if not receiver:
            problems.append("A route of the Alertmanager has no receiver.")
        elif receiver not in receiver_names:
            problems.append(
                f"The route to the receiver '{receiver}' points at a receiver that does "
                f"not exist. The Alertmanager ignores the route silently, so those alerts "
                f"would reach nobody."
            )

    # The inhibition rules must name alerts that exist too - an inhibition of
    # an alert that does not exist is a typo, not a rule.
    for inhibition in document.get("inhibit_rules", []):
        for matcher in inhibition.get("source_matchers", []) + inhibition.get("target_matchers", []):
            for name in extract_alert_names(matcher):
                if name not in alert_names:
                    problems.append(
                        f"The inhibition rule refers to the alert '{name}', which does not "
                        f"exist in the rule file."
                    )

    return problems


def extract_alert_names(matcher: str) -> Set[str]:
    """Extracts the alert names of an Alertmanager matcher.

    The matcher has two forms:
      - "alertname = MongoDbDown"
      - "alertname in (HighErrorRate, HighRequestLatency)"

    The key is always "alertname"; the VALUE is the name of the alert.
    """
    text = matcher.strip()

    if "=" not in text:
        return set()

    key, _, value = text.partition("=")
    key = key.strip()

    if key != "alertname":
        return set()

    value = value.strip()

    if value.startswith("(") and value.endswith(")"):
        value = value[1:-1]

    names = set()

    for part in value.split(","):
        name = part.strip()

        if name:
            names.add(name)

    return names


def validate_dashboard(known_metrics: Set[str]) -> List[str]:
    """Validates the Grafana dashboard.

    The check that matters: every metric the panels query must exist. A panel
    that queries a metric that does not exist shows an empty graph - and an
    empty graph is indistinguishable from a healthy service.
    """
    problems: List[str] = []

    if not DASHBOARD_FILE.exists():
        raise ValidationError(f"The dashboard {DASHBOARD_FILE} does not exist.")

    try:
        document = json.loads(DASHBOARD_FILE.read_text(encoding="utf-8"))
    except json.JSONDecodeError as exc:
        raise ValidationError(f"The dashboard is not valid JSON: {exc}") from exc

    if not document.get("title"):
        problems.append("The dashboard has no title.")

    panels = document.get("panels", [])
    if not panels:
        problems.append("The dashboard has no panel.")

    for panel in panels:
        name = panel.get("title", "<untitled>")

        for target in panel.get("targets", []):
            for metric in sorted(extract_metric_names(target.get("expr", ""))):
                if metric not in known_metrics:
                    problems.append(
                        f"The panel '{name}' queries the metric '{metric}', which the "
                        f"application does not expose. The graph would stay empty."
                    )

    return problems


def main() -> int:
    """Runs every check and prints the result."""
    try:
        known_metrics = read_metric_names_from_csharp() | read_metric_names_from_python()
    except ValidationError as exc:
        print(f"::error::{exc}")
        return 1

    problems: List[str] = []

    try:
        alert_problems, alert_names = validate_alerts(known_metrics)
        problems.extend(alert_problems)
        problems.extend(validate_prometheus_config())
        problems.extend(validate_alertmanager_config(alert_names))
        problems.extend(validate_dashboard(known_metrics))
    except ValidationError as exc:
        print(f"::error::{exc}")
        return 1

    if problems:
        for problem in problems:
            print(f"::error::{problem}")
        print(f"The alerting configuration has {len(problems)} problem(s).")
        return 1

    print(
        f"The alerting configuration is valid "
        f"({len(known_metrics)} known metrics, {len(alert_names)} alerts)."
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
