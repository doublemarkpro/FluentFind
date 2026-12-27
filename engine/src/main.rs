mod fast;
mod index;
mod ntfs;
mod query;
mod reader;
mod records;
mod scan;
mod watch;
#[allow(dead_code)]
mod wire;

use crate::index::Index;
use crate::query::SearchCache;
use parking_lot::RwLock;
use serde_json::{json, Value};
use std::{
    io::{self, BufRead, Write},
    sync::{
        atomic::{AtomicBool, AtomicU64, Ordering},
        Arc,
    },
    thread,
    time::{Duration, Instant},
};

fn send(value: Value) {
    let mut buf = value.to_string().into_bytes();
    buf.push(b'\n');
    let mut out = io::stdout().lock();
    let _ = out.write_all(&buf).and_then(|_| out.flush());
}

#[derive(Clone, Default)]
struct Job {
    epoch: u64,
    revision: Arc<AtomicU64>,
    stopped: Arc<AtomicBool>,
    index: Arc<RwLock<Index>>,
}

// Debounce background activity without delaying the first visible update.
// Log writes should not constantly invalidate an active UI search.
struct Report {
    generation: u64,
    names: u64,
    last: Instant,
    first: bool,
}
impl Report {
    fn new(job: &Job) -> Self {
        let index = job.index.read();
        Self {
            generation: index.generation(),
            names: index.names_version(),
            last: Instant::now(),
            first: true,
        }
    }
    fn changed(&mut self, job: &Job) {
        let index = job.index.read();
        if index.generation() == self.generation {
            return;
        }
        let delay = if self.names == index.names_version() {
            5000
        } else if self.first {
            450
        } else {
            1500
        };
        if self.last.elapsed() < Duration::from_millis(delay) {
            return;
        }
        self.generation = index.generation();
        self.names = index.names_version();
        self.first = false;
        self.last = Instant::now();
        let count = index.count();
        drop(index);
        job.status("ready", count, "");
    }
}
impl Job {
    fn cancelled(&self) -> bool {
        self.stopped.load(Ordering::Acquire)
    }
    fn cancel(&self) {
        self.stopped.store(true, Ordering::Release);
    }
    fn status(&self, state: &str, count: usize, location: &str) {
        if !self.cancelled() {
            send(json!({"type":"status","state":state,"count":count,"location":location}));
        }
    }
    fn error(&self, message: String) {
        if !self.cancelled() {
            send(json!({"type":"error","id":0,"message":message}));
        }
    }

    fn replace(&self, index: Index) {
        let mut current = self.index.write();
        *current = index;
        self.revision.fetch_add(1, Ordering::Release);
    }
    fn load_snapshot_only(&self, raw: Vec<String>, ntfs: bool) -> bool {
        let roots = scan::normalize(raw);
        if ntfs {
            let Some(path) = Index::ntfs_path(&roots) else {
                return false;
            };
            let Ok(index) = Index::load_ntfs(&path, &roots, || false) else {
                return false;
            };
            let count = index.count();
            self.replace(index);
            send(json!({"type":"status","state":"ready","mode":"snapshot","count":count}));
            return true;
        }
        let Some(path) = Index::cache_path(&roots) else {
            return false;
        };
        let Ok(index) = Index::load(&path, &roots, || false) else {
            return false;
        };
        let count = index.count();
        *self.index.write() = index;
        self.status("ready", count, "");
        true
    }

    fn run(&self, raw: Vec<String>, rebuild: bool) {
        let roots = scan::normalize(raw);
        if roots.is_empty() {
            self.error("没有可用的索引路径".into());
            self.status("ready", 0, "");
            return;
        }
        let changes = watch::Queue::default();
        for root in &roots {
            watch::start(self.clone(), root.clone(), changes.clone());
        }
        let cache = Index::cache_path(&roots);
        let mut loaded = false;
        if !rebuild {
            if let Some(path) = &cache {
                if let Ok(index) = Index::load(path, &roots, || self.cancelled()) {
                    let count = index.count();
                    *self.index.write() = index;
                    self.status("ready", count, "");
                    loaded = true;
                    if Index::legacy_cache(path) {
                        if let Err(e) = self
                            .index
                            .read()
                            .save(path, &roots, self.epoch, || self.cancelled())
                        {
                            if !self.cancelled() {
                                eprintln!("Cache migration skipped: {e}");
                            }
                        }
                    }
                } else if let Ok(index) =
                    Index::load(&path.with_extension("partial"), &roots, || self.cancelled())
                {
                    // A checkpoint supplies immediate search results only.
                    // It is not a complete index and still requires a full walk.
                    let count = index.count();
                    *self.index.write() = index;
                    self.status("scanning", count, "");
                }
            }
        }
        if self.cancelled() {
            return;
        }
        let mut saved = self.index.read().generation();
        let mut last_save = Instant::now();
        let mut last_scan = Instant::now();
        let mut report = Report::new(self);
        let mut full = true;
        loop {
            if self.cancelled() {
                return;
            }
            if full {
                scan::enumerate(self, &roots, loaded, &changes, &mut report);
                if self.cancelled() {
                    return;
                }
                last_scan = Instant::now();
            }
            watch::apply(self, &changes);
            if self.cancelled() {
                return;
            }
            if self.index.read().should_compact() {
                self.index.write().compact();
            }
            let index = self.index.read();
            let current = index.generation();
            let count = index.count();
            let persist_due =
                last_save.elapsed() >= Duration::from_secs(if count < 250_000 { 15 } else { 300 });
            if (full && !loaded) || (saved != current && persist_due) {
                if let Some(path) = &cache {
                    if let Err(e) = index.save(path, &roots, self.epoch, || self.cancelled()) {
                        if !self.cancelled() {
                            eprintln!("Could not save index cache: {e}");
                        }
                    } else if full && !loaded {
                        let _ = std::fs::remove_file(path.with_extension("partial"));
                    }
                }
                saved = current;
                last_save = Instant::now();
            }
            drop(index);
            if full && !loaded {
                self.status("ready", count, "");
                report = Report::new(self);
            } else {
                report.changed(self);
            }
            loaded = true;
            thread::sleep(Duration::from_millis(280));
            let mut queue = changes.lock();
            full = (queue.rescan && last_scan.elapsed() >= Duration::from_secs(3))
                || (queue.polling && last_scan.elapsed() >= Duration::from_secs(60));
            if full {
                queue.rescan = false;
            }
        }
    }
}

