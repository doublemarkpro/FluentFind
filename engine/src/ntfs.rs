//! NTFS metadata assembly. The caller owns volume I/O; no filesystem walk,
//! elevation, file contents, or user-path probes are needed in this module.
use crate::index::{grow, Index, END, FOLDER, LINK};
use crate::records::{Change, Cursor, Record};
use rustc_hash::{FxHashMap as Map, FxHashSet as Set};
use std::io;

fn bad(msg: &str) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, msg)
}
fn root_id(id: u64) -> bool {
    id & 0x0000_ffff_ffff_ffff == 5
}
fn valid_root(root: &str) -> bool {
    root.len() == 3 && root.as_bytes()[0].is_ascii_alphabetic() && root.ends_with(":\\")
}
fn system_record(frn: u64) -> bool {
    frn & 0x0000_ffff_ffff_ffff < 16
}
fn metadata_parent(frn: u64) -> bool {
    system_record(frn) && !root_id(frn)
}
fn flags(r: &Record) -> u8 {
    (r.folder as u8) * FOLDER | (r.link as u8) * LINK
}
fn validate(r: &Record) -> io::Result<()> {
    if r.frn == r.parent
        || r.name.is_empty()
        || r.name.len() > u16::MAX as usize
        || r.name == "."
        || r.name == ".."
        || r.name.contains(['\\', '/', '\0', ':'])
    {
        return Err(bad("invalid NTFS filename or parent"));
    }
    Ok(())
}

// An intrusive chain joins all hard links of a file. Hash collisions are
// checked against both the complete sequence-bearing FRN and the drive.
// Directory mode never pays for these optional side arrays.
#[derive(Default)]
pub(crate) struct State {
    pub(crate) cursors: Map<String, Cursor>,
    pub(crate) refs: Vec<u64>,
    pub(crate) dir_frn: Vec<u64>,
    chains: Vec<u32>,
    buckets: Vec<u32>,
    pub(crate) invalid: bool,
    pub(crate) mixed: bool,
}

impl State {
    // FRN lookup is only needed for journal updates. Keep up to four
    // entries per bucket on average rather than sizing it for searches.
    const LOAD: usize = 4;
    pub(crate) fn set_dir(&mut self, id: u32, frn: u64) {
        if self.dir_frn.len() <= id as usize {
            grow(&mut self.dir_frn);
            self.dir_frn.resize(id as usize + 1, 0);
        }
        self.dir_frn[id as usize] = frn;
    }
    fn slot(&self, frn: u64) -> usize {
        ((frn ^ (frn >> 32)) as usize) & (self.buckets.len() - 1)
    }
    fn link(&mut self, id: usize, frn: u64) {
        let slot = self.slot(frn);
        self.chains[id] = self.buckets[slot];
        self.buckets[slot] = id as u32;
    }
    pub(crate) fn reserve(&mut self, n: usize) {
        self.refs.reserve_exact(n);
        self.chains.reserve_exact(n);
        let slots = (self.refs.len() + n)
            .div_ceil(Self::LOAD)
            .max(64)
            .next_power_of_two();
        if self.buckets.len() < slots {
            self.buckets = vec![END; slots];
            for i in 0..self.refs.len() {
                let frn = self.refs[i];
                if frn != 0 {
                    self.link(i, frn);
                }
            }
        }
    }
    pub(crate) fn push(&mut self, frn: u64) {
        let id = self.refs.len();
        if id >= self.buckets.len() * Self::LOAD {
            self.reserve(1);
        }
        grow(&mut self.refs);
        grow(&mut self.chains);
        self.refs.push(frn);
        self.chains.push(END);
        if frn != 0 {
            self.link(id, frn);
        }
    }
    fn unlink(&mut self, id: u32) {
        let frn = self.refs[id as usize];
        let slot = self.slot(frn);
        let mut current = self.buckets[slot];
        let mut previous = END;
        while current != END {
            let next = self.chains[current as usize];
            if current == id {
                if previous == END {
                    self.buckets[slot] = next;
                } else {
                    self.chains[previous as usize] = next;
                }
                self.refs[id as usize] = 0;
                return;
            }
            previous = current;
            current = next;
        }
    }
}

struct Row {
    frn: u64,
    parent: u64,
    size: u64,
    mtime: i64,
    start: u32,
    len: u16,
    flags: u8,
}
impl Row {
    fn name<'a>(&self, text: &'a str) -> &'a str {
        &text[self.start as usize..self.start as usize + self.len as usize]
    }
}

