use super::*;
#[test]
fn invalid_drive() {
    assert!(Volume::open(b'!').is_err());
}

#[test]
fn kernel_lookup_rejects_predecessors_and_misaddressed_records() {
    let mut output = vec![0u8; 12];
    u64at(&mut output, 0, 16);
    u32at(&mut output, 8, 1024);
    output.extend(file_with_links());
    assert!(format::from_ioctl(&mut output, 17, 1024, false)
        .unwrap()
        .is_none());
    assert!(format::from_ioctl(&mut output[..100], 16, 1024, false).is_err());
    let row = format::from_ioctl(&mut output.clone(), 16, 1024, false)
        .unwrap()
        .unwrap();
    assert_eq!(row.frn, ID);
    assert!(format::from_ioctl(&mut output, 15, 1024, false).is_err());
    assert!(format::from_ioctl(&mut output[..100], 17, 1024, false).is_err());
    let mut empty = output.clone();
    empty[12..].fill(0);
    assert!(format::from_ioctl(&mut empty, 16, 1024, false).is_err());
    u32at(&mut output, 12 + 44, 18);
    assert!(format::from_ioctl(&mut output, 16, 1024, false).is_err());
}

use std::fs;
use std::io::Write;

fn u16at(b: &mut [u8], p: usize, x: u16) {
    b[p..p + 2].copy_from_slice(&x.to_le_bytes());
}
fn u32at(b: &mut [u8], p: usize, x: u32) {
    b[p..p + 4].copy_from_slice(&x.to_le_bytes());
}
fn u64at(b: &mut [u8], p: usize, x: u64) {
    b[p..p + 8].copy_from_slice(&x.to_le_bytes());
}
fn text(s: &str) -> Vec<u8> {
    s.encode_utf16().flat_map(|c| c.to_le_bytes()).collect()
}

const ROOT: u64 = (8u64 << 48) | 5;
const ID: u64 = (7u64 << 48) | 16;
const TIME: u64 = 11_644_473_600 + 1_700_000_000;

fn filename(parent: u64, s: &str, namespace: u8) -> Vec<u8> {
    let mut val = vec![0u8; 66];
    u64at(&mut val, 0, parent);
    u64at(&mut val, 16, (TIME - 100) * 10_000_000);
    u64at(&mut val, 48, 999);
    let chars = text(s);
    val[64] = (chars.len() / 2) as u8;
    val[65] = namespace;
    val.extend(chars);
    resident(0x30, &val)
}

fn resident(tag: u32, value: &[u8]) -> Vec<u8> {
    let size = (24 + value.len()).next_multiple_of(8);
    let mut attr = vec![0u8; size];
    u32at(&mut attr, 0, tag);
    u32at(&mut attr, 4, size as u32);
    u32at(&mut attr, 16, value.len() as u32);
    u16at(&mut attr, 20, 24);
    attr[24..24 + value.len()].copy_from_slice(value);
    attr
}

fn nonresident(map: &[u8], last: u64, size: u64) -> Vec<u8> {
    let len = (64 + map.len()).next_multiple_of(8);
    let mut attr = vec![0u8; len];
    u32at(&mut attr, 0, 0x80);
    u32at(&mut attr, 4, len as u32);
    attr[8] = 1;
    u64at(&mut attr, 24, last);
    u16at(&mut attr, 32, 64);
    u64at(&mut attr, 48, size);
    attr[64..64 + map.len()].copy_from_slice(map);
    attr
}

fn record(id: u64, flags: u16, attrs: Vec<Vec<u8>>) -> Vec<u8> {
    let mut b = vec![0u8; 1024];
    b[..4].copy_from_slice(b"FILE");
    u16at(&mut b, 4, 48);
    u16at(&mut b, 6, 3);
    u16at(&mut b, 16, (id >> 48) as u16);
    u16at(&mut b, 20, 56);
    u16at(&mut b, 22, flags);
    u32at(&mut b, 28, 1024);
    u32at(&mut b, 44, id as u32);
    let mut off = 56;
    for attr in attrs {
        b[off..off + attr.len()].copy_from_slice(&attr);
        off += attr.len();
    }
    u32at(&mut b, off, u32::MAX);
    u32at(&mut b, 24, (off + 8) as u32);
    u16at(&mut b, 48, 0x4391);
    for (i, tail) in [510, 1022].into_iter().enumerate() {
        let saved = format::word(&b, tail).unwrap();
        u16at(&mut b, 50 + i * 2, saved);
        u16at(&mut b, tail, 0x4391);
    }
    b
}

