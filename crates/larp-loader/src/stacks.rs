//! Where every thread is: `LARP_STACKS=<seconds>[,<seconds>...]` prints
//! each thread's unwound stack as `module+rva` that many seconds after
//! [`dump_stacks_on_schedule`], to find what a title waits on.

use std::ffi::c_void;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};

use windows_sys::Wdk::System::Threading::{
    NtQueryInformationThread, ThreadBasicInformation, ThreadQuerySetWin32StartAddress,
};
use windows_sys::Win32::Foundation::{
    CloseHandle, HANDLE, INVALID_HANDLE_VALUE, LocalFree, STATUS_PENDING,
};
use windows_sys::Win32::System::Diagnostics::Debug::{
    CONTEXT, CONTEXT_FULL_AMD64, GetThreadContext,
};
use windows_sys::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, TH32CS_SNAPTHREAD, THREADENTRY32, Thread32First, Thread32Next,
};
use windows_sys::Win32::System::Threading::{
    GetCurrentProcessId, GetCurrentThreadId, GetProcessIdOfThread, GetThreadDescription,
    OpenThread, ResumeThread, SuspendThread, THREAD_GET_CONTEXT, THREAD_QUERY_INFORMATION,
    THREAD_SUSPEND_RESUME,
};

use crate::crash::{MAX_FRAMES, locate, unwind_into};

/// Reads `LARP_STACKS` and, if set, starts a thread that prints every
/// thread's stack at each listed time (seconds from now).
pub fn dump_stacks_on_schedule() {
    let Ok(list) = std::env::var("LARP_STACKS") else {
        return;
    };
    let mut times: Vec<f64> = list
        .split(',')
        .filter_map(|t| t.trim().parse().ok())
        .collect();
    times.sort_by(f64::total_cmp);
    let start = std::time::Instant::now();
    std::thread::spawn(move || {
        for t in times {
            let at = std::time::Duration::from_secs_f64(t.max(0.0));
            std::thread::sleep(at.saturating_sub(start.elapsed()));
            dump_stacks();
        }
    });
}

/// `THREAD_BASIC_INFORMATION` (ntddk).
#[repr(C)]
struct BasicInfo {
    exit_status: i32,
    teb: *const usize,
    client_id: [usize; 2],
    affinity: usize,
    priority: i32,
    base_priority: i32,
}

/// `GetThreadContext` wants a 16-byte aligned context.
#[repr(C, align(16))]
struct Aligned(CONTEXT);

/// Prints every other thread's stack to stderr. Each thread is suspended
/// only while its context is read and unwound into a buffer allocated
/// beforehand (it may hold the heap lock).
pub fn dump_stacks() {
    dump(other_threads());
}

/// Resolve the command-list workers before the selected frame range. The
/// handles pin thread identities even if a worker exits and its ID is reused.
pub fn prepare_list_probe() -> impl FnOnce() {
    let workers: Vec<_> = list_workers().collect();
    move || dump(workers.into_iter())
}

fn list_workers() -> impl Iterator<Item = (u32, OwnedHandle)> {
    other_threads().filter(|(_, thread)| name_of(thread.as_raw_handle()).starts_with("larp-list-"))
}

#[test]
fn list_probe_excludes_the_caller_and_handles_a_worker_exiting() {
    let (send, receive) = std::sync::mpsc::channel();
    let (release, wait) = std::sync::mpsc::channel();
    let worker = std::thread::Builder::new()
        .name("larp-list-test".into())
        .spawn(move || {
            // SAFETY: this is a query on the calling thread.
            send.send(unsafe { GetCurrentThreadId() }).unwrap();
            let _ = wait.recv();
        })
        .unwrap();
    let target = receive.recv().unwrap();
    // SAFETY: this is a query on the calling thread.
    let me = unsafe { GetCurrentThreadId() };
    let threads: Vec<_> = list_workers().collect();
    assert!(!threads.iter().any(|(id, _)| *id == me));
    let (_, handle) = threads.into_iter().find(|(id, _)| *id == target).unwrap();
    release.send(()).unwrap();
    worker.join().unwrap();
    assert!(frames_of(handle.as_raw_handle()).0.is_empty());
}

fn other_threads() -> impl Iterator<Item = (u32, OwnedHandle)> {
    // SAFETY: plain queries and a snapshot of this process's threads.
    let (me, process, snapshot) = unsafe {
        (
            GetCurrentThreadId(),
            GetCurrentProcessId(),
            CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0),
        )
    };
    let mut ids = Vec::new();
    if snapshot != INVALID_HANDLE_VALUE {
        collect_ids(snapshot, process, me, &mut ids);
        // SAFETY: we opened it.
        unsafe { CloseHandle(snapshot) };
    }
    ids.into_iter().filter_map(move |id| {
        // SAFETY: OpenThread returns an owned handle on success.
        let raw = unsafe {
            OpenThread(
                THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_QUERY_INFORMATION,
                0,
                id,
            )
        };
        if raw.is_null() {
            return None;
        }
        // SAFETY: the handle is valid, still open and transferred exactly once.
        let handle = unsafe { OwnedHandle::from_raw_handle(raw) };
        // Recheck ownership in case an ID was reused since the snapshot.
        // SAFETY: handle stays alive for the query.
        (unsafe { GetProcessIdOfThread(raw) } == process).then_some((id, handle))
    })
}

