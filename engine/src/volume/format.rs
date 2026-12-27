//! NTFS disk layout. Byte offsets follow MS-FSCC and Microsoft's NTFS Developer Notes.
//! This parser never casts the caller's byte buffer to a packed or aligned Rust type.
use super::{bad, Record};
use std::io::{self, Result};

pub(super) const SLOT: u64 = 0x0000_ffff_ffff_ffff;
pub(super) const LIST: u32 = 0x20;
pub(super) const DATA: u32 = 0x80;
const FILE_NAME: u32 = 0x30;

fn bytes(buf: &[u8], at: usize, n: usize) -> Result<&[u8]> {
    buf.get(at..at.saturating_add(n))
        .ok_or_else(|| bad("truncated NTFS structure"))
}
pub(super) fn word(b: &[u8], at: usize) -> Result<u16> {
    Ok(u16::from_le_bytes(bytes(b, at, 2)?.try_into().unwrap()))
}
pub(super) fn dword(b: &[u8], at: usize) -> Result<u32> {
    Ok(u32::from_le_bytes(bytes(b, at, 4)?.try_into().unwrap()))
}
pub(super) fn quad(b: &[u8], at: usize) -> Result<u64> {
    Ok(u64::from_le_bytes(bytes(b, at, 8)?.try_into().unwrap()))
}
fn unix(ticks: u64) -> i64 {
    if ticks == 0 {
        0
    } else {
        (ticks / 10_000_000) as i64 - 11_644_473_600
    }
}

pub(super) fn name(buf: &[u8]) -> Result<String> {
    if buf.is_empty() || buf.len() > 510 || buf.len() % 2 != 0 {
        return Err(bad("invalid component length"));
    }
    let mut result = String::with_capacity(buf.len() / 2);
    for value in char::decode_utf16(
        buf.chunks_exact(2)
            .map(|p| u16::from_le_bytes([p[0], p[1]])),
    ) {
        let ch = value.map_err(|_| bad("invalid UTF-16 component"))?;
        if matches!(ch, '\0' | '/' | '\\' | ':') {
            return Err(bad("invalid component"));
        }
        result.push(ch);
    }
    if result == ".." {
        return Err(bad("invalid parent component"));
    }
    Ok(result)
}

// Disk blocks retain the sector markers. FSCTL_GET_NTFS_FILE_RECORD can
// supply an in-memory record that NTFS has already unprotected.
fn restore(buf: &mut [u8], kernel: bool) -> Result<()> {
    let start = word(buf, 4)? as usize;
    let count = word(buf, 6)? as usize;
    let attrs = word(buf, 20)? as usize;
    if start < 42
        || count < 2
        || start + count * 2 > attrs
        || attrs > buf.len()
        || buf.len() % (count - 1) != 0
    {
        return Err(bad("invalid update sequence array"));
    }
    let step = buf.len() / (count - 1);
    if !step.is_power_of_two() || !(512..=4096).contains(&step) || start + count * 2 > step - 2 {
        return Err(bad("invalid update sequence stride"));
    }
    let marker = word(buf, start)?;
    for i in 1..count {
        if word(buf, step * i - 2)? != marker {
            return if kernel {
                Ok(())
            } else {
                Err(bad("torn FILE sector"))
            };
        }
    }
    for i in 1..count {
        let value = word(buf, start + 2 * i)?;
        buf[step * i - 2..step * i].copy_from_slice(&value.to_le_bytes());
    }
    Ok(())
}

#[derive(Debug)]
pub(super) struct Run {
    pub vcn: u64,
    pub lcn: u64,
    pub len: u64,
}

fn integer(v: &[u8], signed: bool) -> u64 {
    let fill = if signed && v.last().is_some_and(|x| x & 0x80 != 0) {
        0xff
    } else {
        0
    };
    let mut buf = [fill; 8];
    buf[..v.len()].copy_from_slice(v);
    u64::from_le_bytes(buf)
}

