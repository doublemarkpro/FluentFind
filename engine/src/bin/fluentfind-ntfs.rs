#![windows_subsystem = "windows"]
// Only this short-lived child needs volume access. There is no service, file
// output, remote endpoint, raw sector interface or caller-supplied path.
#[path = "../records.rs"]
mod records;
#[path = "../volume.rs"]
mod volume;
#[path = "../wire.rs"]
#[allow(dead_code)]
mod wire;

use std::{
    collections::HashMap,
    fs::{File, OpenOptions},
    io::{self, BufWriter, Write},
    os::windows::{
        fs::OpenOptionsExt,
        io::{AsRawHandle, FromRawHandle, OwnedHandle},
    },
};
use windows_sys::Win32::{
    Storage::FileSystem::{GetDriveTypeW, SECURITY_IDENTIFICATION, SECURITY_SQOS_PRESENT},
    System::{
        Pipes::GetNamedPipeServerProcessId,
        Threading::{OpenProcess, QueryFullProcessImageNameW, PROCESS_QUERY_LIMITED_INFORMATION},
    },
};
use wire::{Frame, PARENT, POLL, PROBE, SCAN};

fn channel() -> io::Result<File> {
    let mut args = std::env::args().skip(1);
    let pid = args
        .next()
        .and_then(|s| s.parse::<u32>().ok())
        .ok_or(io::ErrorKind::InvalidInput)?;
    let nonce = args
        .next()
        .and_then(|s| s.parse::<u64>().ok())
        .ok_or(io::ErrorKind::InvalidInput)?;
    let pipe = OpenOptions::new()
        .read(true)
        .write(true)
        .security_qos_flags(SECURITY_IDENTIFICATION | SECURITY_SQOS_PRESENT)
        .open(wire::pipe_name(pid, nonce))?;
    let mut actual = 0;
    let mut path = vec![0u16; 32768];
    let mut n = path.len() as u32;
    unsafe {
        if GetNamedPipeServerProcessId(pipe.as_raw_handle(), &mut actual) == 0 || actual != pid {
            return Err(io::ErrorKind::PermissionDenied.into());
        }
        let h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, actual);
        if h.is_null() {
            return Err(io::Error::last_os_error());
        }
        let _process = OwnedHandle::from_raw_handle(h);
        if QueryFullProcessImageNameW(h, 0, path.as_mut_ptr(), &mut n) == 0 {
            return Err(io::Error::last_os_error());
        }
    }
    let expected = std::env::current_exe()?.with_file_name("fluentfind-engine.exe");
    if !String::from_utf16_lossy(&path[..n as usize])
        .eq_ignore_ascii_case(&expected.to_string_lossy())
    {
        return Err(io::ErrorKind::PermissionDenied.into());
    }
    Ok(pipe)
}

fn serve() -> io::Result<()> {
    let mut input = channel()?;
    let mut out = BufWriter::with_capacity(512 * 1024, input.try_clone()?);
    let mut volumes = HashMap::new();
    while let Ok((cmd, drive, base, frn)) = wire::receive(&mut input) {
        let r = (|| -> io::Result<Frame> {
            let root = [drive as u16, 58, 92, 0];
            if unsafe { GetDriveTypeW(root.as_ptr()) } != 3 {
                return Err(io::ErrorKind::Unsupported.into());
            }
            let v = match volumes.entry(drive) {
                std::collections::hash_map::Entry::Occupied(e) => e.into_mut(),
                std::collections::hash_map::Entry::Vacant(e) => {
                    e.insert(volume::Volume::open(drive)?)
                }
            };
            match cmd {
                PROBE => {
                    if base != wire::INITIAL && !v.valid(base)? {
                        return Ok(Frame::Invalid);
                    }
                    Ok(Frame::Done(v.cursor()?, false))
                }
                SCAN => {
                    // Start the journal window *before* reading the first record.
                    let mark = v.cursor()?;
                    v.scan(|entry| wire::send(&mut out, Frame::Entry(entry)))?;
                    if mark.journal != 0 && !v.valid(mark)? {
                        return Ok(Frame::Invalid);
                    }
                    Ok(Frame::Done(mark, v.method() == "enum"))
                }
                POLL => {
                    if base.journal == 0 || !v.valid(base)? {
                        return Ok(Frame::Invalid);
                    }
                    let (next, changes) = v.changes(base)?;
                    if changes.len() > wire::MAX_ITEMS {
                        return Err(io::ErrorKind::InvalidData.into());
                    }
                    for c in changes {
                        wire::send(&mut out, c.into())?;
                    }
                    Ok(Frame::Done(next, false))
                }
                PARENT => {
                    if !v.valid(base)? {
                        return Ok(Frame::Invalid);
                    }
                    let parent = v.parent(frn)?;
                    if !v.valid(base)? {
                        return Ok(Frame::Invalid);
                    }
                    if let Some(entry) = parent {
                        wire::send(&mut out, Frame::Entry(entry))?;
                    }
                    Ok(Frame::Done(base, false))
                }
                _ => Err(io::ErrorKind::Unsupported.into()),
            }
        })();
        let frame = match r {
            Ok(f) => f,
            Err(e) => {
                volumes.remove(&drive);
                Frame::Failure(e.to_string())
            }
        };
        wire::send(&mut out, frame)?;
        out.flush()?;
    }
    Ok(())
}

fn main() {
    if serve().is_err() {
        std::process::exit(1);
    }
}
