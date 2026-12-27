"""Compare a local FluentFind NTFS snapshot with the running Everything instance.

python scripts/audit_counts.py
python scripts/audit_counts.py --drive C --full
python scripts/audit_counts.py --full --stat

Read-only. No elevation, volume handles or changes to either database. Only
aggregate counts are printed. --full uses exact, case-sensitive paths one
volume at a time. --stat also checks metadata on unmatched local paths.
The snapshot and the live IPC pages are not one atomic view of the disk.
"""
from __future__ import annotations

import argparse
import json
import mmap
import os
import struct
import time
from array import array
from collections import Counter, defaultdict
from pathlib import Path

from compare_everything import BenchmarkError, Everything, check


def snapshot_path():
    paths = list((Path(os.environ["LOCALAPPDATA"]) / "FluentFind" / "Index").glob("*.ntfs"))
    check(len(paths) == 1, "Specify --snapshot when there are zero or multiple NTFS snapshots")
    return paths[0]


def volumes(data):
    """FFNTF002 is grouped by parent. Save offsets, not millions of full names.

    USN replay can append more folders for any drive at the end. Check framing
    here; the engine verifies the full checksum when it opens the snapshot.
    """
    magic = b"FFNTF002"
    check(data[:8] == data[-8:] == magic, "Unsupported or incomplete snapshot")
    pos = 12 + struct.unpack_from("<I", data, 8)[0]
    check(pos < 4096, "Invalid scope")
    roots = json.loads(data[12:pos])
    check(roots and all(len(r) == 3 and r[0].isascii() and r[0].isalpha()
                        and r[1:] == ":\\" for r in roots), "Expected NTFS drive roots")
    offsets = {root[:2].upper().encode(): array("Q") for root in roots}
    pos += 24 * len(roots)
    rows, dirs = struct.unpack_from("<II", data, pos)
    pos += 8
    for _ in range(dirs):
        length, = struct.unpack_from("<I", data, pos)
        drive = data[pos+4:pos+6].upper()
        check(drive in offsets and 3 <= length <= 131072, "Invalid directory")
        offsets[drive].append(pos)
        pos += 4 + length + 8
        count, = struct.unpack_from("<I", data, pos)
        pos += 4
        rows -= count
        for _ in range(count):
            pos += 27 + struct.unpack_from("<H", data, pos+25)[0]
    check(rows == 0 and pos == len(data)-16, "Snapshot totals do not match")
    return offsets


def read_drive(data, offsets, full):
    counts, extra_links = Counter(), Counter()
    paths, seen = {}, set()
    for pos in offsets:
        length, = struct.unpack_from("<I", data, pos)
        parent = data[pos+4:pos+4+length].rstrip(b"\\") + b"\\"
        pos += 4 + length + 8
        count, = struct.unpack_from("<I", data, pos)
        pos += 4
        siblings = {}
        for _ in range(count):
            frn, flags, length = struct.unpack_from("<QB16xH", data, pos)
            pos += 27
            name = data[pos:pos+length]
            pos += length
            check(frn and name and flags & ~5 == 0, "Invalid NTFS row")
            counts["folders" if flags & 1 else "files"] += 1
            if name in siblings:
                counts["duplicate_paths"] += 1
                counts["duplicates_same_frn"] += int(frn == siblings[name])
                continue
            siblings[name] = frn
            if not flags & 1:
                if frn in seen:
                    extra_links[frn] += 1
                else:
                    seen.add(frn)
            if full:
                paths[parent + name] = -frn if flags & 1 else frn
    counts["rows"] = counts["files"] + counts["folders"]
    counts["file_frns_with_multiple_paths"] = len(extra_links)
    counts["additional_file_paths"] = sum(extra_links.values())
    return counts, paths, extra_links


# Never report arbitrary directory names, even when they are frequent.
GROUPS = ("Windows\\WinSxS", "Windows\\servicing", "Windows\\System32",
          "Program Files\\WindowsApps", "Program Files (x86)", "Program Files",
          "Windows", "Users", "ProgramData", "$Recycle.Bin")


def record_difference(groups, drive, key, folder, stat, frn=None):
    path = key.decode("utf-8", "surrogatepass")
    if key == drive:
        groups["volume_root"]["folders"] += 1
        groups["volume_root"]["drive_roots"] += 1
        return
    relative = path[3:].lower()
    group = next((g for g in GROUPS if relative.startswith(g.lower()+"\\")), "other")
    counts = groups[group]
    counts["folders" if folder else "files"] += 1
    if not stat:
        return
    check(key.startswith(drive+b"\\") and not any(x in path[2:] for x in ":/\0")
          and not any(p in ("", ".", "..") for p in path[3:].split("\\")),
          "Unexpected path outside the volume")
    try:
        result = os.stat("\\\\?\\" + path, follow_symlinks=False)
    except OSError as error:
        counts[{2: "not_found", 3: "not_found", 5: "access_denied"}
               .get(error.winerror, "other_error")] += 1
    else:
        counts["exists"] += 1
        if frn and result.st_ino != abs(frn):
            counts["changed_file_id"] += 1
        if not folder and result.st_nlink > 1:
            counts["multiple_hard_links"] += 1


