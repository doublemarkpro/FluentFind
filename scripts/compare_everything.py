"""Compare two local, already indexed filename search backends on Windows.

Only aggregate metrics leave this process. Never print result paths. The
snapshot mode opens an existing cache read-only. In live mode the engine
manages its normal index, and fixture tests use that same engine instance.
No Everything settings are changed.

python scripts/compare_everything.py --rounds 20 --changes 3
python scripts/compare_everything.py <engine.exe> --benchmark-ntfs-snapshot
python scripts/compare_everything.py <engine.exe> --live-ntfs --changes 5 --semantics
"""
from __future__ import annotations

import argparse
import ctypes as c
import contextlib
import json
import math
import os
from pathlib import Path
import queue
import statistics
import struct
import subprocess
import sys
import tempfile
import threading
import time
import uuid
from ctypes import wintypes as w

if sys.platform != "win32":
    raise SystemExit("Windows and a running Everything 1.4.1+ client are required.")

DEFAULT_EXE = Path(__file__).resolve().parents[1] / "artifacts/FluentFind/fluentfind-engine.exe"
user32 = c.WinDLL("user32", use_last_error=True)
kernel32 = c.WinDLL("kernel32", use_last_error=True)
pointer, integer, word = c.c_void_p, c.c_int, c.c_ssize_t
clock = time.perf_counter_ns


def api(dll, name, ret, *args):
    fn = getattr(dll, name)
    fn.argtypes, fn.restype = args, ret
    return fn


class CopyData(c.Structure):
    _fields_ = [("id", word), ("size", w.DWORD), ("address", pointer)]


find_window = api(user32, "FindWindowW", pointer, c.c_wchar_p, c.c_wchar_p)
create_window = api(user32, "CreateWindowExW", pointer, w.DWORD, c.c_wchar_p,
                    c.c_wchar_p, w.DWORD, integer, integer, integer, integer,
                    pointer, pointer, pointer, pointer)
subclass = api(user32, "SetWindowLongPtrW" if c.sizeof(pointer) == 8 else "SetWindowLongW",
               pointer, pointer, integer, pointer)
window_proc = c.WINFUNCTYPE(word, pointer, w.UINT, pointer, pointer)
forward = api(user32, "CallWindowProcW", word, pointer, pointer, w.UINT, pointer, pointer)
send = api(user32, "SendMessageTimeoutW", word, pointer, w.UINT, pointer, pointer,
           w.UINT, w.UINT, pointer)
peek = api(user32, "PeekMessageW", integer, pointer, pointer, w.UINT, w.UINT, w.UINT)
wait = api(user32, "MsgWaitForMultipleObjectsEx", w.DWORD, integer, pointer,
           w.DWORD, w.DWORD, w.DWORD)
destroy = api(user32, "DestroyWindow", integer, pointer)
get_pid = api(user32, "GetWindowThreadProcessId", w.DWORD, pointer, pointer)


class BenchmarkError(Exception):
    """Fixed messages only. Engine stderr and file names must stay private."""


def check(ok, reason):
    if not ok:
        raise BenchmarkError(reason)


def decode_list(data, offset, limit, order):
    """Everything LIST2 + requested flags 0x53. Decode every returned field."""
    total, count, start, fields, sort = struct.unpack_from("<5I", data)
    check(fields == 0x53 and order == sort and start == offset,
          "Everything returned different fields, offset or sort")
    check(count == min(limit, max(0, total-offset)), "Everything returned an incomplete page")
    rows = []
    for i in range(count):
        flags, pos = struct.unpack_from("<II", data, 20 + i*8)
        columns = []
        for _ in range(2):
            length, = struct.unpack_from("<I", data, pos)
            pos += 4
            columns.append(data[pos:pos+2*length].decode("utf-16-le", "surrogatepass"))
            pos += 2*length + 2
        size, modified = struct.unpack_from("<qQ", data, pos)
        rows.append((columns[0], columns[1], size, modified//10_000_000-11644473600,
                     bool(flags & 1)))
    return total, rows