fn file_with_links() -> Vec<u8> {
    let mut si = vec![0u8; 48];
    u64at(&mut si, 8, TIME * 10_000_000);
    u32at(&mut si, 32, 0x400);
    let mut named = resident(0x80, &[0; 32]);
    named[9] = 1;
    record(
        ID,
        1,
        vec![
            resident(0x10, &si),
            filename(ROOT, "预算❤️.txt", 1),
            filename(ROOT, "SHORT~1.TXT", 2),
            filename(ROOT + 1, "hardlink.txt", 3),
            resident(0x80, &[0; 12]),
            named,
        ],
    )
}

#[test]
fn parent_lookup_requires_one_complete_directory_name() {
    let parse = |flags, attrs| {
        format::parse(&mut record(ID, flags, attrs), 16, true, false)
            .unwrap()
            .unwrap()
    };
    let directory = || filename(ROOT, "directory", 1);
    let parsed = parse(3, vec![directory(), filename(ROOT, "DIRECT~1", 2)]);
    let parent = parsed.into_parent(ID).unwrap();
    assert_eq!(parent.name, "directory");
    assert_eq!(parent.parent, ROOT);
    assert!(parent.folder);
    // Keep the metadata ancestor reference so the engine can exclude this branch.
    let hidden = parse(3, vec![filename(11, "hidden", 3)]);
    assert_eq!(hidden.into_parent(ID).unwrap().parent, 11);
    assert!(parse(3, vec![directory()])
        .into_parent(ID + (1 << 48))
        .is_err());
    for invalid in [
        parse(1, vec![directory()]),
        parse(3, vec![]),
        parse(3, vec![directory(), filename(ROOT + 1, "other", 3)]),
        parse(3, vec![directory(), filename(ROOT, "invalid:name", 3)]),
        parse(3, vec![filename(ID, "cycle", 1)]),
        parse(3, vec![filename(ROOT, "unknown namespace", 4)]),
    ] {
        assert!(invalid.into_parent(ID).is_err());
    }
}

#[test]
fn names_sizes_timestamps_and_aliases() {
    let mut b = file_with_links();
    let rows: Vec<_> = format::parse(&mut b, 16, false, false)
        .unwrap()
        .unwrap()
        .records()
        .collect();
    assert_eq!(rows.len(), 2);
    assert_eq!(rows[0].name, "预算❤️.txt");
    assert_eq!(rows[0].parent, ROOT);
    assert_eq!(rows[1].name, "hardlink.txt");
    assert_eq!(rows[1].parent, ROOT + 1);
    for r in rows {
        assert_eq!(r.frn, ID);
        assert_eq!(r.size, 12);
        assert_eq!(r.mtime, 1_700_000_000);
        assert!(r.link && !r.folder);
    }
    let mut huge = record(
        ID,
        1,
        vec![filename(ROOT, "huge.bin", 1), nonresident(&[], 8, 1 << 39)],
    );
    let r = format::parse(&mut huge, 16, false, false)
        .unwrap()
        .unwrap()
        .records()
        .next()
        .unwrap();
    assert_eq!(r.size, 1 << 39);
}

#[test]
fn fixups_guard_the_entire_file_record() {
    let long = "文".repeat(220);
    let mut b = record(ID, 1, vec![filename(ROOT, &long, 1)]);
    assert_eq!(format::word(&b, 510).unwrap(), 0x4391);
    let mut torn = b.clone();
    torn[1022] ^= 1;
    assert!(format::parse(&mut torn, 16, false, false).is_err());
    let parsed = format::parse(&mut b, 16, false, false).unwrap().unwrap();
    assert_eq!(parsed.records().next().unwrap().name, long);
    // NTFS can supply an already-restored record through DeviceIoControl.
    assert!(format::parse(&mut b, 16, true, false).unwrap().is_some());
    let mut deleted = record(ID, 0, vec![]);
    assert!(format::parse(&mut deleted, 16, false, false)
        .unwrap()
        .is_none());
    for (off, n) in [
        (4, 2),
        (6, 0),
        (6, 65535),
        (20, 48),
        (24, 65535),
        (60, 0),
        (60, 65535),
        (76, 2),
    ] {
        let mut malformed = file_with_links();
        u16at(&mut malformed, off, n);
        assert!(
            format::parse(&mut malformed, 16, false, false).is_err(),
            "{off} {n}"
        );
    }
    for len in 0..1024 {
        let mut part = file_with_links();
        assert!(format::parse(&mut part[..len], 16, false, false).is_err());
    }
}

