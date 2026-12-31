"""Render a markdown comparison from one or more bench.py summary.json files.

    python3 benchmarks/notes/bench/report.py benchmarks/notes/bench/results/<run>/summary.json [more.json ...]

With several files (repeated rounds), each metric is the median across rounds.
"""

from __future__ import annotations

import json
import statistics
import sys
from pathlib import Path

ORDER = ["kern", "laravel-go", "minimal-api"]
LABELS = {"kern": "Kern", "laravel-go": "Laravel Go", "minimal-api": "Minimal API"}


def load(paths: list[str]) -> tuple[dict, list[dict]]:
    runs = [json.loads(Path(p).read_text()) for p in paths]
    return runs[0]["config"], runs


def median(runs: list[dict], app: str, scenario: str, key: str) -> float | None:
    values = [
        r["apps"][app]["scenarios"][scenario][key]
        for r in runs
        if app in r["apps"] and scenario in r["apps"][app]["scenarios"]
        and r["apps"][app]["scenarios"][scenario].get(key) is not None
    ]
    return statistics.median(values) if values else None


def fmt(value: float | None, digits: int = 0) -> str:
    return "—" if value is None else f"{value:,.{digits}f}"


def main() -> int:
    config, runs = load(sys.argv[1:])
    apps = [a for a in ORDER if any(a in r["apps"] for r in runs)]
    scenarios: list[str] = []
    for r in runs:
        for app in r["apps"].values():
            for name in app["scenarios"]:
                if name not in scenarios:
                    scenarios.append(name)

    print(f"Rounds: {len(runs)} · duration {config['duration']}s · warm-up {config['warmup']}s · "
          f"concurrency {config['concurrency']} · app CPUs {config['app_cpus']} · Postgres CPUs {config['pg_cpus']} · "
          f"load CPUs {config['load_cpus']} (no-DB scenarios: {config['nodb_load_cpus']})\n")

    print("### Throughput (requests/s, higher is better)\n")
    print("| Scenario | " + " | ".join(LABELS[a] for a in apps) + " | Kern vs Minimal API | Kern vs Laravel Go |")
    print("| --- | " + " | ".join("---:" for _ in apps) + " | ---: | ---: |")
    for s in scenarios:
        values = {a: median(runs, a, s, "rps") for a in apps}
        best = max((v for v in values.values() if v), default=None)
        cells = [("**" + fmt(v) + "**") if v and v == best else fmt(v) for v in values.values()]

        def ratio(a: str, b: str) -> str:
            if values.get(a) and values.get(b):
                return f"{values[a] / values[b]:.2f}×"
            return "—"

        print(f"| {s} | " + " | ".join(cells) + f" | {ratio('kern', 'minimal-api')} | {ratio('kern', 'laravel-go')} |")

    for title, key, digits in [
        ("Latency p50 (ms, lower is better)", "p50_ms", 2),
        ("Latency p99 (ms, lower is better)", "p99_ms", 2),
        ("App CPU used (cores, of 2 available)", "app_cpu_cores", 2),
        ("PostgreSQL CPU used (cores, of 1 available)", "pg_cpu_cores", 2),
        ("Peak server RSS (MB)", "peak_rss_mb", 0),
        ("Non-2xx responses", "non_2xx", 0),
    ]:
        print(f"\n### {title}\n")
        print("| Scenario | " + " | ".join(LABELS[a] for a in apps) + " |")
        print("| --- | " + " | ".join("---:" for _ in apps) + " |")
        for s in scenarios:
            print(f"| {s} | " + " | ".join(fmt(median(runs, a, s, key), digits) for a in apps) + " |")

    print("\n### Efficiency (requests per app-CPU-second, higher is better)\n")
    print("| Scenario | " + " | ".join(LABELS[a] for a in apps) + " |")
    print("| --- | " + " | ".join("---:" for _ in apps) + " |")
    for s in scenarios:
        cells = []
        for a in apps:
            rps, cpu = median(runs, a, s, "rps"), median(runs, a, s, "app_cpu_cores")
            cells.append(fmt(rps / cpu if rps and cpu else None))
        print(f"| {s} | " + " | ".join(cells) + " |")

    print("\n### Process\n")
    print("| Metric | " + " | ".join(LABELS[a] for a in apps) + " |")
    print("| --- | " + " | ".join("---:" for _ in apps) + " |")
    for label, key, scale, digits in [
        ("Startup to healthy (s)", "startup_seconds", 1, 2),
        ("Idle RSS after seed (MB)", "idle_rss_kb", 1 / 1024, 0),
        ("RSS after all scenarios (MB)", "final_rss_kb", 1 / 1024, 0),
    ]:
        cells = []
        for a in apps:
            values = [r["apps"][a]["info"].get(key) for r in runs if a in r["apps"]]
            values = [v for v in values if v is not None]
            cells.append(fmt(statistics.median(values) * scale, digits) if values else "—")
        print(f"| {label} | " + " | ".join(cells) + " |")
    return 0


if __name__ == "__main__":
    sys.exit(main())