class Everything:
    """Use the official WM_COPYDATA QUERY2W protocol with a message-only window."""

    def __enter__(self):
        self.target = find_window("EVERYTHING_TASKBAR_NOTIFICATION", None)
        check(self.target, "Everything default IPC instance is not running")
        pid = w.DWORD()
        get_pid(self.target, c.byref(pid))
        self.pid = pid.value
        self.window = create_window(0, "STATIC", "", 0, 0, 0, 0, 0, -3, None, None, None)
        check(self.window, "Could not create an IPC reply window")
        self.request_id, self.reply = 4000, None
        self.callback = window_proc(self.receive)
        self.previous = subclass(self.window, -4, c.cast(self.callback, pointer))
        check(self.previous, "Could not initialize IPC reply handler")
        return self

    def receive(self, hwnd, msg, wp, lp):
        if msg == 74 and lp:
            data = CopyData.from_address(lp)
            if data.id == self.request_id and 20 <= data.size <= 32*1024*1024:
                self.reply = c.string_at(data.address, data.size)
                return 1
            return 0
        return forward(self.previous, hwnd, msg, wp, lp)

    def query(self, q, offset=0, order=1, limit=100, page=False):
        self.reply = None
        self.request_id += 1
        # MATCHDIACRITICS: match literal accents like FluentFind. No path, regex,
        # whole-word or match-case flag. Fields are name, parent, size, modified.
        payload = struct.pack("<7I", self.window & 0xffffffff, self.request_id, 0x10,
                              offset, limit, 0x53, order) + (q+"\0").encode("utf-16-le")
        buffer = c.create_string_buffer(payload)
        packet = CopyData(18, len(payload), c.addressof(buffer))
        ok, msg = word(), w.MSG()
        sent = send(self.target, 74, self.window, c.byref(packet), 2, 10000, c.byref(ok))
        check(sent and ok.value, "Everything rejected or timed out on QUERY2W")
        deadline = time.monotonic()+15
        while self.reply is None:
            peek(c.byref(msg), self.window, 0, 0, 1)
            if self.reply is None:
                check(time.monotonic() < deadline, "Everything reply timed out")
                wait(0, None, 100, 64, 4)
        return decode_list(self.reply, offset, limit, order)

    def __exit__(self, *_):
        subclass(self.window, -4, self.previous)
        destroy(self.window)
        self.callback = None


class Fluent:
    """Use exactly one subprocess. The full index is opened snapshot-only."""

    def __init__(self, exe, snapshot_flag, fixture=None):
        self.exe, self.flag, self.fixture = exe, snapshot_flag, fixture
        self.events = queue.Queue()
        self.request_id = 0

    def receive(self):
        # Decode under the timer so stdio costs include the entire JSON payload.
        try:
            for line in self.process.stdout:
                self.events.put(json.loads(line))
        finally:
            self.events.put(None)

    def write(self, data):
        self.process.stdin.write(json.dumps(data, separators=(",", ":")).encode()+b"\n")
        self.process.stdin.flush()

    def next(self, timeout):
        try:
            event = self.events.get(timeout=timeout)
        except queue.Empty:
            raise BenchmarkError("FluentFind response timed out") from None
        check(event is not None, "FluentFind stopped unexpectedly")
        check(event["type"] != "error", "FluentFind: " + event.get("message","unknown error"))
        return event

    def __enter__(self):
        args, roots, env = [str(self.exe)], [], os.environ.copy()
        live = self.flag == "--live-ntfs"
        if live:
            args.append("--require-ntfs")
        elif self.fixture is None:
            args.append(self.flag)
        elif self.fixture is not None:
            roots = [str(self.fixture)]
            # Keep the fixture's temporary cache out of the user's profile.
            env["LOCALAPPDATA"] = str(self.fixture.parent / "isolated-cache")
        t = clock()
        self.process = subprocess.Popen(args, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                        stderr=subprocess.DEVNULL, env=env,
                                        creationflags=subprocess.CREATE_NO_WINDOW)
        self.pid = self.process.pid
        self.reader = threading.Thread(target=self.receive, daemon=True)
        self.reader.start()
        try:
            request = dict(cmd="start", roots=roots, rebuild=self.fixture is not None)
            if live:
                request["ntfs"] = True
            self.write(request)
            while True:
                msg = self.next(300 if live else 120)
                if live and msg.get("type") in ("status","warning"):
                    print(json.dumps(msg, ensure_ascii=True), file=sys.stderr, flush=True)
                if msg.get("type") == "status" and msg.get("state") == "ready":
                    check(not live or msg.get("mode") in ("mft","usn","enum"),
                          "Live NTFS test refused: ready status did not confirm NTFS")
                    self.status = msg
                    self.count = msg["count"]
                    self.ready_ms = round((clock()-t)/1e6, 3)
                    return self
                check((clock()-t)/1e9 < (900 if live else 180), "Snapshot did not become ready")
        except BaseException:
            self.__exit__()
            raise

    def query(self, q, offset=0, order=1, limit=100, page=False):
        if page:
            self.write(dict(cmd="page", id=self.request_id, offset=offset, limit=limit))
        else:
            self.request_id += 1
            self.write(dict(cmd="search", id=self.request_id, q=q, offset=offset, limit=limit,
                            sort={1: "name", 14: "modified"}[order], desc=order == 14,
                            kind="all", path=False, regex=False, case=False, pinyin=False))
        while True:
            msg = self.next(20)
            if msg["type"] == "results" and msg["id"] == self.request_id:
                total = msg["total"]
                rows = [(r["name"], r["dir"], r["size"], r["modified"], r["folder"])
                        for r in msg["items"]]
                check(msg["offset"] == offset and len(rows) == min(limit, max(0, total-offset)),
                      "FluentFind returned an incomplete page")
                return total, rows

    def __exit__(self, *_):
        if self.process.poll() is None:
            try:
                self.write(dict(cmd="quit"))
                self.process.wait(timeout=5)
            except (OSError, subprocess.TimeoutExpired):
                self.process.kill()
                self.process.wait()
        self.reader.join(timeout=2)
        self.process.stdin.close()
        self.process.stdout.close()