#[test]
fn extension_links_belong_only_to_their_sequence_bearing_base() {
    let mut list = vec![0u8; 96];
    let ext = (3u64 << 48) | 19;
    for i in 0..3 {
        u32at(&mut list, 32 * i, 0x30);
        u16at(&mut list, 32 * i + 4, 32);
        u64at(&mut list, 32 * i + 16, if i == 0 { ID } else { ext });
    }
    assert_eq!(format::extensions(&list, ID).unwrap(), vec![ext]);
    assert!(format::extensions(&list[..91], ID).is_err());
    let mut b = record(ext, 1, vec![filename(ROOT, "child", 1)]);
    u64at(&mut b, 32, ID);
    assert!(format::parse(&mut b.clone(), 19, false, false)
        .unwrap()
        .is_none());
    let part = format::parse(&mut b, 19, true, false).unwrap().unwrap();
    let mut base = Parsed {
        frn: ID,
        size: Some(90),
        ..Default::default()
    };
    base.merge(part).unwrap();
    let row = base.records().next().unwrap();
    assert_eq!((row.frn, row.name.as_str(), row.size), (ID, "child", 90));
}

fn geometry() -> Geometry {
    let mut volume = vec![0u8; 96];
    u64at(&mut volume, 0, 0xfedcba9876543210);
    u64at(&mut volume, 16, 100);
    u32at(&mut volume, 40, 512);
    u32at(&mut volume, 44, 512);
    u32at(&mut volume, 48, 1024);
    u64at(&mut volume, 56, 17 * 1024);
    u64at(&mut volume, 64, 48);
    Geometry::from_info(&volume).unwrap()
}

#[test]
fn invalid_extent_shapes_fail_closed() {
    for stream in [
        &[0x01, 1, 0][..],
        &[0x11, 0, 2, 0],
        &[0x11, 1, 0xf1, 0],
        &[0x91, 1, 0, 0],
        &[0x11, 2, 4, 0],
    ] {
        let mut b = record(0, 1, vec![nonresident(stream, 0, 512)]);
        assert!(format::parse(&mut b, 0, false, true).is_err());
    }
    assert!(geometry()
        .validated(
            vec![Run {
                vcn: 0,
                lcn: 90,
                len: 12
            }],
            512
        )
        .is_err());
    assert!(geometry()
        .validated(
            vec![Run {
                vcn: 1,
                lcn: 8,
                len: 5
            }],
            512
        )
        .is_err());
    assert!(geometry()
        .validated(
            vec![Run {
                vcn: 0,
                lcn: 8,
                len: 5
            }],
            4096
        )
        .is_err());
    let aligned = Block::new(127, 4096);
    assert_eq!(
        (aligned.storage.as_ptr() as usize + aligned.offset) % 4096,
        0
    );
    assert_eq!(aligned.len, 4096);
}

