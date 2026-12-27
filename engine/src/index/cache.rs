//! Versioned per-scope snapshot. Only live rows go to disk. A missing,
//! malformed or interrupted snapshot always falls back to a normal scan.
use super::{Index, END, FOLDER, LINK};
use rustc_hash::FxHasher;
use std::fs::{self, File};
use std::hash::{Hash, Hasher};
use std::io::{self, BufReader, BufWriter, Read, Write};
use std::path::{Path, PathBuf};

const MAGIC: &[u8; 8] = b"FFIDX004";
const LEGACY: &[u8; 8] = b"FFIDX003";
const NTFS: &[u8; 8] = b"FFNTF002";

// Checksum for accidental corruption. The cache is protected separately
// by the caller-only file ACL. Hash in serialized order, not in-memory ID order.
fn digest_cursor(hash: &mut FxHasher, c: crate::records::Cursor) {
    (c.serial, c.journal, c.usn).hash(hash);
}

fn digest_entry(hash: &mut FxHasher, frn: u64, flags: u8, size: u64, mtime: i64, name: &str) {
    (frn, flags, size, mtime, name).hash(hash);
}

// LocalAppData can have additional read ACLs (e.g. sandbox groups). Install
// a protected, caller-only DACL at create time, before writing any filenames.
fn private_file(path: &Path) -> io::Result<File> {
    use std::{
        os::windows::{ffi::OsStrExt, io::FromRawHandle},
        ptr::null_mut,
    };
    use windows_sys::Win32::{
        Foundation::{CloseHandle, GENERIC_WRITE, INVALID_HANDLE_VALUE},
        Security::*,
        Storage::FileSystem::{CreateFileW, CREATE_NEW, FILE_ALL_ACCESS, FILE_ATTRIBUTE_NORMAL},
        System::Threading::{GetCurrentProcess, OpenProcessToken},
    };
    let wide = path
        .as_os_str()
        .encode_wide()
        .chain([0])
        .collect::<Vec<_>>();
    // Both stack buffers exceed the maximum SID length plus record headers,
    // and have pointer alignment. All references remain live through CreateFile.
    unsafe {
        let mut token = null_mut();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0 {
            return Err(io::Error::last_os_error());
        }
        let mut user = [0usize; 64];
        let mut needed = 0;
        let ok = GetTokenInformation(
            token,
            TokenUser,
            user.as_mut_ptr().cast(),
            size_of_val(&user) as u32,
            &mut needed,
        );
        let error = io::Error::last_os_error();
        CloseHandle(token);
        if ok == 0 {
            return Err(error);
        }
        let sid = (*user.as_ptr().cast::<TOKEN_USER>()).User.Sid;
        let mut buf = [0usize; 64];
        let acl = buf.as_mut_ptr().cast::<ACL>();
        let mut descriptor = SECURITY_DESCRIPTOR::default();
        let sd = std::ptr::from_mut(&mut descriptor).cast();
        if InitializeAcl(acl, size_of_val(&buf) as u32, ACL_REVISION) == 0
            || AddAccessAllowedAce(acl, ACL_REVISION, FILE_ALL_ACCESS, sid) == 0
            || InitializeSecurityDescriptor(sd, 1) == 0
            || SetSecurityDescriptorDacl(sd, 1, acl, 0) == 0
            || SetSecurityDescriptorControl(sd, SE_DACL_PROTECTED, SE_DACL_PROTECTED) == 0
        {
            return Err(io::Error::last_os_error());
        }
        let attrs = SECURITY_ATTRIBUTES {
            nLength: size_of::<SECURITY_ATTRIBUTES>() as u32,
            lpSecurityDescriptor: sd,
            bInheritHandle: 0,
        };
        let h = CreateFileW(
            wide.as_ptr(),
            GENERIC_WRITE,
            0,
            &attrs,
            CREATE_NEW,
            FILE_ATTRIBUTE_NORMAL,
            null_mut(),
        );
        if h == INVALID_HANDLE_VALUE {
            return Err(io::Error::last_os_error());
        }
        Ok(File::from_raw_handle(h))
    }
}

fn check(ok: bool) -> io::Result<()> {
    if ok {
        Ok(())
    } else {
        Err(io::ErrorKind::InvalidData.into())
    }
}
fn get<const N: usize>(r: &mut impl Read) -> io::Result<[u8; N]> {
    let mut b = [0; N];
    r.read_exact(&mut b)?;
    Ok(b)
}
fn string<'a>(r: &mut impl Read, len: usize, buf: &'a mut Vec<u8>) -> io::Result<&'a str> {
    check(len > 0 && len <= 131072)?;
    buf.resize(len, 0);
    r.read_exact(buf)?;
    std::str::from_utf8(buf).map_err(|_| io::ErrorKind::InvalidData.into())
}
fn alive(cancel: &impl Fn() -> bool) -> io::Result<()> {
    if cancel() {
        Err(io::ErrorKind::Interrupted.into())
    } else {
        Ok(())
    }
}

