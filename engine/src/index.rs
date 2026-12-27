//! Names live in a compact UTF-8 arena. Children are linked by 32-bit offsets
//! so that reconciliation only visits siblings, even with millions of entries.
use rustc_hash::{FxHashMap, FxHasher};
use std::hash::Hasher;
pub(crate) mod names;

pub(crate) const END: u32 = u32::MAX;
pub(crate) const FOLDER: u8 = 1;
pub(crate) const DELETED: u8 = 2;
pub(crate) const LINK: u8 = 4;

#[derive(Clone, Copy)]
pub struct Entry {
    pub size: u64,
    pub mtime: i64,
    start: u32,
    pub(crate) parent: u32,
    pub(crate) next: u32,
    len: u16,
    pub(crate) flags: u8,
}

impl Entry {
    pub fn deleted(&self) -> bool {
        self.flags & DELETED != 0
    }
    pub fn is_dir(&self) -> bool {
        self.flags & FOLDER != 0
    }
    fn traversable(&self) -> bool {
        self.flags & (FOLDER | LINK) == FOLDER
    }
}

pub struct File {
    pub name: String,
    pub size: u64,
    pub mtime: i64,
    pub folder: bool,
    pub link: bool,
}

pub struct Listing {
    pub dir: String,
    pub files: Vec<File>,
}

// Store a shared prefix and a short suffix. Both slices point into the
// append-only arena, so retiring a directory can't dangle another path.
#[derive(Clone, Copy)]
struct Directory {
    start: u32,
    len: u32,
    prefix: u32,
    prefix_len: u32,
    head: u32,
    hash_next: u32,
}

#[derive(Clone, Copy)]
pub(crate) struct Parts<'a> {
    pub prefix: &'a str,
    pub tail: &'a str,
}

impl<'a> Parts<'a> {
    pub fn len(self) -> usize {
        self.prefix.len() + self.tail.len()
    }
    pub fn byte(self, pos: usize) -> Option<u8> {
        if pos < self.prefix.len() {
            Some(self.prefix.as_bytes()[pos])
        } else {
            self.tail.as_bytes().get(pos - self.prefix.len()).copied()
        }
    }
    pub fn write(self, buf: &mut String) {
        buf.clear();
        buf.push_str(self.prefix);
        buf.push_str(self.tail);
    }
    pub fn joined(self, name: &str) -> String {
        let mut buf = String::with_capacity(self.len() + name.len() + 1);
        self.write(&mut buf);
        if !buf.ends_with('\\') {
            buf.push('\\');
        }
        buf.push_str(name);
        buf
    }
    pub fn starts_with(self, s: &str, ignore_case: bool) -> bool {
        let n = s.len().min(self.prefix.len());
        let (a, b) = s.as_bytes().split_at(n);
        let eq = |x: &[u8], y: &[u8]| {
            if ignore_case {
                x.eq_ignore_ascii_case(y)
            } else {
                x == y
            }
        };
        self.tail.len() >= b.len()
            && eq(&self.prefix.as_bytes()[..n], a)
            && eq(&self.tail.as_bytes()[..b.len()], b)
    }
    fn equals(self, s: &str) -> bool {
        self.len() == s.len() && self.starts_with(s, false)
    }
}

fn hash(text: &str) -> usize {
    let mut h = FxHasher::default();
    h.write(text.as_bytes());
    h.finish() as usize
}

impl Directory {
    fn retire(&mut self) {
        self.len = 0;
        self.prefix_len = 0;
    }

    fn path<'a>(&self, text: &'a str) -> Parts<'a> {
        Parts {
            prefix: &text[self.prefix as usize..][..self.prefix_len as usize],
            tail: &text[self.start as usize..][..(self.len - self.prefix_len) as usize],
        }
    }
}

// Avoid doubling multi-million-row vectors on the first edit after load.
// For small indexes use the allocator's normal geometric growth.
pub(crate) fn grow<T>(items: &mut Vec<T>) {
    if items.len() == items.capacity() && std::mem::size_of_val(items.as_slice()) >= 4 << 20 {
        items.reserve_exact(items.len() / 16);
    }
}

fn append(text: &mut String, value: &str) -> u32 {
    let start = u32::try_from(text.len()).expect("index arena exceeds 4 GiB");
    if text.len() + value.len() > text.capacity() && text.len() >= 8 << 20 {
        text.reserve_exact((text.len() / 8).max(value.len()));
    }
    text.push_str(value);
    start
}

