//! Metadata-only NTFS reader. No filesystem mutation, journal creation or elevation.
//! DeviceIoControl layouts correspond to winioctl.h (NTFS_VOLUME_DATA_BUFFER,
//! NTFS_FILE_RECORD_OUTPUT_BUFFER, MFT_ENUM_DATA_V0 and USN_JOURNAL_DATA_V0).
//! References:
//! - https://learn.microsoft.com/windows/win32/devnotes/master-file-table
//! - https://learn.microsoft.com/windows/win32/api/winioctl/ni-winioctl-fsctl_get_ntfs_file_record
//! - https://learn.microsoft.com/windows/win32/fileio/walking-a-buffer-of-change-journal-records
#[path = "volume/format.rs"]
mod format;
#[path = "volume/journal.rs"]
mod journal;
#[cfg(test)]
#[path = "volume/tests.rs"]
mod tests;

use crate::records::{Change, Cursor, Record};
use format::{dword, quad, ListData, Parsed, Run, SLOT};
use std::{
    fs::{File, OpenOptions},
    io::{self, Result},
    os::windows::{
        fs::{FileExt, OpenOptionsExt},
        io::AsRawHandle,
    },
    ptr,
};
use windows_sys::Win32::System::IO::DeviceIoControl;

// Read/query control codes from the Windows SDK. None require write access.
const GET_VOLUME: u32 = 0x90064;
const GET_RECORD: u32 = 0x90068;
const ENUM_USN: u32 = 0x900b3;
const READ_USN: u32 = 0x900bb;
const QUERY_USN: u32 = 0x900f4;
const BLOCK: usize = 4 * 1024 * 1024;

fn bad(msg: &'static str) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, msg)
}
fn control(file: &File, code: u32, input: &[u8], output: &mut [u8]) -> Result<usize> {
    let mut used = 0;
    // SAFETY: synchronous handle, both buffers remain alive, pointers and byte
    // counts derive from the same slices. No driver references outlive the call.
    let ok = unsafe {
        DeviceIoControl(
            file.as_raw_handle(),
            code,
            if input.is_empty() {
                ptr::null()
            } else {
                input.as_ptr().cast()
            },
            input.len() as u32,
            output.as_mut_ptr().cast(),
            output.len() as u32,
            &mut used,
            ptr::null_mut(),
        )
    };
    if ok == 0 {
        return Err(io::Error::last_os_error());
    }
    if used as usize > output.len() {
        return Err(bad("invalid ioctl length"));
    }
    Ok(used as usize)
}

#[derive(Clone, Copy)]
struct Geometry {
    serial: u64,
    sector: usize,
    cluster: u64,
    record: usize,
    total_clusters: u64,
    mft_bytes: u64,
    first_lcn: u64,
}

impl Geometry {
    fn read(file: &File) -> Result<Self> {
        let mut info = [0u8; 128];
        let n = control(file, GET_VOLUME, &[], &mut info)?;
        Self::from_info(&info[..n])
    }
    fn from_info(info: &[u8]) -> Result<Self> {
        let g = Self {
            serial: quad(info, 0)?,
            sector: dword(info, 40)? as usize,
            cluster: dword(info, 44)? as u64,
            record: dword(info, 48)? as usize,
            total_clusters: quad(info, 16)?,
            mft_bytes: quad(info, 56)?,
            first_lcn: quad(info, 64)?,
        };
        if !g.sector.is_power_of_two()
            || !(512..=65536).contains(&g.sector)
            || !g.cluster.is_power_of_two()
            || !(g.sector as u64..=2 * 1024 * 1024).contains(&g.cluster)
            || !g.record.is_power_of_two()
            || !(512..=65536).contains(&g.record)
            || g.first_lcn >= g.total_clusters
            || g.mft_bytes < g.record as u64
            || g.mft_bytes % g.record as u64 != 0
            || g.mft_bytes / g.record as u64 > SLOT
            || g.total_clusters > i64::MAX as u64 / g.cluster
            || g.mft_bytes > g.total_clusters * g.cluster
        {
            return Err(bad("invalid NTFS volume geometry"));
        }
        Ok(g)
    }