pub struct Builder {
    root: String,
    rows: Vec<Row>,
    names: String,
    root_frn: u64,
}

impl Builder {
    pub fn new(root: &str) -> Self {
        Self {
            root: root.to_owned(),
            rows: Vec::new(),
            names: String::new(),
            root_frn: 0,
        }
    }
    pub fn push(&mut self, r: Record) -> io::Result<()> {
        if root_id(r.frn) {
            self.root_frn = r.frn;
            return Ok(());
        }
        if system_record(r.frn) || metadata_parent(r.parent) {
            return Ok(());
        }
        validate(&r)?;
        if root_id(r.parent) {
            self.root_frn = r.parent;
        }
        let start = self
            .names
            .len()
            .try_into()
            .map_err(|_| bad("MFT exceeds 4 GiB of names"))?;
        self.rows.push(Row {
            frn: r.frn,
            parent: r.parent,
            size: r.size,
            mtime: r.mtime,
            start,
            len: r.name.len() as u16,
            flags: flags(&r),
        });
        self.names.push_str(&r.name);
        Ok(())
    }
    pub fn finish(
        self,
        index: &mut Index,
        cursor: Cursor,
        cancel: impl Fn() -> bool,
    ) -> io::Result<()> {
        let result = self.build(index, cursor, cancel);
        if result.is_err() {
            index.ntfs.invalid = true;
        }
        result
    }
    fn build(self, index: &mut Index, cursor: Cursor, cancel: impl Fn() -> bool) -> io::Result<()> {
        if !valid_root(&self.root)
            || self.root_frn == 0
            || cursor.usn < 0
            || index.ntfs.cursors.contains_key(&self.root)
            || index.ntfs.refs.len() != index.entries.len()
            || index.ntfs.invalid
        {
            return Err(bad("invalid or duplicate NTFS volume"));
        }
        let root = index.directory_id(&self.root);
        index.ntfs.set_dir(root, self.root_frn);
        let mut folders = Map::<u64, usize>::default();
        let mut resolved = Map::<u64, u32>::default();
        resolved.insert(self.root_frn, root);
        for (i, r) in self.rows.iter().enumerate() {
            if r.flags & FOLDER != 0 {
                folders.insert(r.frn, i);
            }
        }
        // Resolve the ancestor graph in memory; records can arrive in any
        // order. An orphan can be a deleted parent or an NTFS metadata file.
        let mut chain = Vec::new();
        for (&frn, _) in &folders {
            if resolved.contains_key(&frn) {
                continue;
            }
            if cancel() {
                return Err(io::ErrorKind::Interrupted.into());
            }
            chain.clear();
            let mut current = frn;
            let mut parent = loop {
                if root_id(current) {
                    break root;
                }
                if let Some(&id) = resolved.get(&current) {
                    break id;
                }
                let Some(&i) = folders.get(&current) else {
                    break END;
                };
                if chain.len() > 32768 {
                    return Err(bad("cyclic MFT directory graph"));
                }
                chain.push(i);
                current = self.rows[i].parent;
            };
            for i in chain.drain(..).rev() {
                let row = &self.rows[i];
                if parent != END {
                    let path = index.dir_path(parent).joined(row.name(&self.names));
                    if path.len() > 131072 {
                        return Err(bad("NTFS path too long"));
                    }
                    if index.known_directory(&path) {
                        return Err(bad("duplicate MFT directory path"));
                    }
                    let id = index.directory_id(&path);
                    index.ntfs.set_dir(id, row.frn);
                    parent = id;
                }
                resolved.insert(row.frn, parent);
            }
        }
        drop(folders);
        let n = self.rows.len();
        index.entries.reserve_exact(n + n / 20);
        index.names.reserve(n + n / 20);
        index.ntfs.reserve(n + n / 20);
        let mut missed = 0usize;
        for (i, r) in self.rows.iter().enumerate() {
            if i & 8191 == 0 && cancel() {
                return Err(io::ErrorKind::Interrupted.into());
            }
            let parent = if root_id(r.parent) {
                root
            } else {
                resolved.get(&r.parent).copied().unwrap_or(END)
            };
            if parent == END {
                missed += 1;
                continue;
            }
            index.add(parent, r.name(&self.names), r.size, r.mtime, r.flags);
            index.ntfs.push(r.frn);
        }
        if missed > 128.max(n / 50) || (n > 0 && missed == n) {
            return Err(bad("too many unresolved MFT parent references"));
        }
        index.ntfs.cursors.insert(self.root, cursor);
        Ok(())
    }
}