fn collect_ids(snapshot: HANDLE, process: u32, me: u32, ids: &mut Vec<u32>) {
    // SAFETY: zeroed is a valid THREADENTRY32; its size is set before use.
    let mut entry: THREADENTRY32 = unsafe { std::mem::zeroed() };
    entry.dwSize = size_of::<THREADENTRY32>() as u32;
    // SAFETY: `snapshot` is open; `entry` is sized.
    let mut more = unsafe { Thread32First(snapshot, &mut entry) } != 0;
    while more {
        if entry.th32OwnerProcessID == process && entry.th32ThreadID != me {
            ids.push(entry.th32ThreadID);
        }
        // SAFETY: as above.
        more = unsafe { Thread32Next(snapshot, &mut entry) } != 0;
    }
}

fn dump(threads: impl Iterator<Item = (u32, OwnedHandle)>) {
    // Looking up every module and writing hundreds of lines can outlast
    // the stall. Collect the stacks first, still suspending only one
    // thread at a time, and close every handle before formatting.
    let mut samples = Vec::with_capacity(threads.size_hint().1.unwrap_or(0));
    // SAFETY: this is a query on the calling thread.
    let me = unsafe { GetCurrentThreadId() };
    for (id, handle) in threads {
        if id == me {
            continue;
        }
        let thread = handle.as_raw_handle();
        let sample = frames_of(thread);
        samples.push((id, sample, name_of(thread), start_of(thread)));
    }
    eprintln!("larp: stacks of {} threads", samples.len());
    for (id, (frames, (priority, base)), name, start) in samples {
        eprintln!(
            "  thread {id} \"{name}\" start {} priority {priority} (base {base})",
            locate(start)
        );
        for (i, pc) in frames.into_iter().enumerate() {
            eprintln!("    #{i:<2} {}", locate(pc as usize));
        }
    }
}

/// The thread's frames and its current and base scheduling priority (0-31).
fn frames_of(thread: HANDLE) -> (Vec<u64>, (i32, i32)) {
    let mut frames = Vec::with_capacity(MAX_FRAMES);
    let mut info: BasicInfo = BasicInfo {
        exit_status: 0,
        teb: std::ptr::null(),
        client_id: [0; 2],
        affinity: 0,
        priority: 0,
        base_priority: 0,
    };
    // SAFETY: writes `info`, whose layout and size are the system's.
    let status = unsafe {
        NtQueryInformationThread(
            thread,
            ThreadBasicInformation,
            (&raw mut info).cast(),
            size_of::<BasicInfo>() as u32,
            std::ptr::null_mut(),
        )
    };
    if status != 0 || info.exit_status != STATUS_PENDING || info.teb.is_null() {
        return (frames, (0, 0));
    }
    // SAFETY: zeroed is a valid CONTEXT.
    let mut context = Aligned(unsafe { std::mem::zeroed() });
    context.0.ContextFlags = CONTEXT_FULL_AMD64;
    // SAFETY: suspends, reads and resumes a thread that is not this one;
    // nothing between suspend and resume allocates or takes a lock the
    // thread could hold besides the unwinder's own.
    unsafe {
        if SuspendThread(thread) == u32::MAX {
            return (frames, (info.priority, info.base_priority));
        }
        if GetThreadContext(thread, &mut context.0) != 0 {
            // Read the NT_TIB stack bounds only while the thread is stopped.
            let (high, low) = (info.teb.add(1).read(), info.teb.add(2).read());
            unwind_into(context.0, low, high, &mut frames);
        }
        ResumeThread(thread);
    }
    (frames, (info.priority, info.base_priority))
}

fn start_of(thread: HANDLE) -> usize {
    let mut start = 0usize;
    // SAFETY: writes one pointer-sized start address.
    unsafe {
        NtQueryInformationThread(
            thread,
            ThreadQuerySetWin32StartAddress,
            (&raw mut start).cast(),
            size_of::<usize>() as u32,
            std::ptr::null_mut(),
        )
    };
    start
}

fn name_of(thread: HANDLE) -> String {
    let mut name = std::ptr::null_mut();
    // SAFETY: the system allocates the string; we free it with LocalFree.
    unsafe {
        if GetThreadDescription(thread, &mut name) < 0 || name.is_null() {
            return String::new();
        }
        let len = (0..).take_while(|&i| *name.add(i) != 0).count();
        let text = String::from_utf16_lossy(std::slice::from_raw_parts(name, len));
        LocalFree(name.cast::<c_void>());
        text
    }
}