impl Index {
    pub fn cache_dir() -> Option<PathBuf> {
        Some(
            PathBuf::from(std::env::var_os("LOCALAPPDATA")?)
                .join("FluentFind")
                .join("Index"),
        )
    }
    pub fn cache_path(roots: &[String]) -> Option<PathBuf> {
        let mut h = FxHasher::default();
        roots.hash(&mut h);
        Some(Self::cache_dir()?.join(format!("{:016x}.ffidx", h.finish())))
    }

    pub fn load(path: &Path, roots: &[String], cancel: impl Fn() -> bool) -> io::Result<Self> {
        Self::load_impl(path, roots, cancel, false)
    }
    pub fn ntfs_path(roots: &[String]) -> Option<PathBuf> {
        Self::cache_path(roots).map(|p| p.with_extension("ntfs"))
    }
    pub fn load_ntfs(path: &Path, roots: &[String], cancel: impl Fn() -> bool) -> io::Result<Self> {
        Self::load_impl(path, roots, cancel, true)
    }
    fn load_impl(
        path: &Path,
        roots: &[String],
        cancel: impl Fn() -> bool,
        ntfs: bool,
    ) -> io::Result<Self> {
        let file = File::open(path)?;
        let size = file.metadata()?.len();
        let mut r = BufReader::with_capacity(512 * 1024, file);
        let magic = get::<8>(&mut r)?;
        check(if ntfs {
            &magic == NTFS
        } else {
            &magic == MAGIC || &magic == LEGACY
        })?;
        let n = u32::from_le_bytes(get(&mut r)?) as usize;
        let mut tmp = Vec::new();
        let key = serde_json::to_string(roots)?;
        check(n == key.len())?;
        tmp.resize(n, 0);
        r.read_exact(&mut tmp)?;
        check(tmp == key.as_bytes())?;
        let mut index = Self::default();
        let mut digest = FxHasher::default();
        if ntfs {
            check(!roots.is_empty())?;
            for root in roots {
                let cursor = crate::records::Cursor {
                    serial: u64::from_le_bytes(get(&mut r)?),
                    journal: u64::from_le_bytes(get(&mut r)?),
                    usn: i64::from_le_bytes(get(&mut r)?),
                };
                digest_cursor(&mut digest, cursor);
                check(
                    cursor.usn >= 0 && index.ntfs.cursors.insert(root.clone(), cursor).is_none(),
                )?;
            }
        }
        let rows = u32::from_le_bytes(get(&mut r)?) as usize;
        let dirs = u32::from_le_bytes(get(&mut r)?) as usize;
        check((rows as u64) * 20 + (dirs as u64) * 8 <= size)?;
        if ntfs {
            check((rows as u64) * 28 + (dirs as u64) * 16 <= size)?;
            index.ntfs.reserve(rows + rows / 20);
            index.ntfs.dir_frn.reserve_exact(dirs + dirs / 20);
        }
        index
            .entries
            .try_reserve_exact(rows + rows / 20)
            .map_err(io::Error::other)?;
        index.names.reserve(rows + rows / 20);
        let approx = (size as usize)
            .saturating_sub(rows * 19 + dirs * 8 + if ntfs { (rows + dirs) * 8 } else { 0 });
        // The serialized paths include repeated prefixes. Start smaller for
        // both interned arenas and let append() grow them independently.
        index
            .text
            .try_reserve_exact(approx / 5)
            .map_err(io::Error::other)?;
        index
            .paths
            .try_reserve_exact(approx / 5)
            .map_err(io::Error::other)?;
        index
            .dirs
            .try_reserve_exact(dirs + dirs / 20)
            .map_err(io::Error::other)?;
        index.resize_buckets(dirs.div_ceil(2));
        for _ in 0..dirs {
            alive(&cancel)?;
            let len = u32::from_le_bytes(get(&mut r)?) as usize;
            let dir = string(&mut r, len, &mut tmp)?;
            check(
                !dir.contains('\0') && roots.iter().any(|root| Path::new(dir).starts_with(root)),
            )?;
            let parent = index.directory_id(dir);
            if ntfs {
                let frn = u64::from_le_bytes(get(&mut r)?);
                check(frn != 0 && parent as usize == index.ntfs.dir_frn.len())?;
                index.ntfs.set_dir(parent, frn);
            }
            let count = u32::from_le_bytes(get(&mut r)?) as usize;
            if ntfs {
                (index.ntfs.dir_frn[parent as usize], dir, count as u32).hash(&mut digest);
            }
            check(count <= rows - index.count)?;
            for _ in 0..count {
                if ntfs {
                    let frn = u64::from_le_bytes(get(&mut r)?);
                    check(frn != 0)?;
                    index.ntfs.push(frn);
                }
                let flags = get::<1>(&mut r)?[0];
                check(flags & !(FOLDER | LINK) == 0)?;
                let size = u64::from_le_bytes(get(&mut r)?);
                let mtime = i64::from_le_bytes(get(&mut r)?);
                let len = u16::from_le_bytes(get(&mut r)?) as usize;
                let name = string(&mut r, len, &mut tmp)?;
                if ntfs {
                    digest_entry(
                        &mut digest,
                        index.ntfs.refs[index.count],
                        flags,
                        size,
                        mtime,
                        name,
                    );
                }
                check(name != "." && name != ".." && !name.contains(['\\', '/', '\0']))?;
                index.add(parent, name, size, mtime, flags);
            }
        }
        if ntfs {
            check(digest.finish() == u64::from_le_bytes(get(&mut r)?))?;
        }
        check(index.count == rows && get::<8>(&mut r)? == magic && r.read(&mut [0])? == 0)?;
        if ntfs {
            for root in roots {
                let dir = index.dir_index(root).ok_or(io::ErrorKind::InvalidData)?;
                check(index.ntfs.dir_frn[dir as usize] & 0x0000_ffff_ffff_ffff == 5)?;
            }
        }
        Ok(index)
    }