impl Index {
    pub fn ntfs_cursor(&self, root: &str) -> Option<Cursor> {
        self.ntfs.cursors.get(root).copied()
    }

    fn aliases(&self, root: &str, frn: u64) -> Vec<u32> {
        let mut result = Vec::new();
        if self.ntfs.buckets.is_empty() {
            return result;
        }
        let mut id = self.ntfs.buckets[self.ntfs.slot(frn)];
        while id != END {
            let e = &self.entries[id as usize];
            if self.ntfs.refs[id as usize] == frn
                && !e.deleted()
                && self.parent(e).starts_with(root, false)
            {
                result.push(id);
            }
            id = self.ntfs.chains[id as usize];
        }
        result
    }

    fn parent_by_frn(&self, root: &str, frn: u64) -> Option<u32> {
        if root_id(frn) {
            return self.dir_index(root);
        }
        self.aliases(root, frn).into_iter().find_map(|id| {
            let e = &self.entries[id as usize];
            if e.is_dir() {
                self.dir_index(&self.path(e))
            } else {
                None
            }
        })
    }

    /// A live MFT read can already see a move whose parent is not yet
    /// covered by the fetched USN window. Check before detaching any rows so
    /// the caller can append another window without invalidating the index.
    pub fn parent_gaps(&self, root: &str, changes: &[Change]) -> Vec<u64> {
        let mut needed = Set::default();
        let mut supplied = Set::default();
        let mut superseded = Set::default();
        let mut removed = Set::default();

        // Work backwards so an already deleted temporary link cannot cause
        // a retry. Directory upserts replace their previous path; file
        // upserts can coexist at multiple names and must be checked separately.
        for change in changes.iter().rev() {
            match change {
                Change::Remove { frn, parent, name } => {
                    if *parent == 0 && name.is_empty() {
                        superseded.insert(*frn);
                        // A reset followed by no live names is authoritative
                        // even for a directory created after the checkpoint.
                        supplied.insert(*frn);
                    } else {
                        removed.insert((*frn, *parent, name.as_str()));
                    }
                }
                Change::Upsert(r) => {
                    if system_record(r.frn) || superseded.contains(&r.frn) {
                        continue;
                    }
                    if r.folder {
                        superseded.insert(r.frn);
                    }
                    if removed.contains(&(r.frn, r.parent, r.name.as_str())) {
                        continue;
                    }
                    if r.folder {
                        supplied.insert(r.frn);
                    }
                    if !system_record(r.parent) {
                        needed.insert(r.parent);
                    }
                }
            }
        }
        needed
            .into_iter()
            .filter(|parent| !supplied.contains(parent) && self.parent_by_frn(root, *parent).is_none())
            .collect()
    }

    fn record(&self, id: u32) -> Record {
        let e = &self.entries[id as usize];
        Record {
            frn: self.ntfs.refs[id as usize],
            parent: self.ntfs.dir_frn[e.parent as usize],
            name: self.name(e).to_owned(),
            mtime: e.mtime,
            size: e.size,
            folder: e.is_dir(),
            link: e.flags & LINK != 0,
        }
    }

    pub fn apply_delta(
        &mut self,
        root: &str,
        base: Cursor,
        next: Cursor,
        changes: Vec<Change>,
    ) -> io::Result<()> {
        if self.ntfs.invalid
            || self.ntfs_cursor(root) != Some(base)
            || base.journal == 0
            || base.serial != next.serial
            || base.journal != next.journal
            || next.usn < base.usn
        {
            return Err(bad("volume or USN journal changed; rebuild required"));
        }
        if let Err(e) = self.update(root, changes) {
            self.ntfs.invalid = true;
            return Err(e);
        }
        self.ntfs.cursors.insert(root.to_owned(), next);
        Ok(())
    }

