//! NTFS lifecycle: capture the cursor before scanning, finish all roots in
//! private, replay the window, then atomically publish to the search worker.
use crate::{
    ntfs::Builder,
    reader::Reader,
    records::{Change, Cursor, Record},
    scan, send, watch, wire, Index, Job,
};
use serde_json::json;
use std::{
    io, thread,
    time::{Duration, Instant},
};

fn stale() -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, "USN 检查点失效")
}
fn check(job: &Job) -> io::Result<()> {
    if job.cancelled() {
        Err(io::ErrorKind::Interrupted.into())
    } else {
        Ok(())
    }
}
fn letter(root: &str) -> u8 {
    root.as_bytes()[0].to_ascii_uppercase()
}
fn drives(raw: &[String]) -> io::Result<Vec<String>> {
    let roots = scan::normalize(raw.to_vec());
    if roots.is_empty()
        || roots
            .iter()
            .any(|s| s.len() != 3 || !s.as_bytes()[0].is_ascii_alphabetic() || !s.ends_with(":\\"))
    {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            "仅支持完整的本地 NTFS 盘符",
        ));
    }
    Ok(roots)
}
fn progress(state: &str, count: usize, location: &str) {
    send(json!({"type":"status","mode":"ntfs","state":state,"count":count,"location":location}));
}

// Resolve only ancestors absent from both the checkpoint and the final
// journal window. Never hold the live index lock while waiting for the helper.
// A lookup does not advance the journal cursor. Future renames/deletes are
// therefore still observed by the next poll.
fn repair_parents(
    all: &mut Vec<Change>,
    mut gaps: Vec<u64>,
    missing: impl Fn(&[Change]) -> Vec<u64>,
    mut lookup: impl FnMut(u64) -> io::Result<Option<Record>>,
) -> io::Result<usize> {
    let mut reads = 0;
    let mut work = 0;
    for _ in 0..32 {
        if gaps.is_empty() {
            return Ok(reads);
        }
        // Bound helper round trips and aggregate preflight work, including
        // an unusually deep chain paired with a very large offline journal.
        work += all.len();
        if reads + gaps.len() > 256
            || work > 8 * wire::MAX_ITEMS
            || all.len() + gaps.len() > wire::MAX_ITEMS
        {
            break;
        }
        for frn in gaps {
            let change = match lookup(frn)? {
                Some(r) if r.frn == frn && r.folder && r.parent != frn => Change::Upsert(r),
                Some(_) => {
                    return Err(io::Error::new(io::ErrorKind::InvalidData, "父目录标识不一致"));
                }
                None => Change::Remove {
                    frn,
                    parent: 0,
                    name: String::new(),
                },
            };
            all.push(change);
            reads += 1;
        }
        gaps = missing(all);
    }
    if gaps.is_empty() {
        Ok(reads)
    } else {
        Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "待补查的父目录过多或层级过深",
        ))
    }
}

// Read through a fixed high-water mark even while other applications are
// writing. Merge adjacent batches so a newly created parent and its children
// can be resolved together. Never hold the query lock during device I/O.
fn changes(
    job: &Job,
    r: &mut Reader,
    root: &str,
    base: Cursor,
    missing: impl Fn(&[Change]) -> Vec<u64>,
) -> io::Result<(Cursor, Vec<Change>, usize)> {
    let d = letter(root);
    let mut cursor = base;
    let mut all = Vec::new();
    for attempt in 0..=2 {
        let target = r.probe(d, cursor)?.ok_or_else(stale)?;
        while cursor.usn < target.usn {
            check(job)?;
            let (next, batch) = r.delta(d, cursor)?.ok_or_else(stale)?;
            if next.usn <= cursor.usn {
                return Err(stale());
            }
            all.extend(batch);
            cursor = next;
            if all.len() >= wire::MAX_ITEMS {
                return Err(stale());
            }
        }
        // The MFT may reflect a parent created *after* the sampled journal
        // tail. Give the corresponding events time to arrive before applying.
        if all.is_empty() {
            break;
        }
        let gaps = missing(&all);
        if gaps.is_empty() {
            break;
        }
        if attempt == 2 {
            let reads = repair_parents(&mut all, gaps, missing, |frn| {
                check(job)?;
                r.parent(d, cursor, frn)
            })
            .map_err(|e| io::Error::new(e.kind(), format!("{root} 补查父目录 · {e}")))?;
            return Ok((cursor, all, reads));
        }
        thread::sleep(Duration::from_millis(50));
    }
    Ok((cursor, all, 0))
}