#[derive(Default)]
pub struct Index {
    pub(crate) ntfs: crate::ntfs::State,
    pub(crate) entries: Vec<Entry>,
    pub(crate) names: names::Names,
    text: String,
    paths: String,
    dirs: Vec<Directory>,
    buckets: Vec<u32>,
    dir_count: usize,
    recent_names: Vec<u32>,
    recent_prefixes: Vec<u32>,
    pub(crate) generation: u64,
    pub(crate) names_version: u64,
    pub(crate) count: usize,
}

pub fn join(dir: &str, name: &str) -> String {
    let mut s = String::with_capacity(dir.len() + 1 + name.len());
    s.push_str(dir);
    if !dir.ends_with('\\') {
        s.push('\\');
    }
    s.push_str(name);
    s
}

impl Index {
    pub fn known_directory(&self, dir: &str) -> bool {
        self.find_dir(dir, hash(dir)).is_some()
    }
    pub fn count(&self) -> usize {
        self.count
    }
    pub fn generation(&self) -> u64 {
        self.generation
    }
    pub fn names_version(&self) -> u64 {
        self.names_version
    }
    pub fn entries(&self) -> &[Entry] {
        &self.entries
    }
    pub fn name(&self, e: &Entry) -> &str {
        &self.text[e.start as usize..e.start as usize + e.len as usize]
    }
    pub fn parent(&self, e: &Entry) -> Parts<'_> {
        self.dirs[e.parent as usize].path(&self.paths)
    }
    pub fn path(&self, e: &Entry) -> String {
        self.parent(e).joined(self.name(e))
    }

    fn find_dir(&self, dir: &str, key: usize) -> Option<u32> {
        if self.buckets.is_empty() {
            return None;
        }
        let mut id = self.buckets[key & (self.buckets.len() - 1)];
        while id != END {
            let item = &self.dirs[id as usize];
            if item.path(&self.paths).equals(dir) {
                return Some(id);
            }
            id = item.hash_next;
        }
        None
    }

    fn resize_buckets(&mut self, slots: usize) {
        let slots = slots.max(64).next_power_of_two();
        self.buckets = vec![END; slots];
        let mut path = String::new();
        for (id, dir) in self.dirs.iter_mut().enumerate() {
            if dir.len == 0 {
                continue;
            }
            dir.path(&self.paths).write(&mut path);
            let slot = hash(&path) & (slots - 1);
            dir.hash_next = self.buckets[slot];
            self.buckets[slot] = id as u32;
        }
    }

    pub(crate) fn directory_id(&mut self, dir: &str) -> u32 {
        let key = hash(dir);
        if let Some(id) = self.find_dir(dir, key) {
            return id;
        }
        if self.dir_count >= self.buckets.len() * 2 {
            self.resize_buckets(self.buckets.len() * 2);
        }
        let slot = key & (self.buckets.len() - 1);
        let id = self.dirs.len() as u32;
        // Split on a UTF-8 boundary at most 67 bytes from the end. A hash
        // collision merely evicts a candidate, never changes a stored path.
        let split = dir.floor_char_boundary((dir.len().saturating_sub(1) / 64) * 64);
        let (base, tail) = dir.split_at(split);
        let prefix = if split == 0 {
            0
        } else {
            if self.recent_prefixes.is_empty() {
                self.recent_prefixes = vec![END; 4096];
            } else if id >= 65_536 && self.recent_prefixes.len() == 4096 {
                self.recent_prefixes.resize(1 << 18, END);
            }
            let slot = hash(base) & (self.recent_prefixes.len() - 1);
            let prev = self.recent_prefixes[slot];
            if prev != END
                && self
                    .paths
                    .get(prev as usize..)
                    .is_some_and(|s| s.starts_with(base))
            {
                prev
            } else {
                let offset = append(&mut self.paths, base);
                self.recent_prefixes[slot] = offset;
                offset
            }
        };
        let start = append(&mut self.paths, tail);
        grow(&mut self.dirs);
        self.dirs.push(Directory {
            start,
            len: dir.len() as u32,
            prefix,
            prefix_len: split as u32,
            head: END,
            hash_next: self.buckets[slot],
        });
        self.buckets[slot] = id;
        self.dir_count += 1;
        id
    }

    pub(crate) fn unlink_directory(&mut self, path: &str) -> Option<u32> {
        if self.buckets.is_empty() {
            return None;
        }
        let slot = hash(path) & (self.buckets.len() - 1);
        let mut id = self.buckets[slot];
        let mut previous = END;
        while id != END {
            let dir = self.dirs[id as usize];
            if dir.path(&self.paths).equals(path) {
                if previous == END {
                    self.buckets[slot] = dir.hash_next;
                } else {
                    self.dirs[previous as usize].hash_next = dir.hash_next;
                }
                self.dir_count -= 1;
                return Some(id);
            }
            previous = id;
            id = dir.hash_next;
        }
        None
    }

    // A fixed one-MiB direct-mapped cache reuses common names without a
    // per-file map. A collision can only evict a candidate, never alias it.
    fn store_name(&mut self, name: &str) -> u32 {
        let id = self.entries.len() as u32;
        if id >= 16_384 {
            if self.recent_names.is_empty() {
                self.recent_names = vec![END; 1 << 18];
            }
            let slot = hash(name) & (self.recent_names.len() - 1);
            let prev = self.recent_names[slot];
            if prev != END {
                let existing = &self.entries[prev as usize];
                if self.name(existing) == name {
                    return existing.start;
                }
            }
            self.recent_names[slot] = id;
        }
        append(&mut self.text, name)
    }

    pub(crate) fn add(&mut self, parent: u32, name: &str, size: u64, mtime: i64, flags: u8) -> u32 {
        let id = self.entries.len() as u32;
        let start = self.store_name(name);
        let len = u16::try_from(name.len()).expect("filename too long");
        let head = &mut self.dirs[parent as usize].head;
        grow(&mut self.entries);
        self.entries.push(Entry {
            size,
            mtime,
            start,
            len,
            parent,
            next: *head,
            flags,
        });
        *head = id;
        self.names.push(name, flags & FOLDER != 0);
        self.count += 1;
        self.names_version += 1;
        self.generation += 1;
        id
    }

    #[cfg(test)]
    pub fn insert(&mut self, dir: &str, name: &str, size: u64, mtime: i64, folder: bool) -> u32 {
        let parent = self.directory_id(dir);
        self.add(parent, name, size, mtime, folder as u8)
    }

    pub(crate) fn mark_deleted(&mut self, id: u32) {
        self.names.remove(id);
        self.entries[id as usize].flags |= DELETED;
        self.count -= 1;
        self.names_version += 1;
        self.generation += 1;
    }

    fn remove_directory(&mut self, dir: String) {
        let mut pending = vec![dir];
        while let Some(path) = pending.pop() {
            if let Some(id) = self.unlink_directory(&path) {
                let mut cur = std::mem::replace(&mut self.dirs[id as usize].head, END);
                while cur != END {
                    let old = self.entries[cur as usize];
                    if old.traversable() {
                        pending.push(self.path(&old));
                    }
                    self.mark_deleted(cur);
                    cur = old.next;
                }
                // Nested child paths are reconstructed using this path above.
                self.dirs[id as usize].retire();
            }
        }
    }

    // Full scans enumerate their own subdirectories. A watcher refresh only
    // recurses into new directories and leaves untouched siblings alone.
    pub fn reconcile(&mut self, list: Listing, mut added: Option<&mut Vec<String>>) {
        if !self.ntfs.cursors.is_empty() {
            self.ntfs.mixed = true;
        }
        let parent = self.directory_id(&list.dir);
        let mut cur = std::mem::replace(&mut self.dirs[parent as usize].head, END);
        // Borrow the incoming names instead of cloning every cached sibling.
        // A replace racing enumeration can report one path twice. Keep the
        // last observation and link at most one old row to it.
        let mut current = FxHashMap::default();
        current.reserve(list.files.len());
        for (n, file) in list.files.iter().enumerate() {
            current.insert(file.name.as_str(), (n, END));
        }
        while cur != END {
            let e = self.entries[cur as usize];
            if let Some((_, id)) = current.get_mut(self.name(&e)) {
                if *id == END {
                    *id = cur;
                } else {
                    // Preserve a directory's child chain until the type
                    // check below, even if a legacy cache has duplicate IDs.
                    let duplicate = if e.traversable() {
                        std::mem::replace(id, cur)
                    } else {
                        cur
                    };
                    self.mark_deleted(duplicate);
                }
            } else {
                if e.traversable() {
                    self.remove_directory(self.path(&e));
                }
                self.mark_deleted(cur);
            }
            cur = e.next;
        }
        for (n, file) in list.files.iter().enumerate() {
            let (last, id) = current[file.name.as_str()];
            if n != last {
                continue;
            }
            let flags = (file.folder as u8) * FOLDER | (file.link as u8) * LINK;
            let mut new_folder = flags == FOLDER;
            if id != END {
                let e = self.entries[id as usize];
                if e.traversable() {
                    if flags != FOLDER {
                        self.remove_directory(self.path(&e));
                    }
                    new_folder = false;
                }
                if e.flags != flags {
                    if e.is_dir() != file.folder {
                        self.names.change_kind(id);
                    }
                    self.names_version += 1;
                }
                if e.size != file.size || e.mtime != file.mtime || e.flags != flags {
                    self.generation += 1;
                }
                let head = &mut self.dirs[parent as usize].head;
                self.entries[id as usize] = Entry {
                    size: file.size,
                    mtime: file.mtime,
                    flags,
                    next: *head,
                    ..e
                };
                *head = id;
            } else {
                self.add(parent, &file.name, file.size, file.mtime, flags);
            }
            if new_folder {
                if let Some(ref mut dirs) = added {
                    dirs.push(join(&list.dir, &file.name));
                }
            }
        }
        // A volume without a USN journal can be watched in directory mode.
        // Its rows have no FRN. Keep side arrays aligned for all other drives.
        if self.ntfs.mixed {
            while self.ntfs.refs.len() < self.entries.len() {
                self.ntfs.push(0);
            }
            self.ntfs.dir_frn.resize(self.dirs.len(), 0);
        }
    }

    pub fn should_compact(&self) -> bool {
        self.entries.len() - self.count > (self.count / 8).max(4096)
    }
    pub fn compact(&mut self) {
        let mut fresh = Self::default();
        fresh.entries.reserve_exact(self.count + self.count / 20);
        fresh.names.reserve(self.count + self.count / 20);
        fresh
            .dirs
            .reserve_exact(self.dir_count + self.dir_count / 20);
        fresh
            .paths
            .reserve_exact(self.paths.len() * self.dir_count / self.dirs.len().max(1));
        fresh
            .text
            .reserve_exact(self.text.len() * self.count / self.entries.len().max(1));
        fresh.resize_buckets(self.dir_count.div_ceil(2));
        fresh.ntfs.cursors = self.ntfs.cursors.clone();
        fresh.ntfs.invalid = self.ntfs.invalid;
        fresh.ntfs.mixed = self.ntfs.mixed;
        if !fresh.ntfs.cursors.is_empty() && !fresh.ntfs.invalid {
            fresh.ntfs.reserve(self.count + self.count / 20);
            fresh.ntfs.dir_frn.reserve_exact(self.dir_count);
        }
        let mut path = String::new();
        let mut remap = vec![END; self.dirs.len()];
        for (i, dir) in self.dirs.iter().enumerate() {
            if dir.len != 0 {
                dir.path(&self.paths).write(&mut path);
                let new_id = fresh.directory_id(&path);
                remap[i] = new_id;
                if !fresh.ntfs.cursors.is_empty() && !fresh.ntfs.invalid {
                    fresh.ntfs.set_dir(new_id, self.ntfs.dir_frn[i]);
                }
            }
        }
        for (old, e) in self
            .entries
            .iter()
            .enumerate()
            .filter(|(_, e)| !e.deleted())
        {
            let id = remap[e.parent as usize];
            fresh.add(id, self.name(e), e.size, e.mtime, e.flags);
            if !fresh.ntfs.cursors.is_empty() && !fresh.ntfs.invalid {
                fresh.ntfs.push(self.ntfs.refs[old]);
            }
        }
        fresh.generation = self.generation + 1;
        fresh.names_version = self.names_version + 1;
        *self = fresh;
    }
}

