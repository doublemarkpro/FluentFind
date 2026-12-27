//! Parallel directory enumeration under the caller's token. On Windows the
//! metadata is already part of the directory entry, so no file opens, stream
//! reads or elevation are needed to get size/type/write time.
use crate::index::{join, File, Index, Listing};
use crate::Job;
use parking_lot::{Condvar, Mutex};
use std::os::windows::fs::MetadataExt;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};
use windows_sys::Win32::Storage::FileSystem::{
    GetDriveTypeW, GetLogicalDrives, FILE_ATTRIBUTE_REPARSE_POINT,
};

pub fn fixed_drives() -> Vec<String> {
    let bits = unsafe { GetLogicalDrives() };
    (0..26)
        .filter(|i| bits & (1 << i) != 0)
        .map(|i| format!("{}:\\", (b'A' + i) as char))
        .filter(|s| unsafe {
            GetDriveTypeW(s.encode_utf16().chain([0]).collect::<Vec<_>>().as_ptr()) == 3
        })
        .collect()
}

pub fn normalize(roots: Vec<String>) -> Vec<String> {
    let mut roots = if roots.is_empty() {
        fixed_drives()
    } else {
        roots
    };
    roots.retain_mut(|s| {
        if s.trim().is_empty() || s.contains('\0') {
            return false;
        }
        let path = s.replace('/', "\\");
        if !Path::new(&path).is_absolute() {
            return false;
        }
        let Ok(p) = std::path::absolute(&path) else {
            return false;
        };
        let mut normalized = p.to_string_lossy().into_owned();
        while normalized.len() > 3 && normalized.ends_with('\\') {
            normalized.pop();
        }
        *s = normalized;
        true
    });
    roots.sort_by_key(|r| r.to_lowercase());
    let mut filtered = Vec::<String>::new();
    for root in roots {
        if !filtered
            .iter()
            .any(|r| Path::new(&root.to_lowercase()).starts_with(r.to_lowercase()))
        {
            filtered.push(root);
        }
    }
    filtered
}

fn skip(dir: &str, name: &str, cache: &Option<PathBuf>) -> bool {
    if dir.len() == 3
        && [
            "$RECYCLE.BIN",
            "System Volume Information",
            "Recovery",
            "Config.Msi",
            "$Extend",
        ]
        .iter()
        .any(|s| name.eq_ignore_ascii_case(s))
    {
        return true;
    }
    if name.eq_ignore_ascii_case("Index") {
        if let Some(c) = cache {
            if join(dir, name).eq_ignore_ascii_case(&c.to_string_lossy()) {
                return true;
            }
        }
    }
    false
}

pub fn listing(dir: String, cache: &Option<PathBuf>) -> (Listing, bool) {
    let mut files = Vec::new();
    let Ok(entries) = std::fs::read_dir(&dir) else {
        return (Listing { dir, files }, false);
    };
    for de in entries.flatten() {
        let Ok(meta) = de.metadata() else {
            continue;
        };
        let Ok(name) = de.file_name().into_string() else {
            continue;
        };
        let folder = meta.is_dir();
        if folder && skip(&dir, &name, cache) {
            continue;
        }
        files.push(File {
            folder,
            name,
            link: meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0,
            mtime: (meta.last_write_time() / 10_000_000) as i64 - 11_644_473_600,
            size: if folder { 0 } else { meta.file_size() },
        });
    }
    (Listing { dir, files }, true)
}

struct Pending {
    dirs: Vec<String>,
    busy: usize,
}

pub fn enumerate(
    job: &Job,
    roots: &[String],
    warm: bool,
    changes: &crate::watch::Queue,
    report: &mut crate::Report,
) {
    let cache = Index::cache_dir();
    let queue = Mutex::new(Pending {
        dirs: roots.to_vec(),
        busy: 0,
    });
    let changed = Condvar::new();
    let workers = if warm {
        2
    } else {
        std::thread::available_parallelism()
            .map(usize::from)
            .unwrap_or(4)
            .clamp(2, 8)
    };
    let (tx, rx) = crossbeam_channel::bounded::<(Listing, bool)>(if warm { 32 } else { 256 });
    std::thread::scope(|scope| {
        for _ in 0..workers {
            let tx = tx.clone();
            let (queue, changed, cache) = (&queue, &changed, &cache);
            scope.spawn(move || {
                let mut burst = 0;
                loop {
                    if warm {
                        burst += 1;
                        if burst % 64 == 0 {
                            std::thread::sleep(Duration::from_millis(2));
                        }
                    }
                    let dir = {
                        let mut q = queue.lock();
                        while q.dirs.is_empty() && q.busy != 0 && !job.cancelled() {
                            changed.wait(&mut q);
                        }
                        if job.cancelled() {
                            changed.notify_all();
                            return;
                        }
                        let Some(dir) = q.dirs.pop() else {
                            return;
                        };
                        q.busy += 1;
                        dir
                    };
                    let (list, ok) = listing(dir, cache);
                    let children = list
                        .files
                        .iter()
                        .filter(|f| f.folder && !f.link)
                        .map(|file| join(&list.dir, &file.name))
                        .collect::<Vec<_>>();
                    if tx.send((list, ok)).is_err() {
                        return;
                    }
                    let mut q = queue.lock();
                    q.busy -= 1;
                    if !children.is_empty() {
                        q.dirs.extend(children);
                        changed.notify_all();
                    } else if q.busy == 0 && q.dirs.is_empty() {
                        changed.notify_all();
                    }
                }
            });
        }
        drop(tx);
        let mut last = Instant::now();
        let mut last_watch = Instant::now();
        let mut last_snapshot = Instant::now();
        let mut saved_count = job.index.read().count();
        let snapshot = Index::cache_path(roots).map(|path| path.with_extension("partial"));
        let mut unreadable = 0;
        while let Ok(first) = rx.recv() {
            if job.cancelled() {
                changed.notify_all();
                break;
            }
            let mut index = job.index.write();
            let mut where_now = String::new();
            for (list, ok) in
                std::iter::once(first).chain(rx.try_iter().take(if warm { 3 } else { 31 }))
            {
                if !ok {
                    unreadable += 1;
                    if roots.contains(&list.dir) {
                        job.error(format!("无法访问目录 {}", list.dir));
                    }
                }
                if where_now.is_empty() && last.elapsed() >= Duration::from_millis(500) {
                    where_now = list.dir.clone();
                }
                index.reconcile(list, None);
            }
            if !where_now.is_empty() {
                let count = index.count();
                drop(index);
                if last_watch.elapsed() >= Duration::from_millis(1200) {
                    crate::watch::apply(job, changes);
                    last_watch = Instant::now();
                }
                if warm {
                    report.changed(job);
                } else {
                    job.status("scanning", count, &where_now);
                    // Bound the disk cost on long initial scans. Never replace
                    // a completed snapshot with a partial one.
                    if last_snapshot.elapsed() >= Duration::from_secs(60)
                        && count.saturating_sub(saved_count) >= 100_000
                    {
                        if let Some(path) = &snapshot {
                            let index = job.index.read();
                            if let Err(e) = index.save(path, roots, job.epoch, || job.cancelled()) {
                                if !job.cancelled() {
                                    eprintln!("Checkpoint skipped: {e}");
                                }
                            }
                            saved_count = index.count();
                        }
                        last_snapshot = Instant::now();
                    }
                }
                last = Instant::now();
            }
        }
        drop(rx);
        if unreadable > 0 {
            eprintln!("Skipped {unreadable} unavailable directories.");
        }
    });
}