    // Collapse redundant USN events by full FRN. One filename can vanish
    // while the other hard links remain; an empty remove clears all aliases.
    fn update(&mut self, root: &str, changes: Vec<Change>) -> io::Result<()> {
        // Track positive evidence that a directory is gone or outside the
        // indexed namespace. A single named unlink need not remove all links.
        let mut affected = Map::<u64, (Vec<u32>, Vec<Record>, bool)>::default();
        for change in changes {
            let frn = match &change {
                Change::Remove { frn, .. } => *frn,
                Change::Upsert(r) => r.frn,
            };
            if system_record(frn) {
                continue;
            }
            let (_, desired, reset) = affected.entry(frn).or_insert_with(|| {
                let old = self.aliases(root, frn);
                let current = old.iter().map(|id| self.record(*id)).collect();
                (old, current, false)
            });
            match change {
                Change::Remove { parent, name, .. } => {
                    if parent == 0 && name.is_empty() {
                        desired.clear();
                        *reset = true;
                    } else {
                        desired.retain(|r| r.parent != parent || r.name != name);
                    }
                }
                Change::Upsert(r) => {
                    if metadata_parent(r.parent) {
                        if r.folder {
                            desired.clear();
                            *reset = true;
                        }
                        continue;
                    }
                    validate(&r)?;
                    if r.folder {
                        desired.clear();
                    } else {
                        for existing in desired.iter_mut() {
                            existing.size = r.size;
                            existing.mtime = r.mtime;
                        }
                        desired.retain(|prev| prev.parent != r.parent || prev.name != r.name);
                    }
                    desired.push(r);
                }
            }
        }
        let mut remove = Set::default();
        let mut add = Vec::new();
        let mut removed_refs = Set::default();
        for (frn, (old, mut desired, reset)) in affected {
            if reset && desired.is_empty() {
                removed_refs.insert(frn);
            }
            for id in old {
                let e = self.entries[id as usize];
                let same = desired.iter().position(|r| {
                    r.parent == self.ntfs.dir_frn[e.parent as usize]
                        && r.name == self.name(&e)
                        && r.folder == e.is_dir()
                });
                if let Some(i) = same {
                    let r = desired.swap_remove(i);
                    if r.size != e.size || r.mtime != e.mtime || flags(&r) != e.flags {
                        let item = &mut self.entries[id as usize];
                        item.size = r.size;
                        item.mtime = r.mtime;
                        item.flags = flags(&r);
                        self.generation += 1;
                    }
                } else {
                    remove.insert(id);
                }
            }
            add.extend(desired);
        }
        self.relink(root, remove, add, removed_refs)
    }

    fn relink(
        &mut self,
        root: &str,
        mut remove: Set<u32>,
        mut add: Vec<Record>,
        mut removed_refs: Set<u64>,
    ) -> io::Result<()> {
        // Directory moves invalidate the descendant paths. Rebuild only those
        // subtrees from indexed records, including cross-parent/case renames.
        let moved: Set<_> = add.iter().filter(|r| r.folder).map(|r| r.frn).collect();
        let mut pending = Vec::new();
        for &id in &remove {
            if self.entries[id as usize].is_dir() {
                pending.push((id, moved.contains(&self.ntfs.refs[id as usize])));
            }
        }
        let mut removed_dirs = Vec::new();
        while let Some((id, keep)) = pending.pop() {
            let path = self.path(&self.entries[id as usize]);
            let Some(dir) = self.dir_index(&path) else {
                return Err(bad("missing directory mapping"));
            };
            removed_dirs.push(dir);
            if !keep {
                removed_refs.insert(self.ntfs.refs[id as usize]);
            }
            let mut cur = self.dir_head(dir);
            while cur != END {
                if remove.insert(cur) {
                    if keep {
                        add.push(self.record(cur));
                    }
                    if self.entries[cur as usize].is_dir() {
                        pending.push((cur, keep));
                    }
                }
                cur = self.entries[cur as usize].next;
            }
        }
        self.detach(&remove);
        for id in removed_dirs {
            self.retire_dir(id);
        }
        // A create can precede its parent in the journal or the MFT.
        // Parents added in this pass unblock the next pass without disk I/O.
        let before = self.entries.len();
        let mut touched = Set::default();
        while !add.is_empty() {
            let n = add.len();
            let mut deferred = Vec::new();
            for r in add {
                if removed_refs.contains(&r.parent) {
                    // New subdirectories can also disappear before the
                    // journal tail. Propagate only through this directory,
                    // never through a file's surviving hard links.
                    if r.folder {
                        removed_refs.insert(r.frn);
                    }
                    continue;
                }
                let Some(parent) = self.parent_by_frn(root, r.parent) else {
                    deferred.push(r);
                    continue;
                };
                if r.folder {
                    let path = self.dir_path(parent).joined(&r.name);
                    if path.len() > 131072 || self.known_directory(&path) {
                        return Err(bad("invalid or conflicting directory move"));
                    }
                    let id = self.directory_id(&path);
                    self.ntfs.set_dir(id, r.frn);
                }
                self.add(parent, &r.name, r.size, r.mtime, flags(&r));
                self.ntfs.push(r.frn);
                touched.insert(parent);
            }
            if deferred.len() == n {
                return Err(bad("无法确认变更记录的父目录"));
            }
            add = deferred;
        }
        self.check_paths(touched, before, || false)
    }

