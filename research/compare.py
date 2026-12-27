"""Compare trustworthy local builds using an isolated, disposable fixture. Python 3.10+."""
import argparse
import json
import os
from pathlib import Path
from queue import Queue, Empty
from statistics import median
import subprocess
import tempfile
import threading
from time import perf_counter


def fixture(root, count):
    root.mkdir()
    groups = [root / f"group-{n:02d}" for n in range(32)]
    for folder in groups:
        folder.mkdir()
    names = []
    for i in range(count):
        key = ("budget", "win", "预算", "other")[i % 4]
        ext = ("dll", "pdf", "txt")[i % 3]
        name = f"ffitem-{i:07d}-{key}.{ext}"
        (groups[i % len(groups)] / name).touch(exist_ok=False)
        names.append(name)
    return names


def cases(names):
    for q, offset in [("win", 0), ("预算", 0), ("ext:dll", 0),
                      ("ffitem-", 0), ("ffitem-", 10000), ("zerozxyz", 0)]:
        expected = [n for n in names if (n.endswith(".dll") if q == "ext:dll" else q in n)]
        yield q, offset, len(expected), expected[offset:offset + 100]


def run(exe, fmf, root, names, rounds):
    label = "fmf-core" if fmf else "FluentFind"
    local = root.parent / label
    local.mkdir()
    args = [str(exe.resolve())] + ([str(root)] if fmf else [])
    lines = Queue()
    started = perf_counter()
    proc = subprocess.Popen(args, cwd=local, env={**os.environ, "LOCALAPPDATA": str(local)},
                            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                            text=True, encoding="utf-8", errors="strict", bufsize=1)

    def reader():
        try:
            for line in proc.stdout:
                lines.put(line.rstrip("\r\n"))
        finally:
            lines.put(None)

    def send(data):
        text = data if isinstance(data, str) else json.dumps(data, ensure_ascii=False)
        proc.stdin.write(text + "\n")
        proc.stdin.flush()

    def receive(expected_id=None):
        while True:
            try:
                line = lines.get(timeout=60)
            except Empty:
                raise RuntimeError(f"{label} did not answer within 60s") from None
            if line is None:
                raise RuntimeError(f"{label} exited early, code {proc.poll()}")
            if fmf:
                return line.split("\t")
            msg = json.loads(line)
            if msg.get("type") == "error":
                raise RuntimeError(f"{label} returned error for request {expected_id}")
            if expected_id is None:
                if msg.get("type") == "status" and msg.get("state") == "ready":
                    return msg
            elif msg.get("type") == "results" and msg.get("id") == expected_id:
                return msg

    thread = threading.Thread(target=reader, daemon=True)
    thread.start()
    try:
        if fmf:
            files, errors, build_ms = receive()
            if int(files) != len(names) or int(errors):
                raise RuntimeError(f"{label} scan incomplete, files={files} errors={errors}")
        else:
            send({"cmd": "start", "roots": [str(root)], "rebuild": True})
            receive()
        ready = (perf_counter() - started) * 1000
        print(f"{label} ready_ms={ready:.2f}" + (f" scan_ms={build_ms}" if fmf else ""), flush=True)
        ident = 0
        passed = True
        for q, offset, total, expected in cases(names):
            timings = []
            counts = set()
            valid = True
            for attempt in range(rounds + 1):
                # First invocation warms query code. Time repeated requests end to end.
                ident += 1
                then = perf_counter()
                if fmf:
                    send(f"{q}\t{offset}\t100")
                    count, _, *actual = receive()
                    count = int(count)
                else:
                    send(dict(cmd="search", id=ident, q=q, kind="all", sort="name",
                              desc=False, case=False, path=False, regex=False, pinyin=False,
                              offset=offset, limit=100))
                    reply = receive(ident)
                    count = reply["total"]
                    actual = [item["name"] for item in reply["items"]]
                elapsed = (perf_counter() - then) * 1000
                counts.add(count)
                valid &= count == total and actual == expected
                if attempt:
                    timings.append(elapsed)
            passed &= valid
            print(f"{label} query={q} offset={offset} expected={total} counts={sorted(counts)} "
                  f"page_ok={valid} median_ms={median(timings):.3f}", flush=True)
        if not fmf:
            ident += 1
            send(dict(cmd="search", id=ident, q="ffitem-", kind="all", sort="name",
                      desc=False, case=False, path=False, regex=False, pinyin=False,
                      offset=0, limit=100))
            receive(ident)
            send(dict(cmd="page", id=ident, offset=10000, limit=100))
            page = receive(ident)
            valid = page["total"] == len(names) and page.get("offset") == 10000 and (
                [item["name"] for item in page["items"]] == names[10000:10100])
            passed &= valid
            print(f"{label} retained_page_ok={valid}")
        return passed
    finally:
        if proc.poll() is None:
            try:
                if not fmf:
                    send({"cmd": "quit"})
                proc.stdin.close()
                proc.wait(timeout=5)
            except (OSError, subprocess.TimeoutExpired):
                proc.kill()
                proc.wait()
        thread.join(timeout=2)
        proc.stdout.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--fmf", type=Path, help="local walk-compare.exe compiled from walk_probe.rs")
    parser.add_argument("--engine", type=Path, help="local fluentfind-engine.exe")
    parser.add_argument("--count", type=int, default=12000)
    parser.add_argument("--rounds", type=int, default=9)
    args = parser.parse_args()
    if not (args.fmf or args.engine) or not 10100 <= args.count <= 100000 or args.rounds < 1:
        parser.error("specify at least one trusted build, 10100..100000 files and rounds >= 1")
    if any(not p.is_file() for p in [args.engine, args.fmf] if p):
        parser.error("executable missing")
    with tempfile.TemporaryDirectory(prefix="FluentFind-lab-") as work:
        root = Path(work) / "synthetic"
        names = fixture(root, args.count)
        results = [run(p, mode, root, names, args.rounds)
                   for p, mode in [(args.fmf, True), (args.engine, False)] if p]
    return 0 if all(results) else 1


if __name__ == "__main__":
    raise SystemExit(main())

