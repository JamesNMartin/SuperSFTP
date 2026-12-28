//! Turns keys, text and the mouse into what programs in a terminal expect.

use crate::term::{MouseMode, Term};

pub const SHIFT: u32 = 1;
pub const ALT: u32 = 2;
pub const CTRL: u32 = 4;

impl Term {
    /// What the user sends ends the look at older lines.
    fn send(&mut self, bytes: &[u8]) {
        self.out.extend_from_slice(bytes);
        self.show_from(usize::MAX);
        self.clear_selection();
    }

    /// Sends a key, given as a virtual key code. Returns false for keys that make text, which comes through `text`.
    pub fn key(&mut self, key: u32, modifiers: u32) -> bool {
        let (shift, alt, ctrl) = (modifiers & SHIFT != 0, modifiers & ALT != 0, modifiers & CTRL != 0);
        let number = 1 + modifiers;
        // Cursor keys, and the function keys that look like them.
        let letter = match key { 0x26 => 'A', 0x28 => 'B', 0x27 => 'C', 0x25 => 'D', 0x24 => 'H', 0x23 => 'F', 0x70..=0x73 => (b'P' + (key - 0x70) as u8) as char, _ => '\0' };
        if letter != '\0' {
            if key == 0x73 && alt { return false; } // Alt+F4 is for Windows
            let text = if number > 1 { format!("\x1b[1;{number}{letter}") } else if self.app_cursor || key >= 0x70 { format!("\x1bO{letter}") } else { format!("\x1b[{letter}") };
            self.send(text.as_bytes());
            return true;
        }
        let code = match key { 0x2d => 2, 0x2e => 3, 0x21 => 5, 0x22 => 6, 0x74 => 15, 0x75..=0x78 => 17 + key - 0x75, 0x79 => 21, 0x7a => 23, 0x7b => 24, _ => 0 };
        if code != 0 {
            let text = if number > 1 { format!("\x1b[{code};{number}~") } else { format!("\x1b[{code}~") };
            self.send(text.as_bytes());
            return true;
        }
        let plain: &[u8] = match key {
            0x0d => b"\r",
            0x1b => b"\x1b",
            0x09 => if shift { b"\x1b[Z" } else { b"\t" },
            0x08 => if ctrl { b"\x17" } else { b"\x7f" },
            // Ctrl and Alt together are how many keyboards write characters.
            _ if ctrl && !alt => match key {
                0x41..=0x5a => &[(key - 0x40) as u8],
                0x20 | 0x32 => b"\0",
                0xdb => b"\x1b",
                0xdc => b"\x1c",
                0xdd => b"\x1d",
                0x36 => b"\x1e",
                0xbd | 0xbf => b"\x1f",
                _ => return false,
            },
            _ if alt && !ctrl => match key {
                0x41..=0x5a => &[if shift { key as u8 } else { key as u8 + 32 }],
                0x30..=0x39 if !shift => &[key as u8],
                0xbe if !shift => b".",
                0xbc if !shift => b",",
                0xbd if !shift => b"-",
                0xbf if !shift => b"/",
                _ => return false,
            },
            _ => return false,
        };
        let mut bytes = Vec::with_capacity(plain.len() + 1);
        if alt { bytes.push(0x1b); }
        bytes.extend_from_slice(plain);
        self.send(&bytes);
        true
    }

    pub fn text(&mut self, text: &str) { self.send(text.as_bytes()); }

    pub fn paste(&mut self, text: &str) {
        // Without escape characters the text cannot pretend that the paste is over.
        let text: String = text.replace("\r\n", "\r").replace('\n', "\r").chars().filter(|c| !c.is_control() || matches!(c, '\r' | '\t')).collect();
        if self.bracketed { self.send(format!("\x1b[200~{text}\x1b[201~").as_bytes()); } else { self.send(text.as_bytes()); }
    }

    pub fn focus(&mut self, focused: bool) { if self.report_focus { self.out.extend_from_slice(if focused { b"\x1b[I" } else { b"\x1b[O" }); } }

    /// Tells the program about the mouse when it wants to know. `kind` is 0 for down, 1 for up and 2 for a move; button 3 is none.
    pub fn mouse_event(&mut self, kind: u32, button: u32, x: usize, y: usize, modifiers: u32) -> bool {
        let wanted = match self.mouse { MouseMode::Off => return false, MouseMode::Press => kind == 0, MouseMode::Clicks => kind < 2, MouseMode::Drag => kind < 2 || button < 3, MouseMode::All => true };
        if kind == 2 && self.last_mouse == (x, y) { return true; }
        self.last_mouse = (x, y);
        if wanted { self.report_mouse(button + if kind == 2 { 32 } else { 0 }, kind == 1, x, y, modifiers); }
        true
    }

    fn report_mouse(&mut self, button: u32, up: bool, x: usize, y: usize, modifiers: u32) {
        let extra = if modifiers & SHIFT != 0 { 4 } else { 0 } + if modifiers & ALT != 0 { 8 } else { 0 } + if modifiers & CTRL != 0 { 16 } else { 0 };
        if self.mouse_sgr {
            self.out.extend_from_slice(format!("\x1b[<{};{};{}{}", button + extra, x + 1, y + 1, if up { 'm' } else { 'M' }).as_bytes());
        } else if x < 223 && y < 223 {
            let button = if up { 3 } else { button };
            self.out.extend_from_slice(&[0x1b, b'[', b'M', (32 + button + extra) as u8, 33 + x as u8, 33 + y as u8]);
        }
    }

    /// Lines are positive upwards.
    pub fn wheel(&mut self, lines: i32, x: usize, y: usize, modifiers: u32) {
        let up = lines > 0;
        if self.mouse != MouseMode::Off && self.mouse != MouseMode::Press && modifiers & SHIFT == 0 {
            // Programs count three lines or so for each step.
            for _ in 0..lines.unsigned_abs().div_ceil(3).min(20) { self.report_mouse(if up { 64 } else { 65 }, false, x, y, modifiers); }
        } else if self.in_alt {
            let key: &[u8] = match (up, self.app_cursor) { (true, true) => b"\x1bOA", (true, false) => b"\x1b[A", (false, true) => b"\x1bOB", (false, false) => b"\x1b[B" };
            for _ in 0..lines.unsigned_abs().min(100) { self.out.extend_from_slice(key); }
        } else { self.scroll_view(lines as isize); }
    }
}
