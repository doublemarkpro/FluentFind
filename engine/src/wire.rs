//! Private, versioned protocol. Only a drive letter, journal cursor and
//! optional directory FRN cross to the reader. No paths or raw data requests.
use crate::records::{Change, Cursor, Record};
use std::io::{self, Read, Write};

pub const PROBE: u8 = 1;
pub const SCAN: u8 = 2;
pub const POLL: u8 = 3;
pub const PARENT: u8 = 4;
const VERSION: u8 = 3;
const SLOT: u64 = 0x0000_ffff_ffff_ffff;
pub const MAX_ITEMS: usize = 1_048_576;
pub const INITIAL: Cursor = Cursor {
    serial: 0,
    journal: 0,
    usn: 0,
};
pub fn pipe_name(pid: u32, number: u64) -> String {
    format!(r"\\.\pipe\FluentFind-v{VERSION}-{pid}-{number}")
}
pub enum Frame {
    Entry(Record),
    Removed(u64, u64, String),
    Done(Cursor, bool),
    Invalid,
    Failure(String),
}

pub fn read<const N: usize>(r: &mut impl Read) -> io::Result<[u8; N]> {
    let mut buf = [0; N];
    r.read_exact(&mut buf)?;
    Ok(buf)
}
fn u64from(r: &mut impl Read) -> io::Result<u64> {
    Ok(u64::from_le_bytes(read(r)?))
}
fn get_cursor(r: &mut impl Read) -> io::Result<Cursor> {
    Ok(Cursor {
        serial: u64from(r)?,
        journal: u64from(r)?,
        usn: u64from(r)? as i64,
    })
}
fn put_cursor(w: &mut impl Write, c: Cursor) -> io::Result<()> {
    w.write_all(&c.serial.to_le_bytes())?;
    w.write_all(&c.journal.to_le_bytes())?;
    w.write_all(&c.usn.to_le_bytes())
}
fn get_str(r: &mut impl Read) -> io::Result<String> {
    let n = u16::from_le_bytes(read(r)?) as usize;
    if n > 4096 {
        return Err(io::ErrorKind::InvalidData.into());
    }
    let mut v = vec![0; n];
    r.read_exact(&mut v)?;
    String::from_utf8(v).map_err(|_| io::ErrorKind::InvalidData.into())
}
fn put_str(w: &mut impl Write, s: &str) -> io::Result<()> {
    if s.len() > 4096 {
        return Err(io::ErrorKind::InvalidData.into());
    }
    w.write_all(&(s.len() as u16).to_le_bytes())?;
    w.write_all(s.as_bytes())
}
fn check_request(cmd: u8, drive: u8, base: Cursor, frn: u64) -> io::Result<()> {
    let valid = match cmd {
        PROBE | SCAN | POLL => frn == 0,
        PARENT => frn & SLOT >= 16 && base.journal != 0 && base.usn >= 0,
        _ => false,
    };
    if !valid || !drive.is_ascii_uppercase() {
        return Err(io::ErrorKind::InvalidInput.into());
    }
    Ok(())
}
pub fn request(w: &mut impl Write, cmd: u8, drive: u8, base: Cursor, frn: u64) -> io::Result<()> {
    check_request(cmd, drive, base, frn)?;
    let mut packet = [0u8; 35];
    packet[..3].copy_from_slice(&[VERSION, cmd, drive]);
    put_cursor(&mut &mut packet[3..27], base)?;
    packet[27..].copy_from_slice(&frn.to_le_bytes());
    w.write_all(&packet)?;
    w.flush()
}
pub fn receive(r: &mut impl Read) -> io::Result<(u8, u8, Cursor, u64)> {
    let packet = read::<35>(r)?;
    let [ver, cmd, drive] = [packet[0], packet[1], packet[2]];
    if ver != VERSION {
        return Err(io::ErrorKind::InvalidInput.into());
    }
    let mut data = &packet[3..];
    let base = get_cursor(&mut data)?;
    let frn = u64from(&mut data)?;
    check_request(cmd, drive, base, frn)?;
    Ok((cmd, drive, base, frn))
}
pub fn send(w: &mut impl Write, f: Frame) -> io::Result<()> {
    match f {
        Frame::Entry(e) => {
            w.write_all(&[1, (e.folder as u8) | ((e.link as u8) << 1)])?;
            w.write_all(&e.frn.to_le_bytes())?;
            w.write_all(&e.parent.to_le_bytes())?;
            w.write_all(&e.size.to_le_bytes())?;
            w.write_all(&e.mtime.to_le_bytes())?;
            put_str(w, &e.name)
        }
        Frame::Removed(id, parent, name) => {
            w.write_all(&[2])?;
            w.write_all(&id.to_le_bytes())?;
            w.write_all(&parent.to_le_bytes())?;
            put_str(w, &name)
        }
        Frame::Done(cursor, enumerated) => {
            w.write_all(&[3, enumerated as u8])?;
            put_cursor(w, cursor)
        }
        Frame::Invalid => w.write_all(&[4]),
        Frame::Failure(msg) => {
            w.write_all(&[5])?;
            put_str(w, &msg)
        }
    }
}
pub fn read_frame(r: &mut impl Read) -> io::Result<Frame> {
    match read::<1>(r)?[0] {
        1 => {
            let [flags] = read(r)?;
            let e = Record {
                frn: u64from(r)?,
                parent: u64from(r)?,
                size: u64from(r)?,
                mtime: u64from(r)? as i64,
                name: get_str(r)?,
                folder: flags & 1 != 0,
                link: flags & 2 != 0,
            };
            if flags > 3 || e.name.contains(['\\', '/', '\0']) {
                return Err(io::ErrorKind::InvalidData.into());
            }
            Ok(Frame::Entry(e))
        }
        2 => Ok(Frame::Removed(u64from(r)?, u64from(r)?, get_str(r)?)),
        3 => {
            let [enumerated] = read(r)?;
            Ok(Frame::Done(get_cursor(r)?, enumerated != 0))
        }
        4 => Ok(Frame::Invalid),
        5 => Ok(Frame::Failure(get_str(r)?)),
        _ => Err(io::ErrorKind::InvalidData.into()),
    }
}
// Only a complete, successful reply with the original cursor can signal
// absence. A lookup cannot advance USN or return more than one directory.
pub fn read_parent(r: &mut impl Read, base: Cursor, frn: u64) -> io::Result<Option<Record>> {
    let mut found = None;
    loop {
        match read_frame(r)? {
            Frame::Entry(e)
                if found.is_none()
                    && e.frn == frn
                    && e.folder
                    && (e.parent & SLOT) != (frn & SLOT)
                    && e.parent & SLOT != 0
                    && !matches!(e.name.as_str(), "" | "." | "..")
                    && !e.name.contains(':')
                    && e.name.encode_utf16().count() <= 255 =>
            {
                found = Some(e);
            }
            Frame::Done(at, false) if at == base => return Ok(found),
            Frame::Failure(reason) => return Err(io::Error::other(reason)),
            Frame::Invalid => {
                return Err(io::Error::new(io::ErrorKind::InvalidData, "USN 检查点失效"));
            }
            _ => return Err(io::ErrorKind::InvalidData.into()),
        }
    }
}
impl From<Change> for Frame {
    fn from(v: Change) -> Self {
        match v {
            Change::Upsert(e) => Self::Entry(e),
            Change::Remove { frn, parent, name } => Self::Removed(frn, parent, name),
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;

    const BASE: Cursor = Cursor {
        serial: 17,
        journal: 89,
        usn: 1234,
    };
    const DIR: u64 = (7 << 48) | 100;

    #[test]
    fn parent_request_requires_a_journal_and_one_nonreserved_frn() {
        let mut packet = Vec::new();
        request(&mut packet, PARENT, b'C', BASE, DIR).unwrap();
        assert_eq!(packet.len(), 35);
        assert_eq!(receive(&mut &packet[..]).unwrap(), (PARENT, b'C', BASE, DIR));
        assert!(receive(&mut &packet[..34]).is_err());
        for bad in [0, 5, (42 << 48) | 15] {
            packet[27..].copy_from_slice(&u64::to_le_bytes(bad));
            assert!(receive(&mut &packet[..]).is_err());
        }
        assert!(request(&mut packet, PARENT, b'C', INITIAL, DIR).is_err());
        let negative = Cursor { usn: -1, ..BASE };
        assert!(request(&mut packet, PARENT, b'C', negative, DIR).is_err());
        assert!(request(&mut packet, POLL, b'C', BASE, DIR).is_err());
        assert!(request(&mut packet, PARENT, b':', BASE, DIR).is_err());
    }

    #[test]
    fn parent_reply_distinguishes_absence_from_ambiguous_or_stale_data() {
        let dir = Record {
            frn: DIR,
            parent: 11,
            name: "目录".into(),
            folder: true,
            link: false,
            size: 0,
            mtime: 1,
        };
        let reply = |frames: Vec<Frame>| {
            let mut bytes = Vec::new();
            for frame in frames {
                send(&mut bytes, frame).unwrap();
            }
            read_parent(&mut bytes.as_slice(), BASE, DIR)
        };
        let done = || Frame::Done(BASE, false);
        let entry = || Frame::Entry(dir.clone());
        assert!(reply(vec![done()]).unwrap().is_none());
        let found = reply(vec![entry(), done()]).unwrap().unwrap();
        assert_eq!((found.frn, found.parent), (DIR, 11));
        for invalid in [
            vec![Frame::Invalid],
            vec![Frame::Failure("read failed".into())],
            vec![Frame::Done(Cursor { usn: 1235, ..BASE }, false)],
            vec![entry(), Frame::Invalid],
            vec![entry(), Frame::Done(BASE, true)],
            vec![entry(), entry(), done()],
            vec![entry()],
        ] {
            assert!(reply(invalid).is_err());
        }
        for invalid in [
            Record {
                frn: DIR + (1 << 48),
                ..dir.clone()
            },
            Record {
                folder: false,
                ..dir.clone()
            },
            Record {
                parent: DIR,
                ..dir.clone()
            },
            Record {
                name: "..".into(),
                ..dir
            },
        ] {
            assert!(reply(vec![Frame::Entry(invalid), done()]).is_err());
        }
    }

    #[test]
    fn binary_roundtrip_and_bad_frame() {
        let mut b = Vec::new();
        let pos = Cursor {
            serial: 999,
            journal: 567,
            usn: 1 << 42,
        };
        request(&mut b, POLL, b'G', pos, 0).unwrap();
        send(
            &mut b,
            Frame::Entry(Record {
                frn: 1 << 60,
                parent: 5,
                name: "米粒 😀.jpg".into(),
                size: 1 << 40,
                mtime: -200,
                folder: false,
                link: true,
            }),
        )
        .unwrap();
        send(&mut b, Frame::Removed(8, 0, String::new())).unwrap();
        send(&mut b, Frame::Done(pos, false)).unwrap();
        let mut r = b.as_slice();
        assert_eq!(receive(&mut r).unwrap(), (POLL, b'G', pos, 0));
        assert!(
            matches!(read_frame(&mut r).unwrap(),Frame::Entry(e) if e.name=="米粒 😀.jpg" && e.link && e.mtime==-200 && e.frn==(1<<60))
        );
        assert!(matches!(
            read_frame(&mut r).unwrap(),
            Frame::Removed(8, 0, _)
        ));
        assert!(matches!(read_frame(&mut r).unwrap(),Frame::Done(c,false) if c==pos));
        assert!(read_frame(&mut r).is_err());
        assert!(receive(&mut &[2, 4, b':'][..]).is_err());
        assert!(read_frame(&mut &[5u8, 255, 255][..]).is_err());
    }
}