impl Index {
    pub(crate) fn dir_head(&self, id: u32) -> u32 {
        self.dirs[id as usize].head
    }
    pub(crate) fn set_head(&mut self, id: u32, head: u32) {
        self.dirs[id as usize].head = head;
    }
    pub(crate) fn dir_path(&self, id: u32) -> Parts<'_> {
        self.dirs[id as usize].path(&self.paths)
    }
    pub(crate) fn dir_index(&self, path: &str) -> Option<u32> {
        self.find_dir(path, hash(path))
    }
    pub(crate) fn retire_dir(&mut self, id: u32) {
        let mut path = String::new();
        self.dir_path(id).write(&mut path);
        self.unlink_directory(&path);
        self.dirs[id as usize].retire();
    }
}

mod cache;

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn duplicate_from_old_listing_cannot_outlive_the_parent() {
        let mut i = Index::default();
        let name = "x".repeat(72);
        let dir = join("D:\\", &name);
        i.insert("D:\\", &name, 0, 0, true);
        i.insert(&dir, "item", 1, 0, false);
        i.insert(&dir, "item", 2, 0, false);
        i.reconcile(
            Listing {
                dir,
                files: [2, 3]
                    .into_iter()
                    .map(|size| File {
                        name: "item".into(),
                        size,
                        mtime: 0,
                        folder: false,
                        link: false,
                    })
                    .collect(),
            },
            None,
        );
        assert_eq!(i.count(), 2);
        assert!(i.entries.iter().any(|e| !e.deleted() && e.size == 3));
        i.reconcile(
            Listing {
                dir: "D:\\".into(),
                files: vec![],
            },
            None,
        );
        assert_eq!(i.count(), 0);
        i.compact();
        assert!(i.entries.is_empty());
    }

    #[test]
    fn shared_utf8_prefixes_survive_rehash_delete_and_compaction() {
        let mut index = Index::default();
        // Byte 64 is inside the first CJK character.
        let prefix = format!("C:\\{}目录\\{}\\", "x".repeat(60), "测试".repeat(8));
        let a = format!("{prefix}第一");
        let b = format!("{prefix}第二");
        index.insert(&a, "one", 1, 0, false);
        index.insert(&b, "two", 2, 0, false);
        assert!(index.paths.len() < a.len() + b.len());
        index.remove_directory(a.clone());
        index.resize_buckets(2048);
        assert!(!index.known_directory(&a));
        assert!(index.known_directory(&b));
        index.compact();
        assert_eq!(index.path(&index.entries[0]), format!("{b}\\two"));
        assert!(index.known_directory(&b));
    }

    #[test]
    fn colliding_directory_paths_survive_removal_and_rehash() {
        let mut index = Index::default();
        let names: Vec<_> = (0..)
            .map(|n| format!("C:\\collision-{n}"))
            .filter(|name| hash(name) & 63 == 0)
            .take(4)
            .collect();
        for dir in &names {
            index.insert(dir, "test", 0, 0, false);
        }
        index.remove_directory(names[1].clone());
        index.remove_directory(names[3].clone());
        for i in 0..300 {
            index.directory_id(&format!("C:\\growth-{i}"));
        }
        index.compact();
        assert!(index.known_directory(&names[0]));
        assert!(index.known_directory(&names[2]));
        assert!(!index.known_directory(&names[1]));
        assert!(!index.known_directory(&names[3]));
        assert_eq!(index.count(), 2);
        assert_eq!(index.dir_count, 302);
    }

    #[test]
    fn deleting_a_tree_removes_all_descendants_and_allows_recreation() {
        let mut index = Index::default();
        index.insert("C:\\", "a", 0, 0, true);
        index.insert("C:\\a", "b", 0, 0, true);
        index.insert("C:\\a\\b", "c", 0, 0, true);
        index.insert("C:\\a\\b\\c", "file", 0, 0, false);
        index.reconcile(
            Listing {
                dir: "C:\\".into(),
                files: Vec::new(),
            },
            None,
        );
        assert_eq!(index.count(), 0);
        assert_eq!(index.dir_count, 1);
        assert!(!index.known_directory("C:\\a\\b\\c"));
        index.insert("C:\\a\\b\\c", "new", 1, 2, false);
        index.compact();
        assert_eq!(index.path(&index.entries()[0]), "C:\\a\\b\\c\\new");
    }

    #[test]
    fn repeated_names_share_storage_but_keep_their_own_metadata() {
        let mut index = Index::default();
        for i in 0..16_384 {
            index.insert("D:\\", &format!("{i}"), 1, 2, false);
        }
        let x = index.insert("D:\\first", "相同名字.txt", 1, 2, false);
        let y = index.insert("D:\\second", "相同名字.txt", 3, 4, false);
        let a = index.entries[x as usize];
        let b = index.entries[y as usize];
        assert_eq!(a.start, b.start);
        assert_ne!(a.parent, b.parent);
        assert_ne!(a.size, b.size);
        index.remove_directory("D:\\first".into());
        assert_eq!(index.path(&b), "D:\\second\\相同名字.txt");
    }
}