    pub fn legacy_cache(path: &Path) -> bool {
        File::open(path)
            .and_then(|mut file| get::<8>(&mut file))
            .is_ok_and(|m| &m == LEGACY)
    }

    pub fn save(
        &self,
        path: &Path,
        roots: &[String],
        epoch: u64,
        cancel: impl Fn() -> bool,
    ) -> io::Result<()> {
        check(self.ntfs.cursors.is_empty())?;
        self.save_impl(path, roots, epoch, cancel, false)
    }
    pub fn save_ntfs(
        &self,
        path: &Path,
        roots: &[String],
        epoch: u64,
        cancel: impl Fn() -> bool,
    ) -> io::Result<()> {
        check(
            !self.ntfs.invalid
                && !self.ntfs.mixed
                && !roots.is_empty()
                && self.ntfs.cursors.len() == roots.len()
                && roots.iter().all(|r| self.ntfs.cursors.contains_key(r))
                && self.ntfs.refs.len() == self.entries.len()
                && self.ntfs.dir_frn.len() == self.dirs.len(),
        )?;
        self.save_impl(path, roots, epoch, cancel, true)
    }
    fn save_impl(
        &self,
        path: &Path,
        roots: &[String],
        epoch: u64,
        cancel: impl Fn() -> bool,
        ntfs: bool,
    ) -> io::Result<()> {
        let parent = path.parent().ok_or(io::ErrorKind::InvalidInput)?;
        fs::create_dir_all(parent)?;
        let tmp = path.with_extension(format!("{}.{}.tmp", std::process::id(), epoch));
        let file = private_file(&tmp)?;
        let result = (|| {
            let mut out = BufWriter::with_capacity(512 * 1024, file);
            let key = serde_json::to_string(roots)?;
            let magic = if ntfs { NTFS } else { MAGIC };
            out.write_all(magic)?;
            out.write_all(&(key.len() as u32).to_le_bytes())?;
            out.write_all(key.as_bytes())?;
            let mut digest = FxHasher::default();
            if ntfs {
                for root in roots {
                    let cursor = self.ntfs.cursors[root];
                    digest_cursor(&mut digest, cursor);
                    out.write_all(&cursor.serial.to_le_bytes())?;
                    out.write_all(&cursor.journal.to_le_bytes())?;
                    out.write_all(&cursor.usn.to_le_bytes())?;
                }
            }
            out.write_all(&(self.count as u32).to_le_bytes())?;
            out.write_all(&(self.dir_count as u32).to_le_bytes())?;
            let mut dir_buf = String::new();
            for (id, info) in self.dirs.iter().enumerate() {
                if info.len == 0 {
                    continue;
                }
                info.path(&self.paths).write(&mut dir_buf);
                let dir = dir_buf.as_str();
                alive(&cancel)?;
                out.write_all(&(dir.len() as u32).to_le_bytes())?;
                out.write_all(dir.as_bytes())?;
                if ntfs {
                    out.write_all(&self.ntfs.dir_frn[id].to_le_bytes())?;
                }
                let mut count = 0u32;
                let mut cur = info.head;
                while cur != END {
                    count += 1;
                    cur = self.entries[cur as usize].next;
                }
                out.write_all(&count.to_le_bytes())?;
                if ntfs {
                    (self.ntfs.dir_frn[id], dir, count).hash(&mut digest);
                }
                cur = info.head;
                while cur != END {
                    let e = &self.entries[cur as usize];
                    if ntfs {
                        let frn = self.ntfs.refs[cur as usize];
                        digest_entry(&mut digest, frn, e.flags, e.size, e.mtime, self.name(e));
                        out.write_all(&frn.to_le_bytes())?;
                    }
                    out.write_all(&[e.flags])?;
                    out.write_all(&e.size.to_le_bytes())?;
                    out.write_all(&e.mtime.to_le_bytes())?;
                    out.write_all(&e.len.to_le_bytes())?;
                    out.write_all(self.name(e).as_bytes())?;
                    cur = e.next;
                }
            }
            if ntfs {
                out.write_all(&digest.finish().to_le_bytes())?;
            }
            out.write_all(magic)?;
            out.flush()?;
            if ntfs {
                out.get_ref().sync_all()?;
            }
            drop(out);
            alive(&cancel)?;
            fs::rename(&tmp, path)
        })();
        if result.is_err() {
            let _ = fs::remove_file(tmp);
        }
        result
    }
}
