//! Black-box regression: this test never indexes a real drive. The child
//! receives a throwaway LOCALAPPDATA, including for all cache reads/writes.
use serde_json::{json, Value};
use std::{
    fs,
    io::{BufRead, BufReader, Write},
    path::PathBuf,
    process::{Child, Command, Stdio},
    sync::mpsc::{self, Receiver},
    time::{Duration, Instant, SystemTime},
};

struct Fixture {
    temp: PathBuf,
    root: PathBuf,
    child: Child,
    rx: Receiver<Value>,
}

impl Fixture {
    fn new() -> Self {
        let id = SystemTime::now()
            .duration_since(SystemTime::UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let temp =
            std::env::temp_dir().join(format!("FluentFind-test-{}-{}", std::process::id(), id));
        fs::create_dir(&temp).unwrap();
        let root = temp.join("样本 目录");
        fs::create_dir(&root).unwrap();
        let mut child = Command::new(env!("CARGO_BIN_EXE_fluentfind-engine"))
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .env("LOCALAPPDATA", &temp)
            .spawn()
            .unwrap();
        let stdout = child.stdout.take().unwrap();
        let (tx, rx) = mpsc::channel();
        std::thread::spawn(move || {
            for line in BufReader::new(stdout).lines().map_while(Result::ok) {
                if tx.send(serde_json::from_str(&line).unwrap()).is_err() {
                    return;
                }
            }
        });
        Self {
            temp,
            root,
            child,
            rx,
        }
    }
    fn send(&mut self, value: Value) {
        writeln!(self.child.stdin.as_mut().unwrap(), "{value}").unwrap();
    }
    fn wait(&self, accept: impl Fn(&Value) -> bool) -> Value {
        let end = Instant::now() + Duration::from_secs(10);
        loop {
            let msg = self
                .rx
                .recv_timeout(end.saturating_duration_since(Instant::now()))
                .unwrap();
            assert_ne!(msg["type"], "error", "{msg}");
            if accept(&msg) {
                return msg;
            }
        }
    }
    fn ready(&self, n: usize) {
        self.wait(|m| m["state"] == "ready" && m["count"] == n);
    }
    fn start(&mut self, rebuild: bool) {
        self.send(json!({"cmd":"start","roots":[self.root],"rebuild":rebuild}));
        self.wait(|m| m["state"] == "loading");
    }
}
impl Drop for Fixture {
    fn drop(&mut self) {
        self.child.stdin.take();
        let _ = self.child.wait();
        let _ = fs::remove_dir_all(&self.temp);
    }
}

#[test]
fn ntfs_with_folder_uses_directory_index_without_elevation() {
    let mut fixture = Fixture::new();
    fs::write(fixture.root.join("ordinary.txt"), b"abc").unwrap();
    fixture.send(json!({"cmd":"start","roots":[fixture.root],"ntfs":true}));
    let response = fixture.wait(|m| m["type"] == "mode" || m["state"] == "authorizing");
    assert_eq!(response["mode"], "directory");
    fixture.ready(1);
    fixture.send(json!({"cmd":"search","q":"ordinary","id":25}));
    assert_eq!(fixture.wait(|m| m["id"] == 25)["total"], 1);
}

fn frozen_query(fixture: &Fixture) -> (i32, Value) {
    let mut child = Command::new(env!("CARGO_BIN_EXE_fluentfind-engine"))
        .arg("--benchmark-snapshot")
        .env("LOCALAPPDATA", &fixture.temp)
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .spawn()
        .unwrap();
    let mut stdin = child.stdin.take().unwrap();
    writeln!(stdin, "{}", json!({"cmd":"start","roots":[fixture.root]})).unwrap();
    drop(stdin);
    let output = child.wait_with_output().unwrap();
    let reply = String::from_utf8(output.stdout).unwrap();
    (
        output.status.code().unwrap(),
        serde_json::from_str(reply.lines().last().unwrap()).unwrap(),
    )
}

#[test]
fn snapshot_mode_requires_a_complete_cache_and_does_not_scan() {
    let mut t = Fixture::new();
    let (code, msg) = frozen_query(&t);
    assert_eq!((code, msg["type"].as_str()), (2, Some("error")));
    fs::write(t.root.join("one.txt"), b"1").unwrap();
    t.start(true);
    t.ready(1);
    t.send(json!({"cmd":"quit"}));
    assert!(t.child.wait().unwrap().success());
    fs::write(t.root.join("two.txt"), b"2").unwrap();
    let (code, msg) = frozen_query(&t);
    assert_eq!(code, 0);
    assert_eq!(msg["count"], 1);
}

#[test]
fn subtree_swaps_and_hot_writes() {
    let mut t = Fixture::new();
    let a = t.root.join("A");
    let b = t.root.join("B");
    let tmp = t.root.join("tmp");
    for (dir, stem) in [(&a, "left"), (&b, "right")] {
        fs::create_dir_all(dir.join("nested")).unwrap();
        for i in 0..150 {
            fs::write(dir.join("nested").join(format!("{stem}-{i}.log")), b"x").unwrap();
        }
    }
    t.start(true);
    t.ready(304);
    fs::rename(&a, &tmp).unwrap();
    fs::rename(&b, &a).unwrap();
    fs::rename(&tmp, &b).unwrap();
    t.ready(304);
    t.send(json!({"cmd":"search","id":10,"q":"left-","limit":200}));
    let swapped = t.wait(|m| m["id"] == 10);
    assert_eq!(swapped["total"], 150);
    let dst = b.join("nested");
    assert!(swapped["items"]
        .as_array()
        .unwrap()
        .iter()
        .all(|e| e["dir"] == dst.to_str().unwrap()));
    for i in 1..=100 {
        fs::write(dst.join("left-0.log"), vec![b'x'; i]).unwrap();
    }
    t.ready(304);
    t.send(json!({"cmd":"search","id":11,"q":"left-0.log"}));
    let updated = t.wait(|m| m["id"] == 11);
    assert_eq!(updated["items"][0]["size"], 100);
}

#[test]
fn updates_and_restarts() {
    let mut t = Fixture::new();
    let a = t.root.join("A");
    let b = t.root.join("B");
    fs::create_dir(&a).unwrap();
    fs::write(a.join("文件一.txt"), b"abc").unwrap();
    t.start(true);
    t.ready(2);
    t.send(json!({"cmd":"search","id":1,"q":"文件","limit":1}));
    let hit = t.wait(|m| m["id"] == 1);
    assert_eq!(hit["total"], 1);
    assert_eq!(hit["items"][0]["size"], 3);
    fs::rename(&a, &b).unwrap();
    t.ready(2);
    fs::write(b.join("文件二.txt"), b"12345").unwrap();
    t.ready(3);
    t.send(json!({"cmd":"search","id":2,"q":"ext:txt","sort":"size","limit":1}));
    assert_eq!(t.wait(|m| m["id"] == 2)["total"], 2);
    t.send(json!({"cmd":"page","id":2,"offset":1,"limit":1}));
    let page = t.wait(|m| m["id"] == 2);
    assert_eq!(page["items"][0]["size"], 5);
    assert_eq!(page["items"][0]["dir"], b.to_str().unwrap());
    fs::remove_dir_all(b).unwrap();
    t.ready(0);
    t.start(false);
    // Cache is immediately searchable, then reconciled against disk.
    t.ready(2);
    t.ready(0);
    let dir = t.temp.join("FluentFind").join("Index");
    let path = fs::read_dir(&dir)
        .unwrap()
        .flatten()
        .find(|e| e.path().extension().is_some_and(|s| s == "ffidx"))
        .unwrap()
        .path();
    fs::write(path, b"broken cache").unwrap();
    t.start(false);
    t.ready(0);
    t.send(json!({"cmd":"quit"}));
    assert!(t.child.wait().unwrap().success());
}
