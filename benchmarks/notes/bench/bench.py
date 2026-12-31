"""Benchmark harness for the Notes implementations (see ../SPEC.md §5 and README.md).

    python3 benchmarks/notes/bench/bench.py                       # all apps, all scenarios
    python3 benchmarks/notes/bench/bench.py --apps kern --scenarios health,public-list
    python3 benchmarks/notes/bench/bench.py --duration 30 --warmup 10 --concurrency 64

For every app it: recreates a CPU-pinned PostgreSQL container database, builds and migrates the app, starts it
pinned to its own cores, registers the benchmark user through the app's API, loads bench/seed.sql, signs in
(session cookie + bearer token), then drives each scenario with `oha` pinned to the load-generator cores while
sampling the server's CPU time and RSS and the database container's CPU time.
Raw oha JSON and a summary.json land in bench/results/<timestamp>/; report.py renders the markdown tables.
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import signal
import subprocess
import sys
import threading
import time
from dataclasses import dataclass, field
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
sys.path.insert(0, str(ROOT / "conformance"))
import conformance  # noqa: E402  (shared HTTP client)

APPS = {"kern": 5001, "laravel-go": 5002, "minimal-api": 5003}
PG_CONTAINER = "notes-bench-pg"
PG_PORT = 5433
BENCH_EMAIL = "bench@example.com"
BENCH_PASSWORD = "bench-password-123"  # Fixture for a throwaway local database, not a secret.
OHA = shutil.which("oha") or str(Path.home() / "bin" / "oha")
CLK_TCK = os.sysconf("SC_CLK_TCK")


@dataclass
class Scenario:
    name: str
    group: str
    method: str
    path: str
    auth: str = "anon"  # anon | session | bearer | guest
    body: str | None = None
    regex: bool = False
    uses_db: bool = True
    concurrency: int | None = None
    accept: str = "application/json"


SCENARIOS = [
    Scenario("health", "anonymous", "GET", "/api/health", uses_db=False),
    Scenario("public-list", "anonymous", "GET", "/api/public/notes"),
    Scenario("public-show", "anonymous", "GET", "/api/public/notes/[1-4][0-9]{3}", regex=True),
    Scenario("html-home", "anonymous", "GET", "/", auth="guest", accept="text/html"),
    Scenario("me-session", "session", "GET", "/api/me", auth="session"),
    Scenario("notes-list-session", "session", "GET", "/api/notes", auth="session"),
    Scenario("note-show-session", "session", "GET", "/api/notes/([1-9]|[1-4][0-9])", auth="session", regex=True),
    Scenario("me-bearer", "bearer", "GET", "/api/me", auth="bearer"),
    Scenario("notes-list-bearer", "bearer", "GET", "/api/notes", auth="bearer"),
    Scenario(
        "note-patch-session", "session", "PATCH", "/api/notes/([1-9]|[1-4][0-9])", auth="session", regex=True,
        body='{"body":"Updated during the benchmark."}',
    ),
    Scenario(
        "note-create-session", "session", "POST", "/api/notes", auth="session",
        body='{"title":"Benchmark note","body":"Created during the benchmark.","visibility":"private"}',
    ),
    Scenario(
        "login", "auth", "POST", "/api/login", auth="anon", concurrency=16,
        body=json.dumps({"email": BENCH_EMAIL, "password": BENCH_PASSWORD}),
    ),
]


@dataclass
class Config:
    app_cpus: str
    pg_cpus: str
    load_cpus: str
    nodb_load_cpus: str
    duration: int
    warmup: int
    concurrency: int
    out: Path
    skip_build: bool


@dataclass
class Sampler:
    pid: int
    pg_cgroup: Path | None
    peak_rss_kb: int = 0
    _stop: threading.Event = field(default_factory=threading.Event)
    _thread: threading.Thread | None = None

    def cpu_seconds(self) -> float:
        fields = Path(f"/proc/{self.pid}/stat").read_text().rsplit(")", 1)[1].split()
        return (int(fields[11]) + int(fields[12])) / CLK_TCK

    def pg_cpu_seconds(self) -> float | None:
        if self.pg_cgroup is None:
            return None
        for line in (self.pg_cgroup / "cpu.stat").read_text().splitlines():
            if line.startswith("usage_usec"):
                return int(line.split()[1]) / 1_000_000
        return None

    def rss_kb(self) -> int:
        for line in Path(f"/proc/{self.pid}/status").read_text().splitlines():
            if line.startswith("VmRSS:"):
                return int(line.split()[1])
        return 0

    def start(self) -> None:
        self.peak_rss_kb = self.rss_kb()
        self._stop.clear()
        self._thread = threading.Thread(target=self._run, daemon=True)
        self._thread.start()

    def _run(self) -> None:
        while not self._stop.wait(0.25):
            self.peak_rss_kb = max(self.peak_rss_kb, self.rss_kb())

    def stop(self) -> int:
        self._stop.set()
        if self._thread:
            self._thread.join()
        return self.peak_rss_kb


def run(cmd: list[str], **kw) -> subprocess.CompletedProcess:
    print("  $", " ".join(cmd), flush=True)
    return subprocess.run(cmd, check=True, **kw)


def psql(db: str, sql: str) -> str:
    result = subprocess.run(
        ["docker", "exec", "-i", PG_CONTAINER, "psql", "-U", "postgres", "-d", db, "-v", "ON_ERROR_STOP=1", "-Atq"],
        input=sql, text=True, capture_output=True, check=True,
    )
    return result.stdout.strip()


def ensure_postgres(cfg: Config) -> Path | None:
    running = subprocess.run(
        ["docker", "ps", "-q", "-f", f"name=^{PG_CONTAINER}$"], capture_output=True, text=True
    ).stdout.strip()
    if not running:
        subprocess.run(["docker", "rm", "-f", PG_CONTAINER], capture_output=True)
        run([
            "docker", "run", "-d", "--name", PG_CONTAINER, f"--cpuset-cpus={cfg.pg_cpus}", "-p", f"{PG_PORT}:5432",
            "-e", "POSTGRES_PASSWORD=postgres", "--shm-size=1g", "postgres:17",
            "-c", "max_connections=300", "-c", "shared_buffers=1GB", "-c", "effective_cache_size=2GB",
        ], stdout=subprocess.DEVNULL)
        for _ in range(60):
            if subprocess.run(["docker", "exec", PG_CONTAINER, "pg_isready", "-U", "postgres"],
                              capture_output=True).returncode == 0:
                break
            time.sleep(1)
        time.sleep(2)
    cid = subprocess.run(["docker", "inspect", "-f", "{{.Id}}", PG_CONTAINER],
                         capture_output=True, text=True).stdout.strip()
    for candidate in (Path(f"/sys/fs/cgroup/system.slice/docker-{cid}.scope"), Path(f"/sys/fs/cgroup/docker/{cid}")):
        if (candidate / "cpu.stat").exists():
            return candidate
    return None


def app_env(app: str, db: str) -> dict[str, str]:
    return os.environ | {
        "PG_HOST": "127.0.0.1", "PG_PORT": str(PG_PORT), "PG_USER": "postgres", "PG_PASSWORD": "postgres",
        "PG_DATABASE": db, "PORT": str(APPS[app]), "LOGIN_THROTTLE_PER_MINUTE": "100000000",
        "PATH": f"{Path.home()}/.dotnet:{Path.home()}/go127/go/bin:" + os.environ["PATH"],
        "DOTNET_ROOT": str(Path.home() / ".dotnet"), "GOTOOLCHAIN": "local", "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
    }


def wait_healthy(base: str, proc: subprocess.Popen, timeout: float = 90) -> float:
    started = time.monotonic()
    while time.monotonic() - started < timeout:
        if proc.poll() is not None:
            raise RuntimeError(f"server exited early with {proc.returncode}")
        try:
            if conformance.Client(base).get("/api/health").status == 200:
                return time.monotonic() - started
        except OSError:
            pass
        time.sleep(0.05)
    raise RuntimeError("server did not become healthy")


def headers_for(scenario: Scenario, sessions: dict[str, dict[str, str]], token: str) -> list[str]:
    headers = [f"Accept: {scenario.accept}", "Sec-Fetch-Site: same-origin"]
    jar = sessions.get(scenario.auth, {})
    if jar:
        headers.append("Cookie: " + "; ".join(f"{k}={v}" for k, v in jar.items()))
        if "XSRF-TOKEN" in jar:
            import urllib.parse
            headers.append("X-XSRF-TOKEN: " + urllib.parse.unquote(jar["XSRF-TOKEN"]))
    if scenario.auth == "bearer":
        headers.append(f"Authorization: Bearer {token}")
    return headers


def oha(cfg: Config, scenario: Scenario, base: str, headers: list[str], seconds: int, out: Path | None) -> dict:
    cpus = cfg.load_cpus if scenario.uses_db else cfg.nodb_load_cpus
    workers = len(cpus.split(","))
    cmd = [
        "taskset", "-c", cpus, OHA, "--no-tui", "--output-format", "json", "-z", f"{seconds}s",
        "-c", str(scenario.concurrency or cfg.concurrency), "-m", scenario.method,
        "--worker-threads", str(workers), "--disable-compression",
    ]
    for header in headers:
        cmd += ["-H", header]
    if scenario.body is not None:
        cmd += ["-T", "application/json", "-d", scenario.body]
    if scenario.regex:
        cmd.append("--rand-regex-url")
    cmd.append(base + scenario.path)
    result = subprocess.run(cmd, capture_output=True, text=True, check=True)
    if out:
        out.write_text(result.stdout)
    return json.loads(result.stdout)


def summarize(raw: dict, seconds: int) -> dict:
    statuses = {str(k): v for k, v in (raw.get("statusCodeDistribution") or {}).items()}
    total = sum(statuses.values())
    ok = sum(v for k, v in statuses.items() if k.startswith("2"))
    errors = sum(v for k, v in (raw.get("errorDistribution") or {}).items() if "deadline" not in k)
    pct = raw.get("latencyPercentiles") or {}
    summary = raw.get("summary") or {}
    return {
        "rps": ok / seconds,
        "requests": total,
        "non_2xx": total - ok,
        "transport_errors": errors,
        "statuses": statuses,
        "p50_ms": (pct.get("p50") or 0) * 1000,
        "p90_ms": (pct.get("p90") or 0) * 1000,
        "p99_ms": (pct.get("p99") or 0) * 1000,
        "avg_ms": (summary.get("average") or 0) * 1000,
    }


def prepare_app(app: str, cfg: Config) -> tuple[subprocess.Popen, dict, str]:
    db = f"notes_bench_{app.replace('-', '_')}"
    psql("postgres", f"DROP DATABASE IF EXISTS {db} WITH (FORCE);")
    psql("postgres", f"CREATE DATABASE {db};")
    env = app_env(app, db)
    app_dir = ROOT / app
    if not cfg.skip_build:
        run([str(app_dir / "build.sh")], env=env, stdout=subprocess.DEVNULL)
    run([str(app_dir / "migrate.sh")], env=env, stdout=subprocess.DEVNULL)
    log = open(cfg.out / f"{app}.server.log", "w")
    proc = subprocess.Popen(
        ["taskset", "-c", cfg.app_cpus, str(app_dir / "start.sh")], env=env, stdout=log, stderr=subprocess.STDOUT,
        start_new_session=True,
    )
    base = f"http://127.0.0.1:{APPS[app]}"
    startup = wait_healthy(base, proc)
    info = {"startup_seconds": startup, "database": db}

    client = conformance.Client(base)
    response = client.post("/api/register", {"name": "Bench User", "email": BENCH_EMAIL, "password": BENCH_PASSWORD})
    if response.status != 201:
        raise RuntimeError(f"register failed: {response.status} {response.text}")
    run(["docker", "cp", str(HERE / "seed.sql"), f"{PG_CONTAINER}:/tmp/seed.sql"], stdout=subprocess.DEVNULL)
    run(["docker", "exec", PG_CONTAINER, "psql", "-U", "postgres", "-d", db, "-q", "-f", "/tmp/seed.sql"],
        stdout=subprocess.DEVNULL)
    bench_range = psql(db, f"SELECT min(n.id) || ',' || max(n.id) FROM notes n JOIN users u ON u.id = n.user_id "
                           f"WHERE u.email = '{BENCH_EMAIL}';")
    if bench_range != "1,50":
        raise RuntimeError(f"unexpected benchmark note id range {bench_range!r}; database was not fresh")
    info["idle_rss_kb"] = Sampler(proc.pid, None).rss_kb()
    return proc, info, base


def sign_in(base: str) -> tuple[dict[str, dict[str, str]], str]:
    guest = conformance.Client(base)
    guest.get("/", headers={"Accept": "text/html"})
    session = conformance.Client(base)
    response = session.post("/api/login", {"email": BENCH_EMAIL, "password": BENCH_PASSWORD})
    if response.status != 200:
        raise RuntimeError(f"login failed: {response.status} {response.text}")
    issued = session.post("/api/tokens", {"name": "bench"})
    if issued.status != 201:
        raise RuntimeError(f"token failed: {issued.status} {issued.text}")
    return {"guest": dict(guest.cookies), "session": dict(session.cookies)}, issued.json()["token"]


def bench_app(app: str, cfg: Config, scenarios: list[Scenario], pg_cgroup: Path | None) -> dict:
    print(f"\n=== {app} ===", flush=True)
    proc, info, base = prepare_app(app, cfg)
    results: dict[str, dict] = {}
    try:
        sessions, token = sign_in(base)
        sampler = Sampler(proc.pid, pg_cgroup)
        for scenario in scenarios:
            headers = headers_for(scenario, sessions, token)
            print(f"  -> {scenario.name}", end=" ", flush=True)
            if cfg.warmup:
                oha(cfg, scenario, base, headers, cfg.warmup, None)
            cpu0, pg0 = sampler.cpu_seconds(), sampler.pg_cpu_seconds()
            sampler.start()
            raw = oha(cfg, scenario, base, headers, cfg.duration, cfg.out / f"{app}.{scenario.name}.json")
            peak = sampler.stop()
            cpu1, pg1 = sampler.cpu_seconds(), sampler.pg_cpu_seconds()
            summary = summarize(raw, cfg.duration)
            summary["app_cpu_cores"] = (cpu1 - cpu0) / cfg.duration
            summary["pg_cpu_cores"] = None if pg0 is None or pg1 is None else (pg1 - pg0) / cfg.duration
            summary["peak_rss_mb"] = peak / 1024
            summary["concurrency"] = scenario.concurrency or cfg.concurrency
            results[scenario.name] = summary
            print(f"{summary['rps']:.0f} rps  p50 {summary['p50_ms']:.2f} ms  p99 {summary['p99_ms']:.2f} ms  "
                  f"non2xx {summary['non_2xx']}  cpu {summary['app_cpu_cores']:.2f}  rss {summary['peak_rss_mb']:.0f} MB",
                  flush=True)
        info["final_rss_kb"] = sampler.rss_kb()
    finally:
        os.killpg(proc.pid, signal.SIGTERM)
        try:
            proc.wait(timeout=20)
        except subprocess.TimeoutExpired:
            os.killpg(proc.pid, signal.SIGKILL)
    return {"info": info, "scenarios": results}


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--apps", default=",".join(APPS))
    parser.add_argument("--scenarios", default="")
    parser.add_argument("--duration", type=int, default=20)
    parser.add_argument("--warmup", type=int, default=5)
    parser.add_argument("--concurrency", type=int, default=64)
    parser.add_argument("--app-cpus", default="0,1")
    parser.add_argument("--pg-cpus", default="2")
    parser.add_argument("--load-cpus", default="3")
    parser.add_argument("--nodb-load-cpus", default="2,3", help="load-generator cores for scenarios without DB work")
    parser.add_argument("--skip-build", action="store_true")
    parser.add_argument("--out", default="")
    args = parser.parse_args()

    out = Path(args.out) if args.out else HERE / "results" / time.strftime("%Y%m%d-%H%M%S")
    out.mkdir(parents=True, exist_ok=True)
    cfg = Config(args.app_cpus, args.pg_cpus, args.load_cpus, args.nodb_load_cpus, args.duration, args.warmup,
                 args.concurrency, out, args.skip_build)
    wanted = {s for s in args.scenarios.split(",") if s}
    scenarios = [s for s in SCENARIOS if not wanted or s.name in wanted]
    pg_cgroup = ensure_postgres(cfg)

    summary = {
        "config": {k: (str(v) if isinstance(v, Path) else v) for k, v in cfg.__dict__.items()},
        "machine": {"nproc": os.cpu_count(), "kernel": os.uname().release},
        "apps": {},
    }
    for app in [a for a in args.apps.split(",") if a]:
        summary["apps"][app] = bench_app(app, cfg, scenarios, pg_cgroup)
        (out / "summary.json").write_text(json.dumps(summary, indent=2))
    print(f"\nResults: {out / 'summary.json'}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