struct Build {
    index: Index,
    enumerated: usize,
    updates: usize,
    parent_reads: usize,
}

fn build(job: &Job, r: &mut Reader, roots: &[String], resume: bool) -> io::Result<Build> {
    let mut index = Index::default();
    let mut enumerated = 0;
    if resume {
        progress("loading", 0, "");
        let path = Index::ntfs_path(roots).ok_or(io::ErrorKind::NotFound)?;
        index = Index::load_ntfs(&path, roots, || job.cancelled())?;
    } else {
        for root in roots {
            check(job)?;
            let mut builder = Builder::new(root);
            let mut count = index.count();
            progress("scanning", count, root);
            let mut last = Instant::now();
            let (at, used_enum) = r.scan(letter(root), |record| {
                check(job)?;
                builder.push(record)?;
                count += 1;
                if count & 4095 == 0 && last.elapsed() >= Duration::from_millis(200) {
                    progress("scanning", count, root);
                    last = Instant::now();
                }
                Ok(())
            })?;
            enumerated += used_enum as usize;
            builder
                .finish(&mut index, at, || job.cancelled())
                .map_err(|e| io::Error::new(e.kind(), format!("{root} MFT · {e}")))?;
        }
    }
    let mut updates = 0;
    let mut parent_reads = 0;
    for root in roots {
        check(job)?;
        let base = index.ntfs_cursor(root).ok_or_else(stale)?;
        if base.journal == 0 {
            if resume {
                return Err(stale());
            }
            continue;
        }
        progress("replaying", index.count(), root);
        let (next, batch, reads) = changes(job, r, root, base, |b| index.parent_gaps(root, b))?;
        updates += batch.len() - reads;
        parent_reads += reads;
        if next != base {
            index
                .apply_delta(root, base, next, batch)
                .map_err(|e| io::Error::new(e.kind(), format!("{root} USN · {e}")))?;
        }
    }
    index.verify_ntfs_paths(|| job.cancelled())?;
    Ok(Build {
        index,
        enumerated,
        updates,
        parent_reads,
    })
}

fn persist(index: &Index, job: &Job, roots: &[String]) -> bool {
    if let Some(path) = Index::ntfs_path(roots) {
        if let Err(e) = index.save_ntfs(&path, roots, job.epoch, || job.cancelled()) {
            if !job.cancelled() {
                send(json!({"type":"warning","message":format!("NTFS 索引未保存 · {e}")}));
            }
            return false;
        }
        return true;
    }
    false
}

fn monitor(
    job: &Job,
    r: &mut Reader,
    roots: &[String],
    queue: &watch::Queue,
    can_save: bool,
    unsaved: bool,
) -> io::Result<()> {
    let (mut generation, mut names) = {
        let i = job.index.read();
        (i.generation(), i.names_version())
    };
    let mut saved = if unsaved {
        generation.wrapping_sub(1)
    } else {
        generation
    };
    let mut save_time = Instant::now();
    let mut report = Instant::now();
    let polled = Instant::now();
    loop {
        thread::sleep(Duration::from_millis(100));
        check(job)?;
        for root in roots {
            let base = job.index.read().ntfs_cursor(root).ok_or_else(stale)?;
            if base.journal == 0 {
                continue;
            }
            let (next, batch, _) = changes(job, r, root, base, |b| {
                job.index.read().parent_gaps(root, b)
            })?;
            if next != base {
                let mut live = job.index.write();
                if let Err(e) = live.apply_delta(root, base, next, batch) {
                    // Never serve a partially applied batch to another query.
                    *live = Index::default();
                    job.revision
                        .fetch_add(1, std::sync::atomic::Ordering::Release);
                    return Err(io::Error::new(e.kind(), format!("{root} USN · {e}")));
                }
            }
        }
        if !can_save {
            watch::apply(job, queue);
            let q = queue.lock();
            if q.rescan || (q.polling && polled.elapsed() >= Duration::from_secs(120)) {
                return Err(stale());
            }
        }
        if job.index.read().should_compact() {
            job.index.write().compact();
        }
        let i = job.index.read();
        if i.generation() != generation
            && (names != i.names_version() || report.elapsed() >= Duration::from_secs(4))
        {
            generation = i.generation();
            names = i.names_version();
            report = Instant::now();
            job.status("ready", i.count(), "");
        }
        if can_save && saved != i.generation() && save_time.elapsed() >= Duration::from_secs(900) {
            if persist(&i, job, roots) {
                saved = i.generation();
            }
            save_time = Instant::now();
        }
    }
}

