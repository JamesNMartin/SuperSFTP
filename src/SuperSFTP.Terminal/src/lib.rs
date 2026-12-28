//! The terminal of SuperSFTP. The program keeps one of these for each terminal, feeds it what the shell writes, and sends
//! the shell what `term_output` returns. Everything but `term_feed` and `term_output` belongs to the thread of the window.
//!
//! No function panics across the border: a mistake costs a wrong picture and not the program.
#![allow(clippy::missing_safety_doc)]

mod input;
mod parser;
mod pty;
mod render;
mod term;

use pty::Pty;
use render::Renderer;
use std::ffi::c_void;
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::sync::{Mutex, MutexGuard};
use term::{MouseMode, Term, Unit};

pub struct Terminal { term: Mutex<Term>, renderer: Mutex<Renderer>, cell: Mutex<(f32, f32)> }

/// What the window needs to know after it has drawn.
#[repr(C)]
#[derive(Default)]
pub struct State {
    pub cols: u32,
    pub rows: u32,
    /// Lines above the screen, and which of them is the first one shown.
    pub history: u32,
    pub first: u32,
    pub cursor_x: f32,
    pub cursor_y: f32,
    pub cell_width: f32,
    pub cell_height: f32,
    /// 1 selection, 2 pasted text is marked as such, 4 the program follows the mouse, 8 new title.
    pub flags: u32,
}

const FAILED: i32 = 0x80004005u32 as i32;

fn guard<T>(otherwise: T, action: impl FnOnce() -> T) -> T { catch_unwind(AssertUnwindSafe(action)).unwrap_or(otherwise) }
fn lock<T>(m: &Mutex<T>) -> MutexGuard<'_, T> { m.lock().unwrap_or_else(|e| e.into_inner()) }
unsafe fn bytes<'a>(data: *const u8, len: usize) -> &'a [u8] { if data.is_null() || len == 0 { &[] } else { unsafe { std::slice::from_raw_parts(data, len) } } }
unsafe fn string(data: *const u8, len: usize) -> String { String::from_utf8_lossy(unsafe { bytes(data, len) }).into_owned() }

/// Copies as much as fits and returns the full length.
unsafe fn give(from: &[u8], to: *mut u8, room: usize) -> usize {
    let n = from.len().min(room);
    if n > 0 && !to.is_null() { unsafe { std::ptr::copy_nonoverlapping(from.as_ptr(), to, n) } }
    from.len()
}

impl Terminal {
    /// Cell, and the nearest border between cells.
    fn place(&self, x: f32, y: f32) -> (usize, usize, usize) {
        let (w, h) = *lock(&self.cell);
        ((x / w).max(0.0) as usize, (y / h).max(0.0) as usize, (x / w).max(0.0).round() as usize)
    }
}

/// `panel` is a WinUI SwapChainPanel. Returns null when Direct2D is not available.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_new(panel: *mut c_void, history: u32) -> *mut Terminal {
    guard(std::ptr::null_mut(), || match unsafe { Renderer::new(panel) } {
        Ok(renderer) => Box::into_raw(Box::new(Terminal { term: Mutex::new(Term::new(80, 24, history as usize)), renderer: Mutex::new(renderer), cell: Mutex::new((8.0, 16.0)) })),
        Err(_) => std::ptr::null_mut(),
    })
}

/// Call `term_detach` before, on the thread of the window.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_free(t: *mut Terminal) { if !t.is_null() { guard((), || drop(unsafe { Box::from_raw(t) })) } }

#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_detach(t: &Terminal) { guard((), || lock(&t.renderer).detach()) }

#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_font(t: &Terminal, family: *const u8, len: usize, size: f32) { guard((), || lock(&t.renderer).set_font(&unsafe { string(family, len) }, size)) }

#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_ground(t: &Terminal, color: u32) { guard((), || lock(&t.renderer).theme.ground = color) }

#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_theme(t: &Terminal, dark: u32, accent: u32) {
    guard((), || {
        let mut r = lock(&t.renderer);
        (r.theme.dark, r.theme.accent) = (dark != 0, accent);
        lock(&t.term).colors = (r.theme.text(), r.theme.back());
    })
}

/// Pixels, and pixels for each unit of the layout. Returns the columns in the upper and the rows in the lower half.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_resize(t: &Terminal, width: u32, height: u32, scale: f32) -> u32 {
    guard(0, || {
        let mut r = lock(&t.renderer);
        r.set_scale(scale);
        r.size = (width.clamp(1, 16384), height.clamp(1, 16384));
        let (w, h) = r.cell();
        *lock(&t.cell) = (w, h);
        let mut term = lock(&t.term);
        term.resize((width as f32 / w) as usize, (height as f32 / h) as usize);
        (term.cols as u32) << 16 | term.rows as u32
    })
}

/// Takes what the shell has written.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_feed(t: &Terminal, data: *const u8, len: usize) { guard((), || lock(&t.term).feed(unsafe { bytes(data, len) })) }

/// Takes out what has to go to the shell. Call it until it returns 0.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_output(t: &Terminal, to: *mut u8, room: usize) -> usize {
    guard(0, || {
        let mut term = lock(&t.term);
        let n = term.out.len().min(room);
        unsafe { give(&term.out[..n], to, room) };
        term.out.drain(..n);
        n
    })
}

