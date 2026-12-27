"""Compare two FluentFind engines on an existing, read-only snapshot.

python scripts/verify_search.py old.exe new.exe --benchmark-ntfs-snapshot [--rounds 20]

No Everything instance is required. No matched paths or names are printed.
Both engines must support the selected snapshot.
"""
import argparse
from pathlib import Path

from compare_everything import BenchmarkError, Fluent, clock, percentiles


def searches():
    # Deliberately keep the same worker and default options while typing,
    # erasing, repeating and switching filters. Pinyin defaults to enabled.
    for q in ("", "w", "wi", "win", "wind", "windows", "windows", "wind", "win",
              "wi", "w", "", "bg", "baogao", "报告", "中文", "WIN", "win ext:dll",
              "ext:dll", "ext:DLL;EXE", "!ext:dll file:win", "folder:win", "*.dll",
              "size:1KB..3KB", '"windows" !old', "path:\\Windows\\"):
        yield dict(q=q)
    yield dict(q="bg", pinyin=False)
    yield dict(q="Win", case=True)
    yield dict(q="win", kind="folder")
    yield dict(q="win", kind="file")
    yield dict(q="", kind="code")
    yield dict(q="win !old ext:dll;exe", scope="C:/Windows/")
    yield dict(q="system32", path=True)
    yield dict(q=r"^win.*\.(exe|dll)$", regex=True)
    yield dict(q="win", pinyin=False, offset=10_000)
    yield dict(q="", offset=1_000_000)
    for sort in ("name", "path", "size", "modified"):
        for desc in (False, True):
            yield dict(q="ext:dll", sort=sort, desc=desc)


def fetch(client, request, limit=101):
    if request["cmd"] == "search":
        client.request_id += 1
    client.write(dict(request, id=client.request_id, limit=limit))
    response = client.next(30)
    offset = request.get("offset", 0)
    if (response["type"] != "results" or response["id"] != client.request_id
            or response["offset"] != offset):
        raise SystemExit("Unexpected search response or stale request ID")
    total, items = response["total"], response["items"]
    if len(items) != min(limit, max(0, total - offset)):
        raise SystemExit("Incomplete result page")
    return total, items


def check_page(label, baseline, candidate):
    expected, before = baseline
    actual, after = candidate
    if expected != actual:
        raise SystemExit(f"{label}: totals differ ({expected} vs {actual})")
    for i, (a, b) in enumerate(zip(before, after)):
        if a != b:
            fields = sorted(k for k in a.keys() | b.keys()
                            if k not in a or k not in b or a[k] != b[k])
            raise SystemExit(f"{label}, row {i}: mismatch in {fields}")


def verify(old, new):
    if old.count != new.count:
        raise SystemExit(f"Snapshot counts differ: {old.count} vs {new.count}")
    pages = rows = 0

    def compare(request):
        nonlocal pages, rows
        pages += 1
        baseline = fetch(old, request)
        check_page(f"Request {pages}", baseline, fetch(new, request))
        rows += len(baseline[1])
        return baseline[0]

    for query in searches():
        total = compare(dict(cmd="search", **query))
        if query == {"q": ""}:
            offsets = [1_000_000, 53, max(0, total - 31), total, 0]
        elif "sort" in query or "offset" in query:
            offsets = [total // 2, max(0, total - 31), 0]
        else:
            continue
        for offset in offsets:
            compare(dict(cmd="page", offset=offset))
    print(f"Matched {pages} responses, {rows} ordered rows, {old.count} indexed entries.")


def benchmark(old, new, rounds):
    cases = [dict(q=q) for q in ("w", "wi", "win", "wind", "windows", "bg", "baogao",
                                 "报告", "中文", "*.dll", "path:\\Windows\\", "system32")]
    cases.append(dict(q="system32", path=True))
    samples = [([], []) for _ in cases]
    for cycle in range(rounds):
        for i, query in enumerate(cases):
            request = dict(cmd="search", **query)
            replies = [None, None]
            for side in ((1, 0) if (cycle + i) % 2 else (0, 1)):
                t = clock()
                replies[side] = fetch((old, new)[side], request, limit=100)
                samples[i][side].append((clock() - t) / 1e6)
            check_page(f"Round {cycle + 1}, case {i + 1}", *replies)

    print(f"{rounds} rounds, default pinyin, request to decoded page (100 rows max, no UI)")
    print("query\told P50/P95 ms\tnew P50/P95 ms")
    for query, pair in zip(cases, samples):
        label = query["q"] + (" (path on)" if query.get("path") else "")
        print(label, *("{p50_ms:.3f}/{p95_ms:.3f}".format(**percentiles(times))
                       for times in pair), sep="\t")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("old", type=Path)
    parser.add_argument("new", type=Path)
    parser.add_argument("--rounds", type=int, metavar="N",
                        help="Also time N rounds of switched searches after verification.")
    mode = parser.add_mutually_exclusive_group()
    for flag in ("--benchmark-snapshot", "--benchmark-ntfs-snapshot"):
        mode.add_argument(flag, action="store_const", const=flag, dest="mode")
    parser.set_defaults(mode="--benchmark-snapshot")
    args = parser.parse_args()
    if args.rounds is not None and args.rounds < 1:
        parser.error("--rounds must be positive")
    with Fluent(args.old.resolve(), args.mode) as old, Fluent(args.new.resolve(), args.mode) as new:
        verify(old, new)
        if args.rounds:
            benchmark(old, new, args.rounds)


if __name__ == "__main__":
    try:
        main()
    except (BenchmarkError, OSError, KeyError, ValueError) as error:
        raise SystemExit(f"Verification aborted: {type(error).__name__}") from None