    fn validated(&self, mut map: Vec<Run>, len: u64) -> Result<Vec<Run>> {
        map.sort_unstable_by_key(|r| r.vcn);
        let mut expected = 0u64;
        for run in &map {
            if run.vcn != expected
                || run.lcn >= self.total_clusters
                || run.len == 0
                || run.len > self.total_clusters - run.lcn
                || run.len > self.total_clusters - expected
            {
                return Err(bad("out-of-range NTFS extent"));
            }
            expected += run.len;
        }
        if expected * self.cluster < len {
            return Err(bad("short metadata extent map"));
        }
        Ok(map)
    }
}

// Volume handles may behave as unbuffered devices even without FILE_FLAG_NO_BUFFERING.
struct Block {
    storage: Vec<u8>,
    offset: usize,
    len: usize,
}
impl Block {
    fn new(len: usize, sector: usize) -> Self {
        let len = len.next_multiple_of(sector);
        let alignment = sector.max(4096);
        let storage = vec![0u8; len + alignment];
        let offset = storage.as_ptr().align_offset(alignment);
        Self {
            storage,
            offset,
            len,
        }
    }
    fn bytes(&mut self) -> &mut [u8] {
        &mut self.storage[self.offset..self.offset + self.len]
    }
}

fn read_device(file: &File, offset: u64, out: &mut [u8]) -> Result<()> {
    if file.seek_read(out, offset)? != out.len() {
        return Err(io::Error::new(
            io::ErrorKind::UnexpectedEof,
            "short NTFS device read",
        ));
    }
    Ok(())
}

// A logical FILE record can straddle fragmented physical runs. Assemble a
// complete logical block before parsing, instead of trimming each extent.
fn read_mapped(
    file: &File,
    g: Geometry,
    map: &[Run],
    mut position: u64,
    mut out: &mut [u8],
) -> Result<()> {
    let mut i = map.partition_point(|r| (r.vcn + r.len) * g.cluster <= position);
    while !out.is_empty() {
        let run = map.get(i).ok_or_else(|| bad("missing metadata extent"))?;
        let inside = position
            .checked_sub(run.vcn * g.cluster)
            .ok_or_else(|| bad("extent gap"))?;
        let len = (run.len * g.cluster - inside).min(out.len() as u64) as usize;
        read_device(file, run.lcn * g.cluster + inside, &mut out[..len])?;
        position += len as u64;
        out = &mut out[len..];
        i += 1;
    }
    Ok(())
}

pub struct Volume {
    file: File,
    geometry: Geometry,
    method: &'static str,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Lookup {
    Entry,
    Parent,
    Extents,
}

impl Volume {
    pub fn open(drive: u8) -> Result<Self> {
        if !drive.is_ascii_alphabetic() {
            return Err(io::Error::new(
                io::ErrorKind::InvalidInput,
                "expected a drive letter",
            ));
        }
        let path = format!(r"\\.\{}:", char::from(drive.to_ascii_uppercase()));
        let file = OpenOptions::new()
            .read(true)
            .share_mode(1 | 2 | 4)
            .open(path)?;
        let geometry = Geometry::read(&file)?;
        Ok(Self {
            file,
            geometry,
            method: "mft",
        })
    }