def memory(everything_pid, engine_pid):
    """Sample processes outside the timed region, including the actual IPC owner.

    Get-Process does not need psutil or an elevated process handle for these
    counters. Count only the engine we started, never an existing FluentFind UI.
    """
    script = (
        "$selected = @(Get-Process -Name Everything,Everything64,fluentfind-ntfs "
        "-ErrorAction SilentlyContinue); "
        f"$selected += Get-Process -Id {int(engine_pid)}; "
        "$selected | Select-Object Id,ProcessName,SessionId,WorkingSet64,PrivateMemorySize64 "
        "| ConvertTo-Json -Compress"
    )
    result = subprocess.run(["powershell.exe", "-NoLogo", "-NoProfile", "-NonInteractive",
                             "-Command", script], creationflags=subprocess.CREATE_NO_WINDOW,
                            capture_output=True, timeout=15)
    # Asking Get-Process for optional process names can return exit code 1.
    rows = json.loads(result.stdout)
    if isinstance(rows, dict):
        rows = [rows]
    def counters(items):
        values = {public: round(sum(row[field] for row in items)/2**20, 2)
                  for public, field in [("working_set_mib", "WorkingSet64"),
                                        ("private_mib", "PrivateMemorySize64")]}
        return {"process_count": len(items), **values}
    pids = {r["Id"]: r for r in rows}
    check(engine_pid in pids and everything_pid in pids, "Could not identify the comparison processes")
    source = pids[everything_pid]["ProcessName"].lower()
    check(source in ("everything", "everything64"), "The IPC window is not owned by Everything")
    return {
        "everything_client": counters([pids[everything_pid]]),
        "everything_other_processes": counters([
            r for r in rows if r["ProcessName"].lower() in ("everything", "everything64")
            and r["Id"] != everything_pid]),
        "fluentfind_engine": counters([pids[engine_pid]]),
        "fluentfind_ntfs_helpers_systemwide": counters([
            r for r in rows if r["ProcessName"].lower() == "fluentfind-ntfs"]),
    }


def percentiles(values):
    if not values:
        return {"n": 0}
    values = sorted(values)
    return {"n": len(values), "p50_ms": round(statistics.median(values), 3),
            "p95_ms": round(values[math.ceil(.95*len(values))-1], 3)}


def summarize(samples):
    elapsed, hits, counts = zip(*samples)
    return {**percentiles(elapsed), "first_ms": round(elapsed[0], 3),
            "hits": hits[-1], "hits_range": [min(hits), max(hits)],
            "rows_range": [min(counts), max(counts)]}


# Adjacent cases (including round boundaries) must have different search keys.
# 'jump' is measured after a fresh first page, unlike a fresh deep-offset query.
CASES = [
    ("", 0, 1, 1_000_000),
    ("win", 0, 1, 10_000),
    ("ext:dll", 0, 1, None),
    ("", 1_000_000, 1, None),
    ("win", 10_000, 1, None),
    ("ext:dll", 0, 14, None),
    ("notepad.exe", 0, 1, None),
    ("win ext:dll", 0, 1, None),
]


def compare(backends, rounds, limit):
    samples = {}
    for cycle in range(rounds):
        for number, (q, offset, sort, jump) in enumerate(CASES):
            modes = [("switched", offset), ("repeat", offset)]
            if jump:
                modes.append(("jump", jump))
            for phase, (mode, pos) in enumerate(modes):
                bucket = samples.setdefault((q, pos, sort, mode), {})
                pair = list(backends.items())
                if (cycle+number+phase) % 2:
                    pair.reverse()
                for name, client in pair:
                    t = clock()
                    total, items = client.query(q, pos, sort, limit, page=mode == "jump")
                    elapsed = (clock()-t)/1e6
                    bucket.setdefault(name, []).append((elapsed, total, len(items)))
                    del items
    return [{"query": q, "offset": offset, "sort": "name_asc" if sort == 1 else "modified_desc",
             "phase": mode, **{k: summarize(v) for k, v in data.items()}}
            for (q, offset, sort, mode), data in samples.items()]