/// Returns an HRESULT.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_render(t: &Terminal, focused: u32, state: *mut State) -> i32 {
    guard(FAILED, || {
        let mut r = lock(&t.renderer);
        let mut term = lock(&t.term);
        let result = r.render(&term, focused != 0);
        let (w, h) = *lock(&t.cell);
        let (x, y) = term.cursor().unwrap_or((0, term.rows - 1));
        let flag = |on: bool, bit: u32| if on { bit } else { 0 };
        if let Some(state) = unsafe { state.as_mut() } {
            *state = State {
                cols: term.cols as u32, rows: term.rows as u32, history: term.history() as u32, first: term.first_visible() as u32, cursor_x: x as f32 * w, cursor_y: y as f32 * h, cell_width: w, cell_height: h,
                flags: flag(term.selected().is_some(), 1) | flag(term.bracketed, 2) | flag(term.mouse != MouseMode::Off, 4) | flag(term.title_changed, 8),
            };
        }
        term.title_changed = false;
        result.map_or_else(|e| e.code().0, |_| 0)
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_title(t: &Terminal, to: *mut u8, room: usize) -> usize { guard(0, || unsafe { give(lock(&t.term).title.as_bytes(), to, room) }) }

/// Modifiers are 1 shift, 2 alt and 4 control. Returns 0 for a key that makes text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_key(t: &Terminal, key: u32, modifiers: u32) -> u32 { guard(0, || lock(&t.term).key(key, modifiers) as u32) }

#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_text(t: &Terminal, text: *const u8, len: usize) { guard((), || lock(&t.term).text(&unsafe { string(text, len) })) }

#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_paste(t: &Terminal, text: *const u8, len: usize) { guard((), || lock(&t.term).paste(&unsafe { string(text, len) })) }

#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_focus(t: &Terminal, focused: u32) { guard((), || lock(&t.term).focus(focused != 0)) }

/// See `Term::mouse_event`. Returns 0 when the program does not want the mouse, so that it can select text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_mouse(t: &Terminal, kind: u32, button: u32, x: f32, y: f32, modifiers: u32) -> u32 {
    guard(0, || {
        let (column, row, _) = t.place(x, y);
        let mut term = lock(&t.term);
        let at = (column.min(term.cols - 1), row.min(term.rows - 1));
        term.mouse_event(kind, button, at.0, at.1, modifiers) as u32
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_wheel(t: &Terminal, lines: i32, x: f32, y: f32, modifiers: u32) {
    guard((), || {
        let (column, row, _) = t.place(x, y);
        let mut term = lock(&t.term);
        let at = (column.min(term.cols - 1), row.min(term.rows - 1));
        term.wheel(lines, at.0, at.1, modifiers);
    })
}

/// 0 starts a selection, 1 selects a word, 2 a line, 3 extends the selection, 4 selects everything and 5 nothing.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_select(t: &Terminal, how: u32, x: f32, y: f32) {
    guard((), || {
        let (column, row, border) = t.place(x, y);
        let mut term = lock(&t.term);
        match how {
            0 => term.select(row, column, border, Unit::Character),
            1 => term.select(row, column, border, Unit::Word),
            2 => term.select(row, column, border, Unit::Line),
            3 => {
                // Beyond the edge, the text moves along.
                if y < 0.0 { term.scroll_view(1); } else if row >= term.rows { term.scroll_view(-1); }
                term.extend_selection(row, column, border);
            }
            4 => term.select_all(),
            _ => term.clear_selection(),
        }
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_selection(t: &Terminal, to: *mut u8, room: usize) -> usize { guard(0, || unsafe { give(lock(&t.term).selected_text().as_bytes(), to, room) }) }

#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_link(t: &Terminal, x: f32, y: f32, to: *mut u8, room: usize) -> usize {
    guard(0, || {
        let (column, row, _) = t.place(x, y);
        lock(&t.term).link_at(row, column).map_or(0, |link| unsafe { give(link.as_bytes(), to, room) })
    })
}

/// Shows the text from a line of the history on.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_scroll_to(t: &Terminal, line: u32) { guard((), || lock(&t.term).show_from(line as usize)) }

#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_clear(t: &Terminal) { guard((), || lock(&t.term).clear_all()) }

/// Before another shell uses the terminal.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_restart(t: &Terminal) { guard((), || lock(&t.term).restart()) }

/// Names of the installed fonts that suit a terminal, one in each line.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn term_fonts(to: *mut u8, room: usize) -> usize { guard(0, || unsafe { give(render::terminal_fonts().unwrap_or_default().join("\n").as_bytes(), to, room) }) }

// ---- Shells of this computer ----

/// Starts a command in a folder. Returns null and an HRESULT when that fails.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn pty_open(command: *const u8, command_len: usize, folder: *const u8, folder_len: usize, cols: u16, rows: u16, error: &mut i32) -> *mut Pty {
    let mut code = FAILED;
    let pty = guard(std::ptr::null_mut(), || match Pty::open(&unsafe { string(command, command_len) }, &unsafe { string(folder, folder_len) }, cols, rows) {
        Ok(pty) => Box::into_raw(Box::new(pty)),
        Err(e) => { code = e.code().0; std::ptr::null_mut() }
    });
    *error = if pty.is_null() { code } else { 0 };
    pty
}

/// Waits for output. Returns 0 when the shell has ended.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn pty_read(p: &Pty, to: *mut u8, room: usize) -> usize { guard(0, || p.read(unsafe { std::slice::from_raw_parts_mut(to, room) })) }

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pty_write(p: &Pty, data: *const u8, len: usize) -> u32 { guard(0, || p.write(unsafe { bytes(data, len) }) as u32) }

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pty_resize(p: &Pty, cols: u16, rows: u16) { guard((), || p.resize(cols, rows)) }

/// Ends the shell, and with it a `pty_read` that waits.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn pty_close(p: &Pty) { guard((), || p.close()) }

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pty_free(p: *mut Pty) { if !p.is_null() { guard((), || drop(unsafe { Box::from_raw(p) })) } }
