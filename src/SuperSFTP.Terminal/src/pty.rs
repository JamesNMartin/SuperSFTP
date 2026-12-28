//! Shells of this computer, connected through a pseudo console.

use std::ffi::c_void;
use std::os::windows::ffi::OsStrExt;
use std::sync::{Arc, Mutex};
use windows::Win32::Foundation::{CloseHandle, HANDLE};
use windows::Win32::Storage::FileSystem::{ReadFile, WriteFile};
use windows::Win32::System::Console::{COORD, ClosePseudoConsole, CreatePseudoConsole, HPCON, ResizePseudoConsole};
use windows::Win32::System::Pipes::CreatePipe;
use windows::Win32::System::Threading::*;
use windows_core::{PCWSTR, PWSTR, Result};

struct Owned(HANDLE);
// A handle is a number that every thread may use.
unsafe impl Send for Owned {}
unsafe impl Sync for Owned {}
impl Drop for Owned { fn drop(&mut self) { if !self.0.is_invalid() { unsafe { let _ = CloseHandle(self.0); } } } }

/// The console. Closing it ends the shell in it, and the reading of its output.
struct Console(Mutex<Option<HPCON>>);
impl Console {
    fn close(&self) {
        let console = self.0.lock().unwrap_or_else(|e| e.into_inner()).take();
        if let Some(c) = console { unsafe { ClosePseudoConsole(c) } }
    }
}
impl Drop for Console { fn drop(&mut self) { self.close(); } }

pub struct Pty { input: Owned, output: Owned, console: Arc<Console> }

/// The variables of this program, and what prompts and other programs want to know of the terminal.
fn environment() -> Vec<u16> {
    let ours = ["COLORTERM", "TERM_PROGRAM", "TERM_PROGRAM_VERSION", "WSLENV", "WT_SESSION", "WT_PROFILE_ID"];
    // What another terminal has said of itself is not true here.
    let mut all: Vec<_> = std::env::vars_os().filter(|(name, _)| !ours.iter().any(|o| name.eq_ignore_ascii_case(o))).collect();
    // WSL hands over only what this names.
    let shared: Vec<String> = std::env::var("WSLENV").unwrap_or_default().split(':')
        .filter(|v| !v.is_empty() && !ours.contains(&v.split('/').next().unwrap_or(v))).map(String::from).chain(["COLORTERM".into(), "TERM_PROGRAM".into()]).collect();
    all.extend([("COLORTERM".into(), "truecolor".into()), ("TERM_PROGRAM".into(), "SuperSFTP".into()), ("WSLENV".into(), shared.join(":").into())]);
    // Windows wants them in this order.
    all.sort_by_key(|(name, _)| name.to_string_lossy().to_uppercase());
    let mut block = Vec::new();
    for (name, value) in all { block.extend(name.encode_wide().chain(['=' as u16]).chain(value.encode_wide()).chain([0])); }
    block.push(0);
    block
}

fn size(cols: u16, rows: u16) -> COORD { COORD { X: cols.clamp(2, 1000) as i16, Y: rows.clamp(1, 1000) as i16 } }

impl Pty {
    pub fn open(command: &str, folder: &str, cols: u16, rows: u16) -> Result<Pty> {
        unsafe {
            let (mut console_in, mut input, mut output, mut console_out) = (HANDLE::default(), HANDLE::default(), HANDLE::default(), HANDLE::default());
            CreatePipe(&mut console_in, &mut input, None, 0)?;
            let (console_in, input) = (Owned(console_in), Owned(input));
            CreatePipe(&mut output, &mut console_out, None, 0)?;
            let (output, console_out) = (Owned(output), Owned(console_out));
            let handle = CreatePseudoConsole(size(cols, rows), console_in.0, console_out.0, 0)?;
            let console = Arc::new(Console(Mutex::new(Some(handle))));

            let mut needed = 0;
            let _ = InitializeProcThreadAttributeList(None, 1, None, &mut needed); // fails, and tells the size
            let mut room = vec![0usize; needed.div_ceil(size_of::<usize>())];
            let list = LPPROC_THREAD_ATTRIBUTE_LIST(room.as_mut_ptr() as *mut c_void);
            InitializeProcThreadAttributeList(Some(list), 1, None, &mut needed)?;
            let mut process = PROCESS_INFORMATION::default();
            let started = UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE as usize, Some(handle.0 as *const c_void), size_of::<HPCON>(), None, None).and_then(|_| {
                let mut start = STARTUPINFOEXW { lpAttributeList: list, ..Default::default() };
                start.StartupInfo.cb = size_of::<STARTUPINFOEXW>() as u32;
                start.StartupInfo.dwFlags = STARTF_USESTDHANDLES; // empty ones, so that the shell takes those of its console
                let wide = |s: &str| s.encode_utf16().chain([0]).collect::<Vec<u16>>();
                let (mut command, folder) = (wide(command), wide(folder));
                let environment = environment();
                let place = if folder.len() > 1 { PCWSTR(folder.as_ptr()) } else { PCWSTR::null() };
                CreateProcessW(PCWSTR::null(), Some(PWSTR(command.as_mut_ptr())), None, None, false, EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT, Some(environment.as_ptr() as *const c_void), place, &start.StartupInfo, &mut process)
            });
            DeleteProcThreadAttributeList(list);
            started?;
            drop(Owned(process.hThread));

            // The pipe stays open when the shell ends, so somebody has to notice.
            let (shell, watched) = (Owned(process.hProcess), console.clone());
            std::thread::spawn(move || { let shell = shell; WaitForSingleObject(shell.0, INFINITE); watched.close(); });
            Ok(Pty { input, output, console })
        }
    }

    /// Waits for output. Returns 0 when the shell has ended.
    pub fn read(&self, buffer: &mut [u8]) -> usize {
        let mut count = 0;
        unsafe { if ReadFile(self.output.0, Some(buffer), Some(&mut count), None).is_err() { return 0; } }
        count as usize
    }

    pub fn write(&self, mut bytes: &[u8]) -> bool {
        while !bytes.is_empty() {
            let mut count = 0;
            unsafe { if WriteFile(self.input.0, Some(bytes), Some(&mut count), None).is_err() { return false; } }
            bytes = &bytes[count as usize..];
        }
        true
    }

    pub fn resize(&self, cols: u16, rows: u16) {
        if let Some(c) = *self.console.0.lock().unwrap_or_else(|e| e.into_inner()) { unsafe { let _ = ResizePseudoConsole(c, size(cols, rows)); } }
    }

    pub fn close(&self) { self.console.close(); }
}