// Entirely synthetic 50 KiB device image. A negative relative LCN splits
// record 16 exactly between its two sectors. No drive handle is opened.
#[test]
fn fragmented_mft_image_streams_raw_records_and_propagates_consumer_errors() {
    let g = geometry();
    let mut image = vec![0u8; 512 * 100];
    let mut stream = vec![0u8; 17 * 1024];
    let mapping = [0x11, 33, 48, 0x11, 1, 0xd8, 0]; // LCN 48, then LCN 8
    stream[..1024].copy_from_slice(&record(0, 1, vec![nonresident(&mapping, 33, 17 * 1024)]));
    stream[5 * 1024..6 * 1024].copy_from_slice(&record(ROOT, 3, vec![filename(ROOT, ".", 1)]));
    stream[16 * 1024..].copy_from_slice(&file_with_links());
    image[48 * 512..81 * 512].copy_from_slice(&stream[..33 * 512]);
    image[8 * 512..9 * 512].copy_from_slice(&stream[33 * 512..]);
    let tmp = std::env::temp_dir().join(format!(
        "fluentfind-synthetic-volume-{}.img",
        std::process::id()
    ));
    let mut out = File::create_new(&tmp).unwrap();
    out.write_all(&image).unwrap();
    drop(out);
    let file = File::open(&tmp).unwrap();
    fs::remove_file(&tmp).unwrap();
    let mut v = Volume {
        file,
        geometry: g,
        method: "enum",
    };
    // A regular file cannot provide FSCTL metadata. A failed lookup must
    // never be reported as a confirmed missing parent.
    assert_eq!(v.parent(ROOT).unwrap_err().kind(), io::ErrorKind::InvalidData);
    assert!(v.parent(ID).is_err());
    let mut rows = Vec::new();
    v.scan_current(|row| {
        rows.push(row);
        Ok(())
    })
    .unwrap();
    assert_eq!(v.method(), "mft");
    assert_eq!(rows.len(), 3);
    assert!(rows[0].folder);
    assert_eq!(rows[0].size, 0);
    assert_eq!(rows[1].name, "预算❤️.txt");
    assert_eq!(rows[2].frn, ID);
    let error = v
        .scan_current(|_| Err(io::ErrorKind::Interrupted.into()))
        .unwrap_err();
    assert_eq!(error.kind(), io::ErrorKind::Interrupted);
}

const BASE: Cursor = Cursor {
    serial: 6,
    journal: 8,
    usn: 50,
};

#[test]
fn journal_floor_wrap_and_volume_replacement() {
    let mut b = [0u8; 56];
    for (first, lowest) in [(10, 50), (50, 10)] {
        u64at(&mut b, 0, 8);
        u64at(&mut b, 8, first);
        u64at(&mut b, 16, 120);
        u64at(&mut b, 24, lowest);
        let state = journal::state(6, &b).unwrap();
        assert!(state.accepts(BASE));
        assert!(state.accepts(Cursor { usn: 120, ..BASE }));
        for candidate in [
            Cursor { usn: 49, ..BASE },
            Cursor { usn: 121, ..BASE },
            Cursor { serial: 9, ..BASE },
            Cursor { journal: 9, ..BASE },
        ] {
            assert!(!state.accepts(candidate));
        }
    }
    assert!(!journal::State::absent(6).accepts(BASE));
}

fn event(frn: u64, version: u16, reason: u32, filename: &str) -> Vec<u8> {
    let extra = if version == 3 { 16 } else { 0 };
    let value = text(filename);
    let size = (60 + extra + value.len()).next_multiple_of(8);
    let mut b = vec![0; size];
    u32at(&mut b, 0, size as u32);
    u16at(&mut b, 4, version);
    u64at(&mut b, 8, frn);
    u64at(&mut b, 16 + extra / 2, ROOT);
    u32at(&mut b, 40 + extra, reason);
    u16at(&mut b, 56 + extra, value.len() as u16);
    u16at(&mut b, 58 + extra, (60 + extra) as u16);
    b[60 + extra..60 + extra + value.len()].copy_from_slice(&value);
    b
}

fn resets(change: &Change, id: u64) -> bool {
    matches!(change, Change::Remove { frn, parent: 0, name } if *frn == id && name.is_empty())
}

#[test]
fn journal_coalesces_rename_delete_and_hardlinks() {
    let mut b = 800u64.to_le_bytes().to_vec();
    b.extend(event(ID, 2, 0x1000, "old"));
    b.extend(event(ID, 3, 0x2000, "new"));
    b.extend(event(ID, 2, 0x10000, "another"));
    b.extend(event(ID + 1, 2, 0x200, "gone"));
    let mut calls = 0;
    let (next, deltas) = journal::batch(&b, BASE, |frn| {
        assert_eq!(frn, ID);
        calls += 1;
        format::parse(&mut file_with_links(), 16, false, false)
    })
    .unwrap();
    assert_eq!(calls, 1);
    assert_eq!(next.usn, 800);
    assert_eq!(deltas.len(), 4);
    assert!(resets(&deltas[0], ID));
    assert!(matches!(&deltas[1], Change::Upsert(r) if r.name == "预算❤️.txt"));
    assert!(matches!(&deltas[2], Change::Upsert(r) if r.name == "hardlink.txt"));
    assert!(resets(&deltas[3], ID + 1));
}