def compare_paths(ev, drive, paths, extra_links, stat):
    ff_only, ev_only = defaultdict(Counter), defaultdict(Counter)
    matched_links, totals = Counter(), Counter()
    observed = []
    offset = 0
    while True:
        total, rows = ev.query(drive.decode(), offset=offset, limit=8192)
        observed.append(total)
        for name, parent, _, _, folder in rows:
            key = ((parent.rstrip("\\")+"\\" if parent else "")+name).encode("utf-8", "surrogatepass")
            frn = paths.get(key)
            paths[key] = 0  # Detect repeats caused by shifting live page boundaries.
            if frn is None:
                record_difference(ev_only, drive, key, folder, stat)
                totals["everything_only"] += 1
            elif frn == 0:
                totals["repeated_ipc_paths"] += 1
            else:
                totals["common"] += 1
                if (frn < 0) != folder:
                    totals["type_mismatch"] += 1
                if frn in extra_links:
                    matched_links[frn] += 1
        offset += len(rows)
        if offset >= total:
            break
    for key, frn in paths.items():
        if frn:
            record_difference(ff_only, drive, key, frn < 0, stat, frn)
            totals["fluentfind_only"] += 1
            if frn in matched_links:
                totals["fluentfind_only_with_common_file_id"] += 1
    coverage = Counter()
    for frn, extra in extra_links.items():
        found = matched_links[frn]
        coverage["all" if found == extra+1 else "some" if found else "none"] += 1
    return {"paths": totals, "ipc_row_range": [min(observed), max(observed)],
            "everything_coverage_of_multi_path_file_frns": coverage,
            "fluentfind_only": ff_only, "everything_only": ev_only}


def audit(ev, data, offsets, drive, args):
    ff, paths, extra = read_drive(data, offsets, args.full)
    query = drive.decode()
    rows = ev.query(query, limit=1)[0]
    folders = ev.query("folder: "+query, limit=1)[0]
    result = {"fluentfind": ff, "everything": {"rows": rows, "folders": folders,
              "files": rows-folders}, "row_difference": ff["rows"]-rows}
    if args.full:
        result.update(compare_paths(ev, drive, paths, extra, args.stat))
    return result


def summarize(results):
    totals = {"row_difference": 0}
    for result in results:
        totals["row_difference"] += result["row_difference"]
        for field in ("fluentfind", "everything", "paths", "everything_coverage_of_multi_path_file_frns"):
            if field in result:
                totals.setdefault(field, Counter()).update(result[field])
        for field in ("fluentfind_only", "everything_only"):
            if field in result:
                for counts in result[field].values():
                    totals.setdefault(field, Counter()).update(counts)
    return totals


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--snapshot", type=Path)
    parser.add_argument("--drive", help="Only audit this drive letter")
    parser.add_argument("--full", action="store_true", help="Compare all exact paths via IPC")
    parser.add_argument("--stat", action="store_true", help="Also stat unmatched paths, implies --full")
    args = parser.parse_args()
    args.full |= args.stat
    snapshot = args.snapshot or snapshot_path()
    report = {"snapshot_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(snapshot.stat().st_mtime)),
              "started_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
              "full": args.full, "stat": args.stat, "volumes": {}}
    with snapshot.open("rb") as file, mmap.mmap(file.fileno(), 0, access=mmap.ACCESS_READ) as data:
        offsets = volumes(data)
        if args.drive:
            selected = args.drive.upper().rstrip(":").encode() + b":"
            check(selected in offsets, "Drive not in snapshot")
            offsets = {selected: offsets[selected]}
        with Everything() as ev:
            for drive, entries in offsets.items():
                report["volumes"][drive.decode()] = audit(ev, data, entries, drive, args)
    report["summary"] = summarize(report["volumes"].values())
    print(json.dumps(report, indent=2))


if __name__ == "__main__":
    try:
        main()
    except BenchmarkError as e:
        raise SystemExit(f"Audit aborted: {e}") from None
    except (OSError, KeyError, TypeError, ValueError, struct.error) as e:
        raise SystemExit(f"Audit aborted: {type(e).__name__} (no paths logged)") from None