def changes(backends, folder, repetitions, timeout):
    """Time through first observable search response, not internal journal delivery.

    Both engines search for the same unique token before and after each operation.
    A rename must show the new name and stop showing the old one. Explicitly count
    timeouts instead of attributing a fast deletion to an unobserved creation.
    """
    measurements = {action: {name: [] for name in backends}
                    for action in ("create", "rename", "delete")}
    for cycle in range(repetitions):
        marker = "ffcmp" + uuid.uuid4().hex
        old = folder / (marker + "-a.txt")
        new = folder / (marker + "-b.txt")
        for client in backends.values():
            check(client.query(marker)[0] == 0, "Synthetic marker collision")
        for phase, (action, target) in enumerate([
                ("create", old), ("rename", new), ("delete", None)]):
            if action == "create":
                with old.open("xb") as f:
                    f.write(b"probe\n")
            elif action == "rename":
                old.rename(new)
            else:
                new.unlink()
            t = clock()
            pending = list(backends)
            polls = 0
            while pending and (clock()-t)/1e9 < timeout:
                batch = pending.copy()
                if (cycle+phase+polls) % 2:
                    batch.reverse()
                for name in batch:
                    hits, rows = backends[name].query(marker)
                    elapsed = (clock()-t)/1e6
                    observed = (hits == 0 if target is None else
                                hits == 1 and len(rows) == 1 and
                                Path(rows[0][1]) / rows[0][0] == target)
                    if observed and elapsed <= timeout*1000:
                        measurements[action][name].append(elapsed)
                        pending.remove(name)
                polls += 1
                if pending:
                    time.sleep(.02)
            # No positive observation means later delete timing is meaningless.
            if pending:
                break
    return {action: {name: {**percentiles(values),
                            "missed_or_skipped": repetitions-len(values)}
                     for name, values in results.items()}
            for action, results in measurements.items()}


def semantics(backends, folder, timeout):
    """Compare matching and order on the same small, known set without returning names."""
    # Avoid digits and query substrings in the discriminator, particularly
    # "10" in the exclusion test. A normal hex UUID can include them.
    marker = "ffschema" + "".join("abcghjks"[byte & 7] for byte in uuid.uuid4().bytes)
    files = ["-one.DLL", "-Report 10.TXT", "-report 2.txt", "-report 1.txt",
             "-archive.tar.gz", "-plain", "-中文文档.txt", "-win32.dll", "-win64.DLL",
             "-win.pdb", "-résumé.pdf", "-really.dll.bak"]
    dirs = ["-dir", "-winfolder.dll"]
    for i, name in enumerate(files):
        with (folder / (marker+name)).open("xb") as f:
            f.write(b"x" * (i*512))
    for name in dirs:
        (folder / (marker+name)).mkdir()
    count = len(files) + len(dirs)
    deadline = time.monotonic() + timeout
    while not all(client.query(marker)[0] == count for client in backends.values()):
        if time.monotonic() > deadline:
            return {"ready": False, "fixture_count": count}
        time.sleep(.04)
    rows = []
    for clause in ["", "win", "ext:dll", "win ext:dll", "file:", "folder:",
                   "ext:txt;pdf", "*.dll", "report !10", '"report 2"', "中文",
                   "size:>1KB", "size:1KB", "size:1KB..3KB", "size:1024..3072",
                   "résumé", "resume"]:
        q = (marker+" "+clause).rstrip()
        # Normalize just the known, temporary fixture for equality comparisons.
        results = {name: [(r[0], r[4]) for r in client.query(q)[1]]
                   for name, client in backends.items()}
        a, b = results["everything"], results["fluentfind"]
        rows.append({"clause": clause, "everything": len(a), "fluentfind": len(b),
                     "same_matches": set(a) == set(b), "same_order": a == b})
    return {"ready": True, "fixture_count": count, "results": rows}


