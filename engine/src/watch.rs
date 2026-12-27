//! One overlapped ReadDirectoryChangesW per root. Coalescing by parent
//! directory lets us handle rename pairs, deletes and rapid rewrites by
//! reconciling actual state instead of replaying potentially stale events.
use crate::{
    index::{join, Index},
    scan, Job,
};
use parking_lot::Mutex;
use rustc_hash::FxHashSet;
use std::{ptr::null_mut, sync::Arc};
use windows_sys::Win32::{
    Foundation::{CloseHandle, GetLastError, ERROR_IO_PENDING, INVALID_HANDLE_VALUE, WAIT_TIMEOUT},
    Storage::FileSystem::*,
    System::IO::{CancelIoEx, GetOverlappedResult, GetOverlappedResultEx, OVERLAPPED},
};

#[derive(Default)]
pub struct Changes {
    pub parents: FxHashSet<String>,
    metadata: FxHashSet<String>,
    first_write: Option<std::time::Instant>,
    incoming: FxHashSet<String>,
    pub rescan: bool,
    pub polling: bool,
}

pub type Queue = Arc<Mutex<Changes>>;

fn notifications(root: &str, bytes: &[u8], changes: &mut Changes) {
    let mut data = bytes;
    loop {
        if data.len() < 12 {
            changes.rescan = true;
            return;
        }
        let next = u32::from_le_bytes(data[..4].try_into().unwrap()) as usize;
        let action = u32::from_le_bytes(data[4..8].try_into().unwrap());
        let len = u32::from_le_bytes(data[8..12].try_into().unwrap()) as usize;
        if len % 2 != 0 || len > data.len() - 12 {
            changes.rescan = true;
            return;
        }
        let words: Vec<_> = data[12..12 + len]
            .chunks_exact(2)
            .map(|p| u16::from_le_bytes([p[0], p[1]]))
            .collect();
        if let Ok(name) = String::from_utf16(&words) {
            let dir = match name.rsplit_once('\\') {
                Some((parent, _)) => join(root, parent),
                None => root.into(),
            };
            if changes.parents.len() + changes.metadata.len() >= 8192 {
                changes.rescan = true;
            } else if action == FILE_ACTION_MODIFIED {
                changes
                    .first_write
                    .get_or_insert_with(std::time::Instant::now);
                changes.metadata.insert(dir);
            } else {
                if matches!(action, FILE_ACTION_ADDED | FILE_ACTION_RENAMED_NEW_NAME) {
                    if changes.incoming.len() < 8192 {
                        changes.incoming.insert(join(root, &name));
                    } else {
                        changes.rescan = true;
                    }
                }
                changes.parents.insert(dir);
            }
        }
        if next == 0 {
            break;
        }
        if next < 12 || next > data.len() {
            changes.rescan = true;
            break;
        }
        data = &data[next..];
    }
}

pub fn start(job: Job, root: String, changes: Queue) {
    std::thread::spawn(move || {
        if !watch(&job, &root, &changes) && !job.cancelled() {
            changes.lock().polling = true;
            eprintln!("Directory notifications unavailable. Periodic reconciliation enabled.");
        }
    });
}

fn watch(job: &Job, root: &str, changes: &Queue) -> bool {
    let root_wide = root.encode_utf16().chain([0]).collect::<Vec<_>>();
    // The handle is used here exclusively. With exactly one pending request
    // the handle itself is the OVERLAPPED wait object. It is always drained
    // (including on cancellation) before the stack buffer goes out of scope.
    unsafe {
        let handle = CreateFileW(
            root_wide.as_ptr(),
            FILE_LIST_DIRECTORY,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            null_mut(),
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OVERLAPPED,
            null_mut(),
        );
        if handle == INVALID_HANDLE_VALUE {
            return false;
        }
        let mut data = [0u32; 16384];
        let mask = FILE_NOTIFY_CHANGE_FILE_NAME
            | FILE_NOTIFY_CHANGE_DIR_NAME
            | FILE_NOTIFY_CHANGE_LAST_WRITE
            | FILE_NOTIFY_CHANGE_SIZE;
        let success = 'listen: loop {
            if job.cancelled() {
                break true;
            }
            let mut ov = OVERLAPPED::default();
            let mut bytes = 0u32;
            let ok = ReadDirectoryChangesW(
                handle,
                data.as_mut_ptr().cast(),
                65536,
                1,
                mask,
                null_mut(),
                &mut ov,
                None,
            );
            if ok == 0 && GetLastError() != ERROR_IO_PENDING {
                break false;
            }
            loop {
                if GetOverlappedResultEx(handle, &ov, &mut bytes, 500, 0) != 0 {
                    break;
                }
                if GetLastError() != WAIT_TIMEOUT {
                    break 'listen false;
                }
                if job.cancelled() {
                    CancelIoEx(handle, &ov);
                    GetOverlappedResult(handle, &ov, &mut bytes, 1);
                    break 'listen true;
                }
            }
            if bytes == 0 || bytes > 65536 {
                changes.lock().rescan = true;
                continue;
            }
            let slice = std::slice::from_raw_parts(data.as_ptr().cast::<u8>(), bytes as usize);
            notifications(root, slice, &mut changes.lock());
        };
        CloseHandle(handle);
        success
    }
}

pub fn apply(job: &Job, changes: &Queue) {
    let (dirs, incoming) = {
        let mut queue = changes.lock();
        let mut dirs = std::mem::take(&mut queue.parents);
        // Coalesce hot log files so one writer cannot force constant directory walks.
        if queue
            .first_write
            .is_some_and(|t| t.elapsed().as_millis() >= 3500)
        {
            dirs.extend(queue.metadata.drain());
            queue.first_write = None;
        }
        (dirs, std::mem::take(&mut queue.incoming))
    };
    // A burst can replace one folder with another of the very same name,
    // leaving its parent's final listing unchanged (e.g. A -> temp, B -> A).
    let replaced: Vec<_> = incoming
        .into_iter()
        .filter(|s| job.index.read().known_directory(s))
        .collect();
    let cache = Index::cache_dir();
    let mut dirs: Vec<_> = dirs.into_iter().collect();
    dirs.sort_unstable_by_key(String::len);
    let mut pending = Vec::new();
    for dir in dirs {
        if !job.index.read().known_directory(&dir) {
            continue;
        }
        pending.push(dir);
        while let Some(dir) = pending.pop() {
            if job.cancelled() {
                return;
            }
            let (list, _) = scan::listing(dir, &cache);
            job.index.write().reconcile(list, Some(&mut pending));
        }
    }
    for dir in replaced {
        if !job.index.read().known_directory(&dir) {
            continue;
        }
        pending.push(dir);
        while let Some(dir) = pending.pop() {
            if job.cancelled() {
                return;
            }
            let (list, _) = scan::listing(dir, &cache);
            pending.extend(
                list.files
                    .iter()
                    .filter(|f| f.folder && !f.link)
                    .map(|f| join(&list.dir, &f.name)),
            );
            job.index.write().reconcile(list, None);
        }
    }
}