    // An atomic replace can be observed before the old FRN's delete arrives.
    // The new name supersedes just that path, not the old file's other links.
    // Never guess between conflicting fresh observations or directory trees.
    fn check_paths(
        &mut self,
        parents: impl IntoIterator<Item = u32>,
        before: usize,
        cancel: impl Fn() -> bool,
    ) -> io::Result<()> {
        let mut stale = Set::default();
        let mut seen = Map::<&str, u32>::default();
        for parent in parents {
            if cancel() {
                return Err(io::ErrorKind::Interrupted.into());
            }
            let mut id = self.dir_head(parent);
            if id == END || self.entries[id as usize].next == END {
                continue;
            }
            // Children are linked newest-first. Check each parent once even
            // when a whole subtree moves in the same batch.
            while id != END {
                let e = &self.entries[id as usize];
                let name = self.name(e);
                if let Some(&newer) = seen.get(name) {
                    let same = self.ntfs.refs[newer as usize] == self.ntfs.refs[id as usize];
                    let replaced = newer as usize >= before && (id as usize) < before;
                    if e.is_dir() || self.entries[newer as usize].is_dir() || !(same || replaced) {
                        return Err(bad("conflicting NTFS path identities"));
                    }
                    stale.insert(id);
                } else if before == self.entries.len() || id as usize >= before {
                    seen.insert(name, id);
                }
                id = e.next;
            }
            if seen.capacity() > 512 {
                seen = Map::default();
            } else {
                seen.clear();
            }
        }
        if !stale.is_empty() {
            self.detach(&stale);
        }
        Ok(())
    }

    // A rolling MFT read or an older checkpoint can contain both sides of
    // a replacement. Give journal replay a chance to resolve it first.
    pub fn verify_ntfs_paths(&mut self, cancel: impl Fn() -> bool) -> io::Result<()> {
        self.check_paths(
            0..self.ntfs.dir_frn.len() as u32,
            self.entries.len(),
            cancel,
        )
    }

