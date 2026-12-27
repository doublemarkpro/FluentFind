//! USN change journal decoding and delta coalescing (V2 and NTFS-compatible V3).
use super::{
    bad,
    format::{dword, quad, word, Parsed},
    Change, Cursor,
};
use std::{collections::HashMap, io::Result};

pub(super) struct State {
    pub cursor: Cursor,
    oldest: i64,
}
impl State {
    pub fn absent(serial: u64) -> Self {
        Self {
            cursor: Cursor {
                serial,
                journal: 0,
                usn: 0,
            },
            oldest: 0,
        }
    }
    pub fn accepts(&self, base: Cursor) -> bool {
        self.cursor.journal != 0
            && base.serial == self.cursor.serial
            && base.journal == self.cursor.journal
            && (self.oldest..=self.cursor.usn).contains(&base.usn)
    }
}

pub(super) fn state(serial: u64, bytes: &[u8]) -> Result<State> {
    let journal = quad(bytes, 0)?;
    let first = quad(bytes, 8)? as i64;
    let next = quad(bytes, 16)? as i64;
    let lowest = quad(bytes, 24)? as i64;
    let oldest = first.max(lowest);
    if first < 0 || lowest < 0 || next < oldest || journal == 0 {
        return Err(bad("invalid USN journal state"));
    }
    Ok(State {
        cursor: Cursor {
            serial,
            journal,
            usn: next,
        },
        oldest,
    })
}

pub(super) struct Event {
    pub frn: u64,
    reason: u32,
}

pub(super) fn walk(mut buf: &[u8], mut visit: impl FnMut(Event) -> Result<()>) -> Result<u64> {
    let next = quad(buf, 0)?;
    buf = &buf[8..];
    while !buf.is_empty() {
        let len = dword(buf, 0)? as usize;
        if len < 60 || len % 8 != 0 || len > buf.len() {
            return Err(bad("invalid USN record length"));
        }
        let rec = &buf[..len];
        let extra = match word(rec, 4)? {
            2 => 0,
            3 if quad(rec, 16)? == 0 && quad(rec, 32)? == 0 => 16,
            _ => return Err(bad("unsupported USN record version or wide FRN")),
        };
        let size = word(rec, 56 + extra)? as usize;
        let start = word(rec, 58 + extra)? as usize;
        if size == 0 || size % 2 != 0 || start < 60 + extra || start % 2 != 0 || start + size > len
        {
            return Err(bad("invalid USN name range"));
        }
        visit(Event {
            frn: quad(rec, 8)?,
            reason: dword(rec, 40 + extra)?,
        })?;
        buf = &buf[len..];
    }
    Ok(next)
}

const DELETE: u32 = 0x200;
const HARD_LINK_CHANGE: u32 = 0x10000;

pub(super) fn batch(
    bytes: &[u8],
    base: Cursor,
    mut latest: impl FnMut(u64) -> Result<Option<Parsed>>,
) -> Result<(Cursor, Vec<Change>)> {
    let mut last_reason = HashMap::new();
    let mut pending = Vec::new();
    let next = walk(bytes, |event| {
        if last_reason.insert(event.frn, event.reason).is_none() {
            pending.push(event.frn);
        }
        Ok(())
    })? as i64;
    if next <= base.usn {
        return Err(bad("non-advancing USN read"));
    }
    let mut changes = Vec::with_capacity(pending.len() * 2);
    for frn in pending {
        // A rename pair can straddle journal pages. Replace the full set of
        // names for this sequence-bearing FRN using the current MFT record.
        // A missing or recycled record leaves the set empty. Read errors
        // abort the entire batch, including these resets.
        changes.push(Change::Remove {
            frn,
            parent: 0,
            name: String::new(),
        });
        // A combined hard-link/delete reason can still have surviving names.
        if last_reason[&frn] & (DELETE | HARD_LINK_CHANGE) == DELETE {
            continue;
        }
        if let Some(r) = latest(frn)? {
            changes.extend(r.records().map(Change::Upsert));
        }
    }
    Ok((Cursor { usn: next, ..base }, changes))
}
