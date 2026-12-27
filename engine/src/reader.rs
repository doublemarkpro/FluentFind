//! The unelevated engine owns a one-instance, local named pipe. Both endpoints
//! check the other process. Only typed metadata travels back to this process.
use crate::{
    records::{Change, Cursor, Record},
    wire::{self, Frame},
};
use std::{
    fs::File,
    io::{self, BufReader},
    os::windows::{
        ffi::OsStrExt,
        io::{FromRawHandle, OwnedHandle},
    },
    ptr::null_mut,
    thread,
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    Foundation::*,
    Storage::FileSystem::*,
    System::{Com::*, Pipes::*, Threading::*},
    UI::Shell::{
        ShellExecuteExW, SEE_MASK_FLAG_NO_UI, SEE_MASK_NOASYNC, SEE_MASK_NOCLOSEPROCESS,
        SHELLEXECUTEINFOW,
    },
};

pub struct Reader {
    channel: BufReader<File>,
    _process: OwnedHandle,
}
fn wide(s: impl AsRef<std::ffi::OsStr>) -> Vec<u16> {
    s.as_ref().encode_wide().chain([0]).collect()
}

impl Reader {
    pub fn launch(elevate: bool, cancel: impl Fn() -> bool) -> io::Result<Self> {
        static NUMBER: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
        let number = NUMBER.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
        let pid = std::process::id();
        let pipe_name = wide(wire::pipe_name(pid, number));
        let exe = std::env::current_exe()?.with_file_name("fluentfind-ntfs.exe");
        if !exe.is_file() {
            return Err(io::Error::new(
                io::ErrorKind::NotFound,
                "找不到 fluentfind-ntfs.exe",
            ));
        }
        let program = wide(&exe);
        let folder = wide(exe.parent().unwrap());
        let args = wide(format!("{pid} {number}"));
        let verb = wide(if elevate { "runas" } else { "open" });
        // PIPE_NOWAIT bounds the initial handshake even if the child fails
        // before connecting. Only the child created here may provide data.
        unsafe {
            let h = CreateNamedPipeW(
                pipe_name.as_ptr(),
                PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE,
                PIPE_REJECT_REMOTE_CLIENTS | PIPE_NOWAIT,
                1,
                65536,
                1024 * 1024,
                0,
                null_mut(),
            );
            if h == INVALID_HANDLE_VALUE {
                return Err(io::Error::last_os_error());
            }
            let pipe = File::from_raw_handle(h);
            let mut info = SHELLEXECUTEINFOW {
                cbSize: size_of::<SHELLEXECUTEINFOW>() as u32,
                fMask: SEE_MASK_NOCLOSEPROCESS | SEE_MASK_FLAG_NO_UI | SEE_MASK_NOASYNC,
                lpVerb: verb.as_ptr(),
                lpFile: program.as_ptr(),
                lpParameters: args.as_ptr(),
                lpDirectory: folder.as_ptr(),
                nShow: 0,
                ..Default::default()
            };
            let com = CoInitializeEx(null_mut(), COINIT_APARTMENTTHREADED as u32);
            let ok = ShellExecuteExW(&mut info);
            let e = io::Error::last_os_error();
            if com >= 0 {
                CoUninitialize();
            }
            if ok == 0 || info.hProcess.is_null() {
                return Err(e);
            }
            let child = OwnedHandle::from_raw_handle(info.hProcess);
            let child_pid = GetProcessId(info.hProcess);
            let start = Instant::now();
            loop {
                if cancel() {
                    return Err(io::ErrorKind::Interrupted.into());
                }
                if ConnectNamedPipe(h, null_mut()) != 0 {
                    break;
                }
                match GetLastError() {
                    ERROR_PIPE_CONNECTED => break,
                    ERROR_PIPE_LISTENING => {}
                    code => return Err(io::Error::from_raw_os_error(code as i32)),
                }
                if WaitForSingleObject(info.hProcess, 0) == WAIT_OBJECT_0 {
                    return Err(io::Error::other("卷读取器已退出"));
                }
                if start.elapsed() > Duration::from_secs(15) {
                    return Err(io::ErrorKind::TimedOut.into());
                }
                thread::sleep(Duration::from_millis(15));
            }
            let mut client = 0u32;
            if child_pid == 0
                || GetNamedPipeClientProcessId(h, &mut client) == 0
                || client != child_pid
            {
                return Err(io::ErrorKind::PermissionDenied.into());
            }
            if SetNamedPipeHandleState(h, &PIPE_WAIT, std::ptr::null(), std::ptr::null()) == 0 {
                return Err(io::Error::last_os_error());
            }
            Ok(Self {
                channel: BufReader::with_capacity(512 * 1024, pipe),
                _process: child,
            })
        }
    }
    fn command(&mut self, cmd: u8, drive: u8, base: Cursor) -> io::Result<()> {
        wire::request(self.channel.get_mut(), cmd, drive, base, 0)
    }
    fn frame(&mut self) -> io::Result<Frame> {
        match wire::read_frame(&mut self.channel)? {
            Frame::Failure(reason) => Err(io::Error::other(reason)),
            f => Ok(f),
        }
    }
    pub fn probe(&mut self, drive: u8, base: Cursor) -> io::Result<Option<Cursor>> {
        self.command(wire::PROBE, drive, base)?;
        match self.frame()? {
            Frame::Done(now, _) => Ok(Some(now)),
            Frame::Invalid => Ok(None),
            _ => Err(io::ErrorKind::InvalidData.into()),
        }
    }
    pub fn parent(&mut self, drive: u8, base: Cursor, frn: u64) -> io::Result<Option<Record>> {
        wire::request(self.channel.get_mut(), wire::PARENT, drive, base, frn)?;
        wire::read_parent(&mut self.channel, base, frn)
    }
    pub fn scan(
        &mut self,
        drive: u8,
        mut emit: impl FnMut(Record) -> io::Result<()>,
    ) -> io::Result<(Cursor, bool)> {
        self.command(wire::SCAN, drive, wire::INITIAL)?;
        loop {
            match self.frame()? {
                Frame::Entry(item) => emit(item)?,
                Frame::Done(at, enumerated) => return Ok((at, enumerated)),
                Frame::Invalid => {
                    return Err(io::Error::new(
                        io::ErrorKind::InvalidData,
                        "初始扫描期间日志已轮转",
                    ))
                }
                _ => return Err(io::ErrorKind::InvalidData.into()),
            }
        }
    }
    pub fn delta(&mut self, drive: u8, base: Cursor) -> io::Result<Option<(Cursor, Vec<Change>)>> {
        self.command(wire::POLL, drive, base)?;
        let mut batch = Vec::new();
        loop {
            match self.frame()? {
                Frame::Entry(record) => batch.push(Change::Upsert(record)),
                Frame::Removed(frn, parent, name) => {
                    batch.push(Change::Remove { frn, parent, name })
                }
                Frame::Done(at, _) => return Ok(Some((at, batch))),
                Frame::Invalid => return Ok(None),
                _ => return Err(io::ErrorKind::InvalidData.into()),
            }
            if batch.len() > wire::MAX_ITEMS {
                return Err(io::ErrorKind::InvalidData.into());
            }
        }
    }
}