// Mapping pairs use unsigned run lengths and *signed* relative LCNs.
// Each attribute segment starts its LCN delta chain again at zero.
fn runs(b: &[u8]) -> Result<Vec<Run>> {
    let mut vcn = quad(b, 16)?;
    let last = quad(b, 24)?;
    let mut at = word(b, 32)? as usize;
    if at < 64 {
        return Err(bad("mapping pairs overlap attribute header"));
    }
    let mut lcn = 0i64;
    let mut result = vec![];
    loop {
        let head = *b.get(at).ok_or_else(|| bad("missing mapping terminator"))?;
        if head == 0 {
            break;
        }
        at += 1;
        let n = (head & 15) as usize;
        let k = (head >> 4) as usize;
        if !(1..=8).contains(&n) || !(1..=8).contains(&k) {
            return Err(bad("sparse or malformed metadata run"));
        }
        let len = integer(bytes(b, at, n)?, false);
        let delta = integer(bytes(b, at + n, k)?, true) as i64;
        lcn = lcn.checked_add(delta).ok_or_else(|| bad("LCN overflow"))?;
        if lcn < 0 || len == 0 {
            return Err(bad("invalid metadata run"));
        }
        result.push(Run {
            vcn,
            lcn: lcn as u64,
            len,
        });
        vcn = vcn.checked_add(len).ok_or_else(|| bad("VCN overflow"))?;
        at += n + k;
    }
    if result.is_empty() || vcn.checked_sub(1) != Some(last) {
        return Err(bad("incomplete mapping pairs"));
    }
    Ok(result)
}

pub(super) enum ListData {
    Resident(Vec<u8>),
    External(u64, Vec<Run>),
}

pub(super) fn extensions(list: &[u8], base: u64) -> Result<Vec<u64>> {
    let mut offset = 0;
    let mut seen = std::collections::HashSet::new();
    let mut result = Vec::new();
    while offset < list.len() {
        let b = &list[offset..];
        let tag = dword(b, 0)?;
        if tag == u32::MAX {
            break;
        }
        let len = word(b, 4)? as usize;
        if len < 26 || len > b.len() || len % 8 != 0 {
            return Err(bad("bad attribute list"));
        }
        let frn = quad(b, 16)?;
        if matches!(tag, 0x10 | FILE_NAME | DATA | 0xc0)
            && b[6] == 0
            && frn != base
            && seen.insert(frn)
        {
            result.push(frn);
        }
        offset += len;
    }
    Ok(result)
}

#[derive(Default)]
pub(super) struct Parsed {
    pub frn: u64,
    pub base: u64,
    pub folder: bool,
    pub link: bool,
    pub size: Option<u64>,
    pub mtime: Option<i64>,
    pub names: Vec<(u64, String, u64, i64)>,
    // Bulk scans can omit an unrepresentable name. A targeted parent
    // lookup must prove there is exactly one usable directory name.
    pub(super) incomplete_names: bool,
    pub list: Option<ListData>,
    pub mapping: Vec<Run>,
}

impl Parsed {
    pub fn merge(&mut self, mut part: Self) -> Result<()> {
        if part.base != self.frn {
            return Err(bad("mismatched extension record"));
        }
        self.mapping.append(&mut part.mapping);
        self.names.append(&mut part.names);
        self.incomplete_names |= part.incomplete_names;
        self.size = self.size.or(part.size);
        self.mtime = self.mtime.or(part.mtime);
        self.link |= part.link;
        Ok(())
    }
    pub fn into_parent(self, frn: u64) -> Result<Record> {
        if self.frn != frn
            || self.base != 0
            || !self.folder
            || self.incomplete_names
            || self.names.len() != 1
        {
            return Err(bad("expected a uniquely named NTFS directory"));
        }
        let row = self.records().next().unwrap();
        if (row.parent & SLOT) == (frn & SLOT) || row.parent & SLOT == 0 {
            return Err(bad("invalid parent chain"));
        }
        Ok(row)
    }
    pub fn records(self) -> impl Iterator<Item = Record> {
        let Self {
            frn,
            folder,
            link,
            size,
            mtime,
            names,
            ..
        } = self;
        names
            .into_iter()
            .map(move |(parent, name, fb_size, fb_time)| Record {
                frn,
                parent,
                name,
                folder,
                link,
                size: if folder { 0 } else { size.unwrap_or(fb_size) },
                mtime: mtime.unwrap_or(fb_time),
            })
    }

