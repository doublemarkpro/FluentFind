//! Shared vocabulary for local, metadata-only NTFS indexing.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Cursor {
    pub serial: u64,
    pub journal: u64,
    pub usn: i64,
}
#[derive(Clone, Debug)]
pub struct Record {
    pub frn: u64,
    pub parent: u64,
    pub name: String,
    pub size: u64,
    pub mtime: i64,
    pub folder: bool,
    pub link: bool,
}
#[derive(Clone, Debug)]
pub enum Change {
    // A zero parent and empty name identify all hard links of this FRN.
    Remove { frn: u64, parent: u64, name: String },
    Upsert(Record),
}