    pub fn method(&self) -> &'static str {
        self.method
    }

    // GET_NTFS_FILE_RECORD searches downwards. Returning the predecessor would
    // attach unrelated metadata to a deleted or recycled FRN.
    fn kernel_record(&self, slot: u64, kind: Lookup) -> Result<Option<Parsed>> {
        let mut out = vec![0u8; self.geometry.record + 16];
        let slot = slot & SLOT;
        let n = match control(&self.file, GET_RECORD, &slot.to_le_bytes(), &mut out) {
            // An ambiguous I/O failure must never authorize pruning a subtree.
            Err(e) if kind != Lookup::Parent && matches!(e.raw_os_error(), Some(2 | 38 | 1168)) => {
                return Ok(None);
            }
            other => other?,
        };
        format::from_ioctl(
            &mut out[..n],
            slot,
            self.geometry.record,
            kind == Lookup::Extents,
        )
    }

    fn gather(&self, parsed: &mut Parsed, mapping: bool) -> Result<()> {
        let Some(list) = parsed.list.take() else {
            return Ok(());
        };
        let refs = match list {
            ListData::Resident(bytes) => format::extensions(&bytes, parsed.frn)?,
            ListData::External(size, runs) => {
                if size == 0 || size > 4 * 1024 * 1024 {
                    return Err(bad("invalid attribute list size"));
                }
                let g = self.geometry;
                let map = g.validated(runs, size)?;
                let mut block = Block::new(size as usize, g.sector);
                read_mapped(&self.file, g, &map, 0, block.bytes())?;
                format::extensions(&block.bytes()[..size as usize], parsed.frn)?
            }
        };
        let kind = if mapping {
            Lookup::Extents
        } else {
            Lookup::Entry
        };
        for frn in refs {
            let ext = self
                .kernel_record(frn, kind)?
                .ok_or_else(|| bad("missing attribute extension"))?;
            if ext.frn != frn {
                return Err(bad("recycled attribute extension"));
            }
            parsed.merge(ext)?;
        }
        Ok(())
    }

    fn latest(&self, frn: u64, kind: Lookup) -> Result<Option<Parsed>> {
        let Some(mut r) = self.kernel_record(frn, kind)? else {
            return Ok(None);
        };
        if r.frn != frn {
            return Ok(None);
        }
        if kind == Lookup::Parent && (r.base != 0 || !r.folder) {
            return Err(bad("parent is not a directory base record"));
        }
        if r.base != 0 {
            return Ok(None);
        }
        self.gather(&mut r, false)?;
        Ok(Some(r))
    }

    // Resolve just one sequence-bearing directory reference. The engine
    // controls the chain depth and stops at an indexed or excluded ancestor.
    pub fn parent(&self, frn: u64) -> Result<Option<Record>> {
        if frn & SLOT < 16 {
            return Err(bad("reserved parent reference"));
        }
        self.latest(frn, Lookup::Parent)?
            .map(|r| r.into_parent(frn))
            .transpose()
    }

    fn layout(&self) -> Result<Vec<Run>> {
        let g = self.geometry;
        let mut first = Block::new(g.record, g.sector);
        read_device(&self.file, g.first_lcn * g.cluster, first.bytes())?;
        let mut root = format::parse(&mut first.bytes()[..g.record], 0, false, true)?
            .ok_or_else(|| bad("missing MFT base record"))?;
        self.gather(&mut root, true)?;
        let map = g.validated(root.mapping, g.mft_bytes)?;
        if map.first().map(|r| r.lcn) != Some(g.first_lcn) {
            return Err(bad("MFT runlist disagrees with NTFS volume data"));
        }
        Ok(map)
    }

    pub fn scan(&mut self, emit: impl FnMut(Record) -> Result<()>) -> Result<()> {
        // A cached handle can outlive MFT growth between scans.
        self.geometry = Geometry::read(&self.file)?;
        self.scan_current(emit)
    }

    fn scan_current(&mut self, mut emit: impl FnMut(Record) -> Result<()>) -> Result<()> {
        self.method = "mft";
        let g = self.geometry;
        let map = match self.layout() {
            Ok(m) => m,
            Err(e) => {
                eprintln!("NTFS extent scan unavailable ({e}), using FSCTL_ENUM_USN_DATA");
                self.method = "enum";
                return self.enumerate(&mut emit);
            }
        };
        let mut block = Block::new(BLOCK, g.sector);
        let mut offset = 0;
        while offset < g.mft_bytes {
            let count = (g.mft_bytes - offset).min(BLOCK as u64) as usize;
            let raw = &mut block.bytes()[..count.next_multiple_of(g.sector)];
            if let Err(e) = read_mapped(&self.file, g, &map, offset, raw) {
                // Never restart after emitting a prefix: callers must not receive duplicate rows.
                if offset != 0 {
                    return Err(e);
                }
                self.method = "enum";
                return self.enumerate(&mut emit);
            }
            for (index, buf) in raw[..count].chunks_exact_mut(g.record).enumerate() {
                let slot = offset / g.record as u64 + index as u64;
                let parsed = format::parse(buf, slot, false, false).and_then(|mut r| {
                    if let Some(ref mut base) = r {
                        self.gather(base, false)?;
                    }
                    Ok(r)
                });
                let base = match parsed {
                    Ok(r) => r,
                    Err(_) => {
                        // A live write can tear a sector, or move an attribute extension.
                        let Some(mut fresh) = self.kernel_record(slot, Lookup::Entry)? else {
                            continue;
                        };
                        if fresh.base != 0 {
                            continue;
                        }
                        self.gather(&mut fresh, false)?;
                        Some(fresh)
                    }
                };
                if let Some(record) = base {
                    for row in record.records() {
                        emit(row)?;
                    }
                }
            }
            offset += count as u64;
        }
        Ok(())
    }

    fn enumerate(&self, emit: &mut impl FnMut(Record) -> Result<()>) -> Result<()> {
        let mut pos = 0u64;
        let mut arg = [0u8; 24];
        arg[16..].copy_from_slice(&i64::MAX.to_le_bytes());
        let mut block = vec![0u8; 256 * 1024];
        loop {
            arg[..8].copy_from_slice(&pos.to_le_bytes());
            let n = match control(&self.file, ENUM_USN, &arg, &mut block) {
                Err(e) if e.raw_os_error() == Some(38) => break,
                result => result?,
            };
            let next = journal::walk(&block[..n], |event| {
                if let Some(record) = self.latest(event.frn, Lookup::Entry)? {
                    for row in record.records() {
                        emit(row)?;
                    }
                }
                Ok(())
            })?;
            if next <= pos {
                return Err(bad("non-advancing MFT enumeration"));
            }
            pos = next;
        }
        Ok(())
    }

    fn journal(&self) -> Result<journal::State> {
        let mut info = [0u8; 128];
        let n = match control(&self.file, QUERY_USN, &[], &mut info) {
            Err(e) if e.raw_os_error() == Some(1179) => {
                return Ok(journal::State::absent(self.geometry.serial));
            }
            result => result?,
        };
        journal::state(self.geometry.serial, &info[..n])
    }

    pub fn cursor(&self) -> Result<Cursor> {
        Ok(self.journal()?.cursor)
    }
    pub fn valid(&self, base: Cursor) -> Result<bool> {
        Ok(self.journal()?.accepts(base))
    }

    pub fn changes(&mut self, base: Cursor) -> Result<(Cursor, Vec<Change>)> {
        let state = self.journal()?;
        if !state.accepts(base) {
            return Err(bad("USN checkpoint expired, rescan required"));
        }
        if base == state.cursor {
            return Ok((base, Vec::new()));
        }
        let mut arg = [0u8; 40];
        arg[..8].copy_from_slice(&base.usn.to_le_bytes());
        arg[8..12].copy_from_slice(&u32::MAX.to_le_bytes());
        // ReturnOnlyOnClose, Timeout and BytesToWaitFor remain zero.
        arg[32..40].copy_from_slice(&base.journal.to_le_bytes());
        let mut block = vec![0u8; 64 * 1024];
        let n = control(&self.file, READ_USN, &arg, &mut block)?;
        journal::batch(&block[..n], base, |frn| self.latest(frn, Lookup::Entry))
    }
}