    fn attribute(&mut self, tag: u32, attr: &[u8], need_runs: bool) -> Result<()> {
        if tag == FILE_NAME && (attr[8] != 0 || attr[9] != 0) {
            self.incomplete_names = true;
        }
        if attr[9] != 0 {
            return Ok(());
        } // Named streams do not contribute to default size.
        if tag == 0xc0 {
            self.link = true;
        }
        if attr[8] == 1 {
            if attr.len() < 64 {
                return Err(bad("short nonresident attribute"));
            }
            let first = quad(attr, 16)? == 0;
            if tag == DATA {
                if first {
                    self.size = Some(quad(attr, 48)?);
                }
                if need_runs {
                    self.mapping.extend(runs(attr)?);
                }
            } else if tag == LIST && first {
                self.list = Some(ListData::External(quad(attr, 48)?, runs(attr)?));
            }
            return Ok(());
        }
        if attr[8] != 0 {
            return Err(bad("unknown residency"));
        }
        let len = dword(attr, 16)? as usize;
        let off = word(attr, 20)? as usize;
        if off < 24 {
            return Err(bad("resident value overlaps header"));
        }
        let value = bytes(attr, off, len)?;
        match tag {
            0x10 => {
                self.mtime = Some(unix(quad(value, 8)?));
                self.link |= dword(value, 32)? & 0x400 != 0;
            }
            LIST => self.list = Some(ListData::Resident(value.to_vec())),
            FILE_NAME => {
                let header = bytes(value, 0, 66)?;
                if header[65] == 2 {
                    return Ok(());
                } // DOS-only alias, not WIN32_AND_DOS.
                self.incomplete_names |= header[65] > 3;
                let parent = quad(value, 0)?;
                let raw = bytes(value, 66, header[64] as usize * 2)?;
                let Ok(text) = name(raw) else {
                    self.incomplete_names = true;
                    return Ok(());
                };
                if text == "." && self.frn & SLOT != 5 {
                    self.incomplete_names = true;
                    return Ok(());
                }
                self.link |= dword(value, 56)? & 0x400 != 0;
                self.names
                    .push((parent, text, quad(value, 48)?, unix(quad(value, 16)?)));
            }
            DATA => self.size = Some(len as u64),
            _ => (),
        }
        Ok(())
    }
}

// Slot comes from the MFT stream position, never from a narrow on-disk u32.
// Extension records are only interpreted in the context of their base.
pub(super) fn parse(
    buf: &mut [u8],
    slot: u64,
    kernel: bool,
    need_runs: bool,
) -> io::Result<Option<Parsed>> {
    if buf.starts_with(&[0, 0, 0, 0]) {
        return Ok(None);
    }
    if !buf.starts_with(b"FILE") {
        return Err(bad("invalid FILE signature"));
    }
    let flags = word(buf, 22)?;
    if flags & 1 == 0 {
        return Ok(None);
    }
    restore(buf, kernel)?;
    // NTFS 3.1 stores the low 32 bits of the record number at byte 44.
    // Earlier headers place the update sequence array in this space.
    if word(buf, 4)? >= 48 {
        let recorded = dword(buf, 44)?;
        if recorded != 0 && recorded != slot as u32 {
            return Err(bad("FILE record belongs to another slot"));
        }
    }
    let frn = ((word(buf, 16)? as u64) << 48) | (slot & SLOT);
    let base = quad(buf, 32)?;
    if base != 0 && !kernel {
        return Ok(None);
    }
    let mut out = Parsed {
        frn,
        base,
        folder: flags & 2 != 0,
        ..Parsed::default()
    };
    let mut offset = word(buf, 20)? as usize;
    let used = dword(buf, 24)? as usize;
    if offset < 42 || offset % 8 != 0 || used > buf.len() || offset >= used {
        return Err(bad("invalid FILE attribute range"));
    }
    loop {
        let tag = dword(&buf[..used], offset)?;
        if tag == u32::MAX {
            break;
        }
        let len = dword(&buf[..used], offset + 4)? as usize;
        if len < 24 || len % 8 != 0 || len > used - offset {
            return Err(bad("invalid attribute length"));
        }
        out.attribute(tag, &buf[offset..offset + len], need_runs)?;
        offset += len;
    }
    Ok(Some(out))
}

// FSCTL_GET_NTFS_FILE_RECORD deliberately returns the nearest preceding live
// record on a miss. Its 64-bit output reference may omit the sequence part.
// Check slot here, then check the 16-bit sequence from FILE at the call site.
pub(super) fn from_ioctl(
    answer: &mut [u8],
    slot: u64,
    size: usize,
    mapping: bool,
) -> Result<Option<Parsed>> {
    let returned = quad(answer, 0)? & SLOT;
    let slot = slot & SLOT;
    if dword(answer, 8)? as usize != size || answer.len() - 12 < size {
        return Err(bad("short FSCTL file record"));
    }
    if returned < slot {
        return Ok(None);
    }
    if returned > slot {
        return Err(bad("unexpected FSCTL record number"));
    }
    // The kernel only reports live records. An empty or unused FILE at
    // the exact requested slot is contradictory, not evidence of deletion.
    let parsed = parse(&mut answer[12..12 + size], slot, true, mapping)?;
    if parsed.is_none() {
        return Err(bad("expected a live FSCTL file record"));
    }
    Ok(parsed)
}