    fn detach(&mut self, remove: &Set<u32>) {
        let parents: Set<_> = remove
            .iter()
            .map(|id| self.entries[*id as usize].parent)
            .collect();
        for parent in parents {
            let mut cur = self.dir_head(parent);
            let mut prev = END;
            while cur != END {
                let e = self.entries[cur as usize];
                if remove.contains(&cur) {
                    if prev == END {
                        self.set_head(parent, e.next);
                    } else {
                        self.entries[prev as usize].next = e.next;
                    }
                    self.mark_deleted(cur);
                    self.ntfs.unlink(cur);
                } else {
                    prev = cur;
                }
                cur = e.next;
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    const ROOT: u64 = (5 << 48) | 5;

    fn cursor(usn: i64) -> Cursor {
        Cursor {
            serial: 13,
            journal: 42,
            usn,
        }
    }
    fn record(frn: u64, parent: u64, name: &str, folder: bool) -> Record {
        Record {
            frn,
            parent,
            name: name.into(),
            size: if folder { 0 } else { 12 },
            mtime: 110,
            folder,
            link: false,
        }
    }
    fn delete(frn: u64, parent: u64, name: &str) -> Change {
        Change::Remove {
            frn,
            parent,
            name: name.into(),
        }
    }
    fn base(index: &mut Index, root: &str, c: Cursor) {
        let mut builder = Builder::new(root);
        for r in [
            record(100, 21, "one.txt", false),
            record(100, ROOT, "second.txt", false),
            record(21, 20, "nested", true),
            record(20, ROOT, "a", true),
            record(22, ROOT, "b", true),
            record(111, 22, "other.txt", false),
            record(ROOT, ROOT, ".", true),
        ] {
            builder.push(r).unwrap();
        }
        builder.finish(index, c, || false).unwrap();
    }
    fn paths(index: &Index) -> Vec<String> {
        let mut all = index
            .entries
            .iter()
            .filter(|e| !e.deleted())
            .map(|e| index.path(e))
            .collect::<Vec<_>>();
        all.sort();
        assert_eq!(all.len(), index.count());
        all
    }

    #[test]
    fn parent_preflight_is_read_only_and_accepts_out_of_order_ancestors() {
        let mut i = Index::default();
        base(&mut i, "C:\\", cursor(1));
        let before = paths(&i);
        let mut changes = vec![Change::Upsert(record(501, 502, "file", false))];
        assert!(!i.parent_gaps("C:\\", &changes).is_empty());
        changes.push(Change::Upsert(record(502, 503, "child", true)));
        assert!(!i.parent_gaps("C:\\", &changes).is_empty());
        changes.push(Change::Upsert(record(503, 22, "parent", true)));
        assert!(i.parent_gaps("C:\\", &changes).is_empty());
        assert_eq!(paths(&i), before);
        assert_eq!(i.ntfs_cursor("C:\\"), Some(cursor(1)));
        i.apply_delta("C:\\", cursor(1), cursor(2), changes)
            .unwrap();
        assert!(paths(&i).contains(&"C:\\b\\parent\\child\\file".to_owned()));
    }

    #[test]
    fn parent_preflight_matches_link_removals_and_folder_replacements() {
        let mut i = Index::default();
        base(&mut i, "C:\\", cursor(1));
        let mut changes = vec![
            Change::Upsert(record(100, 999, "temp", false)),
            Change::Upsert(record(100, 22, "live", false)),
        ];
        assert!(!i.parent_gaps("C:\\", &changes).is_empty());
        changes.push(delete(100, 999, "temp"));
        assert!(i.parent_gaps("C:\\", &changes).is_empty());
        changes.push(Change::Upsert(record(100, 999, "temp", false)));
        assert!(!i.parent_gaps("C:\\", &changes).is_empty());
        changes.push(delete(100, 0, ""));
        changes.push(Change::Upsert(record(20, 999, "temporary", true)));
        assert!(!i.parent_gaps("C:\\", &changes).is_empty());
        changes.push(Change::Upsert(record(20, ROOT, "now", true)));
        assert!(i.parent_gaps("C:\\", &changes).is_empty());
    }

    #[test]
    fn parent_preflight_checks_volume_sequence_type_and_metadata() {
        let mut i = Index::default();
        base(&mut i, "C:\\", cursor(1));
        let child = |parent| Change::Upsert(record(212, parent, "x", false));
        assert!(i.parent_gaps("C:\\", &[]).is_empty());
        assert!(i.parent_gaps("C:\\", &[child(ROOT), child(11), delete(500, 999, "x")]).is_empty());
        assert!(i.parent_gaps("C:\\", &[child(20)]).is_empty());
        assert!(!i.parent_gaps("D:\\", &[child(20)]).is_empty());
        assert!(!i.parent_gaps("C:\\", &[child(20 + (1 << 48))]).is_empty());
        assert!(!i.parent_gaps("C:\\", &[child(100)]).is_empty());
        assert!(!i.parent_gaps(
            "C:\\",
            &[child(800), Change::Upsert(record(800, ROOT, "file", false))]
        ).is_empty());
        assert!(!i.parent_gaps(
            "C:\\",
            &[
                child(800),
                Change::Upsert(record(800, ROOT, "folder", true)),
                delete(800, ROOT, "folder")
            ]
        ).is_empty());
    }

    #[test]
    fn unindexed_deleted_subtrees_do_not_force_a_rescan_or_hide_other_links() {
        for ancestor in [20, 700] {
            for reverse in [false, true] {
                let mut i = Index::default();
                base(&mut i, "C:\\", cursor(1));
                let mut changes = vec![
                    delete(ancestor, 0, ""),
                    Change::Upsert(record(501, ancestor, "gone", true)),
                    Change::Upsert(record(502, 501, "nested", true)),
                    Change::Upsert(record(503, 502, "orphan", false)),
                    Change::Upsert(record(503, 22, "surviving-link", false)),
                ];
                if reverse {
                    changes.reverse();
                }
                assert!(i.parent_gaps("C:\\", &changes).is_empty());
                i.apply_delta("C:\\", cursor(1), cursor(2), changes).unwrap();
                let after = paths(&i);
                assert!(after.contains(&"C:\\b\\surviving-link".into()));
                assert!(after.contains(&"C:\\second.txt".into()));
                assert!(!after.iter().any(|p| p.contains("gone") || p.contains("orphan")));
                assert_eq!(after.len(), if ancestor == 20 { 4 } else { 7 });
            }
        }
    }

    #[test]
    fn reset_then_recreate_and_reused_slots_are_not_tombstones() {
        let mut i = Index::default();
        base(&mut i, "C:\\", cursor(1));
        let reused = (1 << 48) | 700;
        let mut events = vec![
            delete(700, 0, ""),
            Change::Upsert(record(501, 700, "dead", false)),
            Change::Upsert(record(502, reused, "alive", false)),
        ];
        assert_eq!(i.parent_gaps("C:\\", &events), [reused]);
        events.extend([delete(reused, 0, ""), Change::Upsert(record(reused, 22, "live", true))]);
        assert!(i.parent_gaps("C:\\", &events).is_empty());
        i.apply_delta("C:\\", cursor(1), cursor(2), events).unwrap();
        assert!(paths(&i).contains(&"C:\\b\\live\\alive".into()));
        assert!(i.aliases("C:\\", 501).is_empty());
    }

    #[test]
    fn unordered_mft_rename_subtree_hardlinks_and_compaction() {
        let mut i = Index::default();
        base(&mut i, "C:\\", cursor(10));
        base(&mut i, "D:\\", cursor(10));
        assert_eq!(i.count(), 12);
        i.apply_delta(
            "C:\\",
            cursor(10),
            cursor(20),
            vec![
                delete(20, ROOT, "a"),
                Change::Upsert(record(20, 22, "新名字", true)),
            ],
        )
        .unwrap();
        let all = paths(&i);
        assert!(all.contains(&"C:\\b\\新名字\\nested\\one.txt".to_owned()));
        assert!(all.contains(&"D:\\a\\nested\\one.txt".to_owned()));
        i.compact();
        i.apply_delta(
            "C:\\",
            cursor(20),
            cursor(30),
            vec![
                delete(100, 0, ""),
                Change::Upsert(record(100, 21, "another.txt", false)),
            ],
        )
        .unwrap();
        assert_eq!(i.count(), 11);
        assert!(paths(&i).contains(&"C:\\b\\新名字\\nested\\another.txt".to_owned()));
        assert_eq!(i.aliases("C:\\", 100).len(), 1);
        assert_eq!(i.aliases("D:\\", 100).len(), 2);
        i.apply_delta("C:\\", cursor(30), cursor(40), vec![delete(22, ROOT, "b")])
            .unwrap();
        assert_eq!(i.count(), 6);
        assert_eq!(i.ntfs_cursor("D:\\"), Some(cursor(10)));
    }

    #[test]
    fn replacement_drops_only_the_exact_old_path_and_survives_late_delete() {
        let mut i = Index::default();
        base(&mut i, "C:\\", cursor(1));
        base(&mut i, "D:\\", cursor(1));
        i.apply_delta(
            "C:\\",
            cursor(1),
            cursor(2),
            vec![
                Change::Upsert(record(500, ROOT, "second.txt", false)),
                Change::Upsert(record(501, ROOT, "Second.txt", false)),
            ],
        )
        .unwrap();
        assert_eq!(i.count(), 13);
        assert_eq!(i.aliases("C:\\", 100).len(), 1);
        assert_eq!(i.aliases("D:\\", 100).len(), 2);
        assert_eq!(i.aliases("C:\\", 500).len(), 1);
        i.apply_delta(
            "C:\\",
            cursor(2),
            cursor(3),
            vec![delete(100, ROOT, "second.txt")],
        )
        .unwrap();
        i.compact();
        i.verify_ntfs_paths(|| false).unwrap();
        assert_eq!(i.count(), 13);
        assert_eq!(i.names.counts.iter().sum::<u32>(), 13);
        assert_eq!(
            paths(&i).iter().filter(|s| *s == "C:\\second.txt").count(),
            1
        );
        assert_eq!(i.aliases("C:\\", 500).len(), 1);
    }

    #[test]
    fn validate_paths_after_replay_preserves_links_and_rejects_ambiguous_claims() {
        let mut i = Index::default();
        let mut builder = Builder::new("C:\\");
        for r in [
            record(200, ROOT, "a", false),
            record(200, ROOT, "a", false),
            record(200, ROOT, "b", false),
        ] {
            builder.push(r).unwrap();
        }
        builder.finish(&mut i, cursor(1), || false).unwrap();
        i.verify_ntfs_paths(|| false).unwrap();
        assert_eq!(paths(&i), ["C:\\a", "C:\\b"]);
        assert_eq!(i.aliases("C:\\", 200).len(), 2);
        let parent = i.dir_index("C:\\").unwrap();
        i.add(parent, "b", 0, 0, 0);
        i.ntfs.push(201);
        assert!(i.verify_ntfs_paths(|| false).is_err());
        i.apply_delta("C:\\", cursor(1), cursor(2), vec![delete(200, ROOT, "b")])
            .unwrap();
        i.verify_ntfs_paths(|| false).unwrap();
        assert_eq!(i.aliases("C:\\", 200).len(), 1);
        assert_eq!(i.aliases("C:\\", 201).len(), 1);
    }

    #[test]
    fn moves_out_of_deleted_tree_and_handles_reused_record_numbers() {
        let mut i = Index::default();
        base(&mut i, "X:\\", cursor(1));
        let reused = 111 + (2 << 48);
        i.apply_delta(
            "X:\\",
            cursor(1),
            cursor(2),
            vec![
                delete(20, ROOT, "a"),
                Change::Upsert(record(21, 33, "moved", true)),
                Change::Upsert(record(33, ROOT, "created", true)),
                delete(111, 22, "other.txt"),
                Change::Upsert(record(reused, 22, "other.txt", false)),
            ],
        )
        .unwrap();
        assert!(paths(&i).contains(&"X:\\created\\moved\\one.txt".into()));
        assert!(i.aliases("X:\\", 111).is_empty());
        assert_eq!(i.aliases("X:\\", reused).len(), 1);
        let before = paths(&i);
        assert!(i.apply_delta("X:\\", cursor(1), cursor(3), vec![]).is_err());
        assert_eq!(paths(&i), before);
        let bad = Cursor {
            journal: 41,
            ..cursor(3)
        };
        assert!(i.apply_delta("X:\\", cursor(2), bad, vec![]).is_err());
        assert_eq!(i.ntfs_cursor("X:\\"), Some(cursor(2)));
    }

    #[test]
    fn atomic_snapshot_restores_identity_and_rejects_failed_update() {
        let mut i = Index::default();
        let roots = vec!["E:\\".to_owned()];
        base(&mut i, &roots[0], cursor(1));
        let path = std::env::temp_dir().join(format!(
            "fluentfind-ntfs-{}-{}.ntfs",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        i.save_ntfs(&path, &roots, 1, || false).unwrap();
        assert!(Index::load(&path, &roots, || false).is_err());
        let mut j = Index::load_ntfs(&path, &roots, || false).unwrap();
        assert_eq!(paths(&i), paths(&j));
        j.apply_delta(
            "E:\\",
            cursor(1),
            cursor(2),
            vec![delete(100, ROOT, "second.txt")],
        )
        .unwrap();
        assert_eq!(j.count(), 5);
        assert!(j.save_ntfs(&path, &roots, 2, || true).is_err());
        let before = Index::load_ntfs(&path, &roots, || false).unwrap();
        assert_eq!(before.ntfs_cursor("E:\\"), Some(cursor(1)));
        assert_eq!(before.count(), 6);
        j.save_ntfs(&path, &roots, 3, || false).unwrap();
        let mut j = Index::load_ntfs(&path, &roots, || false).unwrap();
        assert_eq!(j.count(), 5);
        assert!(j
            .apply_delta(
                "E:\\",
                cursor(2),
                cursor(3),
                vec![Change::Upsert(record(22, 999, "broken", true))]
            )
            .is_err());
        assert!(j.save_ntfs(&path, &roots, 4, || false).is_err());
        let after = Index::load_ntfs(&path, &roots, || false).unwrap();
        assert_eq!(after.ntfs_cursor("E:\\"), Some(cursor(2)));
        assert_eq!(after.count(), 5);
        let mut corrupt = fs::read(&path).unwrap();
        // A syntactically valid filename change still invalidates the snapshot.
        let at = corrupt.windows(7).position(|s| s == b"one.txt").unwrap();
        corrupt[at] = b'z';
        fs::write(&path, corrupt).unwrap();
        assert!(Index::load_ntfs(&path, &roots, || false).is_err());
        fs::remove_file(path).unwrap();
    }

    #[test]
    fn no_journal_fallback_keeps_other_volumes_aligned() {
        let mut i = Index::default();
        base(
            &mut i,
            "C:\\",
            Cursor {
                journal: 0,
                ..cursor(0)
            },
        );
        base(&mut i, "E:\\", cursor(1));
        i.reconcile(
            crate::index::Listing {
                dir: "C:\\".into(),
                files: vec![crate::index::File {
                    name: "placeholder".into(),
                    size: 3,
                    mtime: 0,
                    folder: false,
                    link: false,
                }],
            },
            None,
        );
        i.apply_delta(
            "E:\\",
            cursor(1),
            cursor(2),
            vec![Change::Upsert(record(99, 22, "hello", false))],
        )
        .unwrap();
        i.compact();
        assert_eq!(i.aliases("E:\\", 99).len(), 1);
        assert!(paths(&i).contains(&"E:\\b\\hello".into()));
    }
}