fn search_loop(rx: crossbeam_channel::Receiver<(Job, Value)>, latest: Arc<AtomicU64>) {
    let mut epoch = (0, 0);
    let mut cache = SearchCache::default();
    while let Ok((job, request)) = rx.recv() {
        let id = request["id"].as_u64().unwrap_or_default();
        let stale = || job.cancelled() || latest.load(Ordering::Acquire) != id;
        if stale() {
            continue;
        }
        let index = job.index.read();
        let version = (job.epoch, job.revision.load(Ordering::Acquire));
        if version != epoch {
            epoch = version;
            cache = SearchCache::default();
        }
        let response = cache.search(&index, &request, &latest);
        drop(index);
        if !stale() {
            if let Some(value) = response {
                send(value);
            }
        }
    }
}

fn main() {
    let flag = |s: &str| std::env::args_os().skip(1).any(|v| v == s);
    if flag("--check-reader") {
        match reader::Reader::launch(false, || false).and_then(|mut r| r.probe(b'C', wire::INITIAL))
        {
            Ok(_) => println!("Local reader connected; volume available"),
            Err(e) => {
                eprintln!("Reader diagnostic: {e}");
                std::process::exit(1);
            }
        }
        return;
    }
    let ntfs_snapshot = flag("--benchmark-ntfs-snapshot");
    let require_ntfs = flag("--require-ntfs");
    let snapshot_only = std::env::args_os()
        .skip(1)
        .any(|s| s == "--benchmark-snapshot");
    let (tx, rx) = crossbeam_channel::unbounded();
    let latest = Arc::new(AtomicU64::new(u64::MAX));
    let watcher = latest.clone();
    thread::spawn(move || search_loop(rx, watcher));
    let mut job = Job::default();
    let mut completions = Vec::new();
    for line in io::stdin().lock().lines() {
        let Ok(line) = line else {
            break;
        };
        let Ok(request) = serde_json::from_str::<Value>(line.trim_start_matches('\u{feff}')) else {
            job.error("无法解析请求".into());
            continue;
        };
        match request["cmd"].as_str() {
            Some("start") => {
                let Ok(roots) = serde_json::from_value::<Vec<String>>(request["roots"].clone())
                else {
                    job.error("缺少索引路径".into());
                    continue;
                };
                let rebuild = request["rebuild"].as_bool().unwrap_or(false);
                job.cancel();
                latest.store(u64::MAX, Ordering::Release);
                job = Job {
                    epoch: job.epoch + 1,
                    ..Default::default()
                };
                job.status("loading", 0, "");
                if snapshot_only || ntfs_snapshot {
                    if !job.load_snapshot_only(roots, ntfs_snapshot) {
                        job.error("完整索引缓存不存在或已失效，请先完成索引".into());
                        std::process::exit(2);
                    }
                    continue;
                }
                let task = job.clone();
                let fast = request["ntfs"].as_bool().unwrap_or(false);
                let (done, rx) = crossbeam_channel::bounded(1);
                completions.push(rx);
                thread::spawn(move || {
                    if fast {
                        if let Err(e) = fast::run(&task, &roots, rebuild) {
                            if !task.cancelled() {
                                let message = if e.raw_os_error() == Some(1223) {
                                    "已取消管理员授权".to_string()
                                } else {
                                    format!("无法读取 NTFS 索引 · {e}")
                                };
                                if require_ntfs {
                                    task.error(message);
                                } else {
                                    task.replace(Index::default());
                                    send(
                                        json!({"type":"mode","mode":"directory","message":message}),
                                    );
                                    task.run(roots, rebuild);
                                }
                            }
                        }
                    } else {
                        task.run(roots, rebuild);
                    }
                    let _ = done.send(());
                });
            }
            Some("search" | "page") => {
                let id = request["id"].as_u64().unwrap_or(0);
                if request["cmd"] == "search" {
                    latest.store(id, Ordering::Release);
                }
                if tx.send((job.clone(), request)).is_err() {
                    send(json!({"type":"error","id":id,"message":"搜索线程已退出"}));
                    break;
                }
            }
            Some("quit") => break,
            _ => job.error("未知请求".into()),
        }
    }
    job.cancel();
    latest.store(u64::MAX, Ordering::Release);
    drop(tx);
    let deadline = Instant::now() + Duration::from_millis(800);
    for done in completions {
        let _ = done.recv_deadline(deadline);
    }
}