def fixture_tests(args, report, clients, folder):
    if args.changes:
        report["changes"] = changes(clients, folder, args.changes, args.change_timeout)
    if args.semantics:
        report["semantics"] = semantics(clients, folder, args.change_timeout)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("engine", nargs="?", type=Path, default=DEFAULT_EXE)
    mode = parser.add_mutually_exclusive_group()
    for flag in ("--benchmark-snapshot", "--benchmark-ntfs-snapshot", "--live-ntfs"):
        mode.add_argument(flag, action="store_const", const=flag, dest="backend")
    parser.set_defaults(backend="--benchmark-snapshot")
    parser.add_argument("--rounds", type=int, default=20)
    parser.add_argument("--limit", type=int, default=100)
    parser.add_argument("--changes", type=int, default=0, metavar="N")
    parser.add_argument("--verify-replay", action="store_true",
                        help="Before live restart create a unique file and verify USN replay.")
    parser.add_argument("--semantics", action="store_true",
                        help="Compare matches and ordering on a private synthetic set.")
    parser.add_argument("--change-timeout", type=float, default=8.0)
    parser.add_argument("--out", type=Path, help="Write aggregate JSON here in addition to stdout.")
    args = parser.parse_args()
    if args.verify_replay and args.backend != "--live-ntfs":
        parser.error("--verify-replay requires --live-ntfs")
    if not (args.rounds >= 1 and 1 <= args.limit <= 4096 and args.changes >= 0
            and args.change_timeout > 0):
        parser.error("Invalid trial count, timeout or page limit")
    check(args.engine.is_file(), "FluentFind executable is missing")
    report = {
        "mode": args.backend, "rounds": args.rounds, "limit": args.limit,
        "started_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "clock": "request construction through full page decoding, no UI",
        "matching": "name, case-insensitive, accents-sensitive, pinyin off, files + folders",
        "fields": ["name", "parent", "size", "mtime", "folder"],
        "phases": {"switched": "different preceding query on already loaded indexes",
                   "repeat": "immediate re-query with identical parameters",
                   "jump": "same active search, deep page after first-page repeat"},
        "notes": [
            "No attempt to evict OS caches or restart Everything. This is not a cold-boot test.",
            "Index coverage, collation and tie-breaking can differ. Check hit counts before comparing.",
            "p50 is the median. p95 uses nearest rank.",
            "Memory sampled outside timed queries. FluentFind engine excludes WinUI.",
        ],
    }
    with Everything() as ev, contextlib.ExitStack() as cleanup:
        if args.verify_replay:
            probe = Path(cleanup.enter_context(tempfile.TemporaryDirectory(prefix="ffreplay-")))
            marker = "ffoffline" + uuid.uuid4().hex
            target = probe / (marker + ".txt")
            target.write_bytes(b"offline test")
        with Fluent(args.engine, args.backend) as ff:
            clients = {"everything": ev, "fluentfind": ff}
            report["fluentfind_start_ms"] = ff.ready_ms
            report["fluentfind_backend"] = ff.status
            report["fluentfind_index_count"] = ff.count
            if args.verify_replay:
                total, found = ff.query(marker)
                report["offline_replay"] = {
                    "used_checkpoint": ff.status.get("resumed",False),
                    "found_before_start_file": total==1 and len(found)==1 and
                        Path(found[0][1])/found[0][0]==target and found[0][2]==12
                }
            report["memory_loaded"] = memory(ev.pid, ff.pid)
            report["results"] = compare(clients, args.rounds, args.limit)
            report["memory_after"] = memory(ev.pid, ff.pid)
            if (args.changes or args.semantics) and args.backend == "--live-ntfs":
                with tempfile.TemporaryDirectory(prefix="fftrial-") as temp:
                    report["change_scope"] = "both live indexes, full disk"
                    fixture_tests(args, report, clients, Path(temp))
        if (args.changes or args.semantics) and args.backend != "--live-ntfs":
            with tempfile.TemporaryDirectory(prefix="fftrial-") as temp:
                fixture = Path(temp)/"probe"
                fixture.mkdir()
                with Fluent(args.engine, None, fixture) as live:
                    report["change_scope"] = "Everything full disk vs FluentFind isolated folder"
                    fixture_tests(args, report, {"everything": ev, "fluentfind": live}, fixture)
    if args.changes:
        report["change_note"] = ("Detection includes sequential query and polling time, "
                                 "20 ms sleep between polling rounds; not raw event delivery.")
        report["change_timeout_seconds"] = args.change_timeout
    result = json.dumps(report, ensure_ascii=True, indent=2)
    if args.out:
        args.out.write_text(result+"\n", encoding="utf-8")
    print(result)


if __name__ == "__main__":
    try:
        main()
    except BenchmarkError as e:
        raise SystemExit(f"Comparison aborted: {e}") from None
    except (OSError, KeyError, UnicodeError, ValueError, struct.error) as e:
        raise SystemExit(f"Comparison aborted: {type(e).__name__} (no paths logged)") from None