pub fn run(job: &Job, raw: &[String], rebuild: bool) -> io::Result<()> {
    let roots = drives(raw)?;
    progress("authorizing", 0, "");
    let mut reader = Reader::launch(true, || job.cancelled())?;
    let mut retried = false;
    let mut allow_resume = !rebuild;
    loop {
        check(job)?;
        let start = Instant::now();
        let queue = watch::Queue::default();
        // Each rescan gets an independent lifetime for fallback watchers.
        let watcher = Job {
            epoch: job.epoch,
            index: job.index.clone(),
            ..Default::default()
        };
        let attempt = (|| -> io::Result<()> {
            let mut journals = 0usize;
            for root in &roots {
                let cur = reader
                    .probe(letter(root), wire::INITIAL)?
                    .ok_or_else(stale)?;
                if cur.journal != 0 {
                    journals += 1;
                } else {
                    watch::start(watcher.clone(), root.clone(), queue.clone());
                }
            }
            let all = journals == roots.len();
            let mut resume = allow_resume && all;
            let Build {
                index,
                enumerated,
                updates,
                parent_reads,
            } = match build(job, &mut reader, &roots, resume) {
                Ok(t) => t,
                Err(e) if resume && !job.cancelled() => {
                    if e.kind() != io::ErrorKind::NotFound {
                        send(
                            json!({"type":"warning","state":"rebuilding","message":format!("正在重建 NTFS 索引 · {e}")}),
                        );
                    }
                    resume = false;
                    build(job, &mut reader, &roots, false)?
                }
                Err(e) => return Err(e),
            };
            check(job)?;
            let build_ms = start.elapsed().as_millis();
            let count = index.count();
            job.replace(index);
            let mode = if enumerated != 0 {
                "enum"
            } else if resume {
                "usn"
            } else {
                "mft"
            };
            send(
                json!({"type":"status","state":"ready","count":count,"mode":mode,
                "journals":journals,"volumes":roots.len(),"resumed":resume,"changes":updates,
                "buildMs":build_ms,"enumerated":enumerated,"parentReads":parent_reads}),
            );
            // An existing checkpoint plus its USN tail is durable. Avoid
            // rewriting hundreds of MB on every short-lived invocation.
            let unsaved = if !resume || updates >= 20_000 {
                !persist(&job.index.read(), job, &roots)
            } else {
                updates > 0
            };
            // A lengthy scan is not evidence of a healthy live session.
            // Re-arm the single retry only after a stable period of monitoring.
            let live_start = Instant::now();
            let result = monitor(job, &mut reader, &roots, &queue, all, unsaved);
            if live_start.elapsed() >= Duration::from_secs(60) {
                retried = false;
            }
            result
        })();
        watcher.cancel();
        check(job)?;
        match attempt {
            Err(e) if e.kind() == io::ErrorKind::InvalidData && !retried => {
                allow_resume = false;
                retried = true;
                send(json!({"type":"warning","state":"rebuilding","message":format!("正在重建 NTFS 索引 · {e}")}));
            }
            result => return result,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn directories_never_trigger_elevation() {
        assert!(drives(&["D:\\ClientProjects".into()]).is_err());
        assert!(drives(&["d:\\".into()]).is_ok());
    }

    const ROOT: &str = "C:\\";
    const START: Cursor = Cursor {
        serial: 42,
        journal: 900,
        usn: 100,
    };
    const END: Cursor = Cursor { usn: 200, ..START };
    fn entry(frn: u64, parent: u64, folder: bool) -> Record {
        Record {
            frn,
            parent,
            folder,
            name: format!("id{frn}"),
            size: 0,
            mtime: 0,
            link: false,
        }
    }
    fn initial() -> Index {
        let mut i = Index::default();
        let mut b = Builder::new(ROOT);
        b.push(entry(20, 5, true)).unwrap();
        b.finish(&mut i, START, || false).unwrap();
        i
    }
    fn fill(
        i: &Index,
        changes: &mut Vec<Change>,
        lookup: impl FnMut(u64) -> io::Result<Option<Record>>,
    ) -> io::Result<usize> {
        let gaps = |b: &[Change]| i.parent_gaps(ROOT, b);
        repair_parents(changes, gaps(changes), gaps, lookup)
    }

    #[test]
    fn repair_shared_ancestors_and_resume_checkpoint() {
        let mut i = initial();
        let mut batch = vec![
            Change::Upsert(entry(41, 30, false)),
            Change::Upsert(entry(42, 30, false)),
        ];
        let reads = fill(&i, &mut batch, |id| match id {
            30 => Ok(Some(entry(30, 25, true))),
            25 => Ok(Some(entry(25, 20, true))),
            _ => panic!("queried an already indexed ancestor"),
        }).unwrap();
        assert_eq!(reads, 2);
        assert_eq!(i.count(), 1);
        assert_eq!(i.ntfs_cursor(ROOT), Some(START));
        i.apply_delta(ROOT, START, END, batch).unwrap();
        let roots = vec![ROOT.to_owned()];
        let now = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let path = std::env::temp_dir().join(format!("ff-repair-{}-{now}.ntfs", std::process::id()));
        i.save_ntfs(&path, &roots, 1, || false).unwrap();
        let i = Index::load_ntfs(&path, &roots, || false).unwrap();
        std::fs::remove_file(path).unwrap();
        assert_eq!(i.count(), 5);
        assert_eq!(i.ntfs_cursor(ROOT), Some(END));
        assert!(i.entries.iter().any(|e| i.path(e) == r"C:\id20\id25\id30\id42"));
    }
    #[test]
    fn confirmed_absence_and_nested_metadata_prune_only_that_branch() {
        for ancestor in [None, Some(entry(25, 11, true))] {
            let mut i = initial();
            let mut batch = vec![
                Change::Upsert(entry(41, 30, false)),
                Change::Upsert(entry(41, 20, false)),
            ];
            assert_eq!(fill(&i, &mut batch, |id| match id {
                30 => Ok(Some(entry(30, 25, true))),
                25 => Ok(ancestor.clone()),
                _ => panic!("read outside the affected chain"),
            }).unwrap(), 2);
            i.apply_delta(ROOT, START, END, batch).unwrap();
            assert_eq!(i.count(), 2);
            assert!(i.entries.iter().any(|e| i.path(e) == r"C:\id20\id41"));
        }
    }
    #[test]
    fn failed_ambiguous_or_unbounded_lookups_never_advance_the_cursor() {
        let i = initial();
        let batch = || vec![Change::Upsert(entry(40, 30, false))];
        assert!(fill(&i, &mut batch(), |_| Err(io::ErrorKind::PermissionDenied.into())).is_err());
        for bad in [entry(31, 20, true), entry(30, 30, true), entry(30, 20, false)] {
            assert!(fill(&i, &mut batch(), |_| Ok(Some(bad.clone()))).is_err());
        }
        let mut reads = 0;
        assert!(fill(&i, &mut batch(), |id| {
            reads += 1;
            Ok(Some(entry(id, id + 100, true)))
        }).is_err());
        assert_eq!(reads, 32);
        assert_eq!(i.ntfs_cursor(ROOT), Some(START));
        assert_eq!(i.count(), 1);
        let mut i = i;
        let mut cycle = batch();
        fill(&i, &mut cycle, |id| {
            Ok(Some(entry(id, if id == 30 { 31 } else { 30 }, true)))
        }).unwrap();
        assert!(i.apply_delta(ROOT, START, END, cycle).is_err());
        assert_eq!(i.ntfs_cursor(ROOT), Some(START));
    }
}
