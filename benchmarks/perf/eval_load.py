#!/usr/bin/env python3
"""Performance-track eval: gated load-harness runs on SQL Server and MySQL (see benchmarks/PERF-NOTES.md).

usage: eval_load.py <cwd> [runs=1] [providers=SQL Server,MySQL]
Builds benchmarks/Cronlyn.Benchmarks in <cwd> (Release), then for each round and provider waits for a quiet
machine (1-min load < 8 for 30 s, no foreign process >= 80% CPU), runs
`load provider=<p> nodes=4 workers=20 jobs=1500 ms=10`, and repeats a run during which a foreign process showed up.
Prints one line per run, then `score: <geometric mean of the per-provider medians of JobsPerSecond>`.
A run with Duplicates > 0 makes the whole eval invalid (score: 0). The harness's appends to
benchmarks/results/load.* are reverted, so the worktree stays clean.
"""
import json, math, os, statistics, subprocess, sys, tempfile, threading, time

cwd = os.path.abspath(sys.argv[1])
runs = int(sys.argv[2]) if len(sys.argv) > 2 else 1
providers = (sys.argv[3] if len(sys.argv) > 3 else "SQL Server,MySQL").split(",")
BIN = os.path.join(cwd, "benchmarks/Cronlyn.Benchmarks/bin/Release/net11.0/Cronlyn.Benchmarks")
RESULTS = os.path.join(cwd, "benchmarks/results")
IGNORE = ("Cronlyn.Benchmarks", "OrbStack", "vmgr", "com.apple.Virtualization", "Cronlyn.Chaos.Worker", "/ps", "/python")


def log(msg):
    print(msg, flush=True)


def foreign():
    """Foreign processes at >= 80% CPU, ignoring the benchmark, its children and the infrastructure."""
    out = subprocess.run(["ps", "-Ao", "pid=,ppid=,pcpu=,comm="], capture_output=True, text=True).stdout.splitlines()
    rows = [l.split(None, 3) for l in out if len(l.split(None, 3)) == 4]
    bench = {r[0] for r in rows if r[3].endswith("Cronlyn.Benchmarks")}
    me = str(os.getpid())
    return [f"{float(r[2]):.0f}% {os.path.basename(r[3])}" for r in rows
            if float(r[2]) >= 80 and r[1] not in bench and r[0] != me and not any(i in r[3] for i in IGNORE)]


def gate():
    quiet, n = 0, 0
    while quiet < 30:
        l, f = os.getloadavg()[0], foreign()
        quiet = quiet + 3 if l < 8 and not f else 0
        if quiet == 0 and n % 20 == 0:
            log(f"  gate: load {l:.2f}, foreign: {', '.join(f) or '-'}; waiting")
        n += 1
        time.sleep(3)


def run_once(provider):
    for attempt in range(1, 8):
        gate()
        before = open(os.path.join(RESULTS, "load.jsonl")).read().count("\n")
        seen, stop = set(), threading.Event()

        def sample():
            while not stop.is_set():
                seen.update(foreign()); time.sleep(2)

        t = threading.Thread(target=sample); t.start()
        p = subprocess.run([BIN, "load", f"provider={provider}", "nodes=4", "workers=20", "jobs=1500", "ms=10", "label=arbor"],
                           cwd=cwd, capture_output=True, text=True)
        stop.set(); t.join()
        lines = open(os.path.join(RESULTS, "load.jsonl")).read().splitlines()
        if p.returncode != 0 or len(lines) <= before:
            log(f"  {provider}: harness failed (rc={p.returncode}): {(p.stdout + p.stderr)[-600:]}")
            return None
        r = json.loads(lines[-1])
        if seen:
            log(f"  {provider}: excluded (foreign during run: {', '.join(sorted(seen))}), attempt {attempt}")
            continue
        return r
    log(f"  {provider}: gave up after 7 excluded attempts")
    return None


LOCK = os.path.join(tempfile.gettempdir(), "cronlyn-perf-eval.lock")


def main():
    # One measurement at a time across executors: wait for the lock (mkdir is atomic).
    while True:
        try:
            os.mkdir(LOCK); break
        except FileExistsError:
            time.sleep(5)
    try:
        return measure()
    finally:
        os.rmdir(LOCK)


def measure():
    b = subprocess.run(["dotnet", "build", "benchmarks/Cronlyn.Benchmarks", "-c", "Release", "-nologo", "-v", "q"],
                       cwd=cwd, capture_output=True, text=True)
    if b.returncode != 0:
        log("build failed:\n" + b.stdout[-2000:])
        log("score: 0")
        return 1
    values, ok = {p: [] for p in providers}, True
    try:
        for rnd in range(1, runs + 1):
            for p in (providers if rnd % 2 else providers[::-1]):
                r = run_once(p)
                if r is None:
                    ok = False; break
                log(f"run {rnd} {p}: jobs/s={r['JobsPerSecond']} dup={r['Duplicates']} claimAvgMs={r['ClaimAvgMs']} claimP99Ms={r['ClaimP99Ms']} p50={r['LatencyP50Ms']}")
                if r["Duplicates"] > 0:
                    log(f"INVALID: {r['Duplicates']} duplicate starts on {p}"); ok = False; break
                values[p].append(r["JobsPerSecond"])
            if not ok:
                break
    finally:
        subprocess.run(["git", "checkout", "--", "benchmarks/results/load.jsonl", "benchmarks/results/load.md"], cwd=cwd)
    if not ok:
        log("score: 0"); return 1
    med = {p: statistics.median(v) for p, v in values.items()}
    for p, m in med.items():
        log(f"median {p}: {m}")
    log(f"score: {math.exp(sum(math.log(m) for m in med.values()) / len(med)):.1f}")
    return 0


sys.exit(main())