#[test]
fn either_half_of_a_rename_replaces_stale_aliases_and_keeps_live_links() {
    for (reason, reported) in [(0x1000, "OLD~1.TXT"), (0x2000, "new.txt")] {
        let mut page = 800u64.to_le_bytes().to_vec();
        page.extend(event(ID, 2, reason, reported));
        let (_, changes) = journal::batch(&page, BASE, |_| {
            let mut bytes = record(
                ID,
                1,
                vec![filename(ROOT, "new.txt", 1), filename(ROOT + 1, "other", 3)],
            );
            format::parse(&mut bytes, 16, false, false)
        })
        .unwrap();
        assert_eq!(changes.len(), 3);
        assert!(resets(&changes[0], ID));
        assert!(
            matches!(&changes[1], Change::Upsert(r) if r.name == "new.txt" && r.parent == ROOT)
        );
        assert!(
            matches!(&changes[2], Change::Upsert(r) if r.name == "other" && r.parent == ROOT + 1)
        );
    }
}

#[test]
fn recycled_or_deleted_records_clear_every_alias_for_the_old_sequence() {
    let mut page = 800u64.to_le_bytes().to_vec();
    page.extend(event(ID, 2, 1, "old.txt"));
    let (_, missing) = journal::batch(&page, BASE, |_| Ok(None)).unwrap();
    assert_eq!(missing.len(), 1);
    assert!(resets(&missing[0], ID));

    page.extend(event(ID, 2, 0x200, "last-link.txt"));
    let reused = ID + (1 << 48);
    page.extend(event(reused, 3, 0x100, "new.txt"));
    let (_, changes) = journal::batch(&page, BASE, |frn| {
        assert_eq!(frn, reused);
        let mut bytes = record(reused, 1, vec![filename(ROOT, "new.txt", 1)]);
        format::parse(&mut bytes, 16, false, false)
    })
    .unwrap();
    assert_eq!(changes.len(), 3);
    assert!(resets(&changes[0], ID));
    assert!(resets(&changes[1], reused));
    assert!(matches!(&changes[2], Change::Upsert(r) if r.frn == reused && r.name == "new.txt"));
}

#[test]
fn invalid_usn_pages_never_commit() {
    let mut b = 800u64.to_le_bytes().to_vec();
    b.extend(event(ID, 3, 1, "changed"));
    for i in 9..b.len() {
        assert!(journal::walk(&b[..i], |_| Ok(())).is_err());
    }
    for (p, value) in [(0, 0), (4, 5), (16, 1), (72, 7), (74, 900)] {
        let mut copy = b.clone();
        u16at(&mut copy, 8 + p, value);
        assert!(journal::batch(&copy, BASE, |_| Ok(None)).is_err());
    }
    assert!(journal::batch(&b, BASE, |_| Err(bad("simulated read error"))).is_err());
    assert!(journal::batch(&49u64.to_le_bytes(), BASE, |_| Ok(None)).is_err());
}

#[test]
fn removed_link_does_not_hide_surviving_names() {
    let mut page = 800u64.to_le_bytes().to_vec();
    page.extend(event(ID, 2, 0x10200, "removed"));
    let (_, changes) = journal::batch(&page, BASE, |frn| {
        assert_eq!(frn, ID);
        let mut bytes = record(ID, 1, vec![filename(ROOT, "other-name", 1)]);
        format::parse(&mut bytes, 16, false, false)
    })
    .unwrap();
    assert_eq!(changes.len(), 2);
    assert!(resets(&changes[0], ID));
    assert!(matches!(&changes[1], Change::Upsert(row) if row.name == "other-name"));
    let (_, gone) = journal::batch(&page, BASE, |_| Ok(None)).unwrap();
    assert_eq!(gone.len(), 1);
    assert!(resets(&gone[0], ID));
}
