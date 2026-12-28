//! The screen of a terminal: its cells, the lines that have scrolled away, and what programs can do to them.

use crate::parser::{Handler, Params, Parser};
use std::collections::VecDeque;
use unicode_width::UnicodeWidthChar;

pub const BOLD: u16 = 1;
pub const DIM: u16 = 2;
pub const ITALIC: u16 = 4;
pub const UNDERLINE: u16 = 8;
pub const INVERSE: u16 = 16;
pub const HIDDEN: u16 = 32;
pub const STRIKE: u16 = 64;

/// Marks the right half of a character that takes two cells.
pub const RIGHT_HALF: char = '\0';

#[derive(Clone, Copy, PartialEq, Default)]
pub enum Color { #[default] Default, Indexed(u8), Rgb(u8, u8, u8) }

#[derive(Clone, Copy, PartialEq, Default)]
pub struct Style { pub fg: Color, pub bg: Color, pub attrs: u16 }

#[derive(Clone, PartialEq)]
pub struct Cell {
    pub ch: char,
    pub style: Style,
    /// Accents and joiners that belong to the character. Boxed, because few cells have any and every cell pays for the room.
    #[allow(clippy::box_collection)]
    pub marks: Option<Box<String>>,
}

static BLANK: Cell = Cell { ch: ' ', style: Style { fg: Color::Default, bg: Color::Default, attrs: 0 }, marks: None };

impl Cell {
    fn blank(bg: Color) -> Cell { Cell { ch: ' ', style: Style { bg, ..Style::default() }, marks: None } }
    fn clear(&mut self) { self.ch = ' '; self.marks = None; }
}

#[derive(Clone)]
pub struct Row {
    /// Lines that have scrolled away lack the blank cells at their end.
    cells: Vec<Cell>,
    /// Whether the text goes on in the next row.
    wrapped: bool,
}

impl Row {
    fn blank(cols: usize, bg: Color) -> Row { Row { cells: vec![Cell::blank(bg); cols], wrapped: false } }
    pub fn get(&self, x: usize) -> &Cell { self.cells.get(x).unwrap_or(&BLANK) }
    fn is_blank(&self) -> bool { self.cells.iter().all(|c| *c == BLANK) }
    fn trim(&mut self) {
        let used = self.cells.iter().rposition(|c| *c != BLANK).map_or(0, |i| i + 1);
        self.cells.truncate(used);
        self.cells.shrink_to_fit();
    }
    /// Before something changes from one cell on up to another, blanks the halves of wide characters that it would leave.
    fn cut(&mut self, from: usize, to: usize) {
        if from > 0 && from < self.cells.len() && self.cells[from].ch == RIGHT_HALF { self.cells[from - 1].clear(); }
        if to < self.cells.len() && self.cells[to].ch == RIGHT_HALF { self.cells[to].clear(); }
    }
    fn erase(&mut self, from: usize, to: usize, bg: Color) {
        let to = to.min(self.cells.len());
        if from >= to { return; }
        self.cut(from, to);
        self.cells[from..to].fill(Cell::blank(bg));
        if to == self.cells.len() { self.wrapped = false; }
    }
}

#[derive(Clone, Copy, Default)]
struct Cursor {
    x: usize,
    y: usize,
    /// The last column is written, and the next character goes to the next row.
    full: bool,
    style: Style,
    /// Whether G0 and G1 hold the line drawing characters, and which of them is in use.
    lines: [bool; 2],
    set: usize,
    origin: bool,
}

#[derive(Clone, Copy, PartialEq)]
pub enum CursorShape { Block, Underline, Bar }

#[derive(Clone, Copy, PartialEq)]
pub enum MouseMode { Off, Press, Clicks, Drag, All }

#[derive(Clone, Copy, PartialEq)]
pub enum Unit { Character, Word, Line }

#[derive(Clone, Copy)]
struct Selection {
    unit: Unit,
    /// Line, counted from the first one ever; cell; and the border between cells that was nearest.
    from: (u64, usize, usize),
    to: (u64, usize, usize),
}

pub struct Term {
    pub cols: usize,
    pub rows: usize,
    main: VecDeque<Row>,
    /// The screen of editors and the like, without a history.
    alt: VecDeque<Row>,
    pub in_alt: bool,
    limit: usize,
    /// Lines that the history has already lost.
    dropped: u64,
    cur: Cursor,
    saved: [Cursor; 2],
    top: usize,
    bottom: usize,
    tabs: Vec<bool>,
    autowrap: bool,
    insert: bool,
    new_line: bool,
    pub app_cursor: bool,
    pub bracketed: bool,
    pub report_focus: bool,
    pub inverted: bool,
    pub show_cursor: bool,
    pub shape: CursorShape,
    pub mouse: MouseMode,
    pub mouse_sgr: bool,
    pub last_mouse: (usize, usize),
    last: char,
    /// How many lines the user has scrolled up.
    view: usize,
    selection: Option<Selection>,
    /// What the terminal has to send.
    pub out: Vec<u8>,
    pub title: String,
    pub title_changed: bool,
    /// Text and background colors, for programs that ask.
    pub colors: (u32, u32),
    parser: Parser,
}

fn tab_stops(cols: usize) -> Vec<bool> { (0..cols).map(|x| x % 8 == 0).collect() }

impl Term {
    pub fn new(cols: usize, rows: usize, limit: usize) -> Term {
        Term {
            cols, rows, limit, main: (0..rows).map(|_| Row::blank(cols, Color::Default)).collect(), alt: VecDeque::new(), in_alt: false, dropped: 0,
            cur: Cursor::default(), saved: Default::default(), top: 0, bottom: rows - 1, tabs: tab_stops(cols),
            autowrap: true, insert: false, new_line: false, app_cursor: false, bracketed: false, report_focus: false, inverted: false, show_cursor: true,
            shape: CursorShape::Block, mouse: MouseMode::Off, mouse_sgr: false, last_mouse: (0, 0), last: ' ', view: 0, selection: None,
            out: Vec::new(), title: String::new(), title_changed: false, colors: (0xffffff, 0), parser: Parser::default(),
        }
    }

    pub fn feed(&mut self, bytes: &[u8]) {
        let mut parser = std::mem::take(&mut self.parser);
        parser.feed(bytes, self);
        self.parser = parser;
    }

    // ---- What is on screen ----

    fn lines(&self) -> &VecDeque<Row> { if self.in_alt { &self.alt } else { &self.main } }
    fn lines_mut(&mut self) -> &mut VecDeque<Row> { if self.in_alt { &mut self.alt } else { &mut self.main } }
    /// How many lines lie above the screen.
    pub fn history(&self) -> usize { self.lines().len() - self.rows }
    fn row(&mut self, y: usize) -> &mut Row { let i = self.history() + y; &mut self.lines_mut()[i] }
    /// The first line that the user sees.
    pub fn first_visible(&self) -> usize { self.history() - self.view.min(self.history()) }
    pub fn visible(&self, y: usize) -> &Row { &self.lines()[self.first_visible() + y] }
    /// Where the cursor is on what the user sees.
    pub fn cursor(&self) -> Option<(usize, usize)> { let y = self.cur.y + self.view; (y < self.rows).then_some((self.cur.x, y)) }

    pub fn scroll_view(&mut self, lines: isize) { self.view = self.view.saturating_add_signed(lines).min(self.history()); }
    pub fn show_from(&mut self, line: usize) { self.view = self.history().saturating_sub(line); }

    /// Forgets everything but the line with the cursor.
    pub fn clear_all(&mut self) {
        if self.in_alt { return; }
        let (y, blank) = (self.cur.y, Row::blank(self.cols, Color::Default));
        let line = std::mem::replace(self.row(y), blank);
        self.dropped += self.history() as u64;
        self.main = std::iter::once(line).chain((1..self.rows).map(|_| Row::blank(self.cols, Color::Default))).collect();
        self.cur.y = 0;
        self.view = 0;
        self.selection = None;
    }

    // ---- Changing the screen ----

    /// `keep` puts the lines that leave the top of the screen into the history.
    fn scroll_up(&mut self, top: usize, bottom: usize, times: usize, keep: bool) {
        let (cols, bg) = (self.cols, self.cur.style.bg);
        for _ in 0..times.min(bottom + 1 - top) {
            let first = self.history();
            let blank = Row::blank(cols, bg);
            if keep && top == 0 && !self.in_alt {
                self.main.insert(first + bottom + 1, blank);
                self.main[first].trim();
                if self.view > 0 { self.view += 1; }
                if self.main.len() > self.rows + self.limit { self.main.pop_front(); self.dropped += 1; }
                self.view = self.view.min(self.history());
            } else {
                let lines = self.lines_mut();
                lines.remove(first + top);
                lines.insert(first + bottom, blank);
            }
        }
    }

    fn scroll_down(&mut self, top: usize, bottom: usize, times: usize) {
        let (first, cols, bg) = (self.history(), self.cols, self.cur.style.bg);
        let lines = self.lines_mut();
        for _ in 0..times.min(bottom + 1 - top) {
            lines.remove(first + bottom);
            lines.insert(first + top, Row::blank(cols, bg));
        }
    }

    fn line_feed(&mut self) {
        if self.cur.y == self.bottom { self.scroll_up(self.top, self.bottom, 1, true); } else if self.cur.y + 1 < self.rows { self.cur.y += 1; }
    }

    fn wrap(&mut self) {
        let y = self.cur.y;
        self.row(y).wrapped = true;
        self.cur.x = 0;
        self.cur.full = false;
        self.line_feed();
    }

    fn go(&mut self, x: usize, y: usize) {
        let (low, high) = if self.cur.origin { (self.top, self.bottom) } else { (0, self.rows - 1) };
        self.cur.x = x.min(self.cols - 1);
        self.cur.y = (y.saturating_add(low)).min(high);
        self.cur.full = false;
    }
    fn go_column(&mut self, x: usize) { self.cur.x = x.min(self.cols - 1); self.cur.full = false; }
    fn go_up(&mut self, n: usize) { let low = if self.cur.y >= self.top { self.top } else { 0 }; self.cur.y = self.cur.y.saturating_sub(n).max(low); self.cur.full = false; }
    fn go_down(&mut self, n: usize) { let high = if self.cur.y <= self.bottom { self.bottom } else { self.rows - 1 }; self.cur.y = (self.cur.y.saturating_add(n)).min(high); self.cur.full = false; }

    fn erase_display(&mut self, how: u16) {
        let (x, y, cols, bg) = (self.cur.x, self.cur.y, self.cols, self.cur.style.bg);
        let rows = match how {
            0 => { self.row(y).erase(x, cols, bg); y + 1..self.rows }
            1 => { self.row(y).erase(0, x + 1, bg); 0..y }
            2 => 0..self.rows,
            3 => {
                if !self.in_alt { let history = self.history(); self.main.drain(..history); self.dropped += history as u64; }
                (self.view, self.selection) = (0, None);
                return;
            }
            _ => return,
        };
        for y in rows { self.row(y).erase(0, cols, bg); }
    }

    fn insert_cells(&mut self, x: usize, n: usize) {
        let (y, cols, bg) = (self.cur.y, self.cols, self.cur.style.bg);
        let n = n.min(cols - x);
        let row = self.row(y);
        row.cut(x, x);
        row.cut(cols - n, cols - n); // a character that loses its right half
        row.cells.truncate(cols - n);
        row.cells.splice(x..x, std::iter::repeat_n(Cell::blank(bg), n));
        row.wrapped = false;
        if let Some(last) = row.cells.last_mut() && last.ch.width() == Some(2) { last.clear(); }
    }

    fn delete_cells(&mut self, x: usize, n: usize) {
        let (y, cols, bg) = (self.cur.y, self.cols, self.cur.style.bg);
        let n = n.min(cols - x);
        let row = self.row(y);
        row.cut(x, x + n);
        row.cells.drain(x..x + n);
        row.cells.resize(cols, Cell::blank(bg));
        row.wrapped = false;
    }

    fn switch_screen(&mut self, alt: bool, with_cursor: bool) {
        if alt == self.in_alt { return; }
        if with_cursor && alt { self.saved[0] = self.cur; }
        (self.view, self.selection) = (0, None);
        self.in_alt = alt;
        if alt { self.alt = (0..self.rows).map(|_| Row::blank(self.cols, Color::Default)).collect(); } else { self.alt = VecDeque::new(); }
        (self.top, self.bottom) = (0, self.rows - 1);
        if with_cursor && !alt { self.cur = self.saved[0]; self.keep_cursor_inside(); }
    }

    fn keep_cursor_inside(&mut self) { self.cur.x = self.cur.x.min(self.cols - 1); self.cur.y = self.cur.y.min(self.rows - 1); }

    fn mode(&mut self, prefix: u8, mode: u16, on: bool) {
        if prefix == 0 {
            match mode { 4 => self.insert = on, 20 => self.new_line = on, _ => {} }
            return;
        }
        let mouse = |kind| if on { kind } else { MouseMode::Off };
        match mode {
            1 => self.app_cursor = on,
            5 => self.inverted = on,
            6 => { self.cur.origin = on; self.go(0, 0); }
            7 => { self.autowrap = on; self.cur.full = false; }
            9 => self.mouse = mouse(MouseMode::Press),
            25 => self.show_cursor = on,
            47 | 1047 => self.switch_screen(on, false),
            1000 => self.mouse = mouse(MouseMode::Clicks),
            1002 => self.mouse = mouse(MouseMode::Drag),
            1003 => self.mouse = mouse(MouseMode::All),
            1004 => self.report_focus = on,
            1006 => self.mouse_sgr = on,
            1048 => if on { self.saved[self.in_alt as usize] = self.cur } else { self.cur = self.saved[self.in_alt as usize]; self.keep_cursor_inside() },
            1049 => self.switch_screen(on, true),
            2004 => self.bracketed = on,
            _ => {}
        }
    }

    /// 1 for on, 2 for off and 0 for a mode that is not known.
    fn mode_state(&self, mode: u16) -> u8 {
        let on = match mode {
            1 => self.app_cursor, 5 => self.inverted, 6 => self.cur.origin, 7 => self.autowrap, 9 => self.mouse == MouseMode::Press, 25 => self.show_cursor,
            47 | 1047 | 1049 => self.in_alt, 1000 => self.mouse == MouseMode::Clicks, 1002 => self.mouse == MouseMode::Drag, 1003 => self.mouse == MouseMode::All,
            1004 => self.report_focus, 1006 => self.mouse_sgr, 2004 => self.bracketed, _ => return 0,
        };
        if on { 1 } else { 2 }
    }

    /// Back to how the terminal starts, except for the text on screen.
    fn soft_reset(&mut self) {
        let (x, y) = (self.cur.x, self.cur.y);
        self.cur = Cursor { x, y, ..Cursor::default() };
        self.saved = Default::default();
        (self.top, self.bottom) = (0, self.rows - 1);
        (self.autowrap, self.insert, self.new_line, self.app_cursor, self.bracketed) = (true, false, false, false, false);
        (self.report_focus, self.inverted, self.show_cursor, self.shape) = (false, false, true, CursorShape::Block);
        (self.mouse, self.mouse_sgr) = (MouseMode::Off, false);
    }

    fn reset(&mut self) {
        self.switch_screen(false, false);
        self.soft_reset();
        self.cur = Cursor::default();
        self.tabs = tab_stops(self.cols);
        self.erase_display(2);
    }

    /// For a new shell after the old one has gone: what a program set stays behind, the text does not have to.
    pub fn restart(&mut self) {
        self.parser = Parser::default();
        if self.in_alt { self.switch_screen(false, true); }
        self.soft_reset();
        if self.cur.x > 0 { self.cur.x = 0; self.line_feed(); }
    }

    fn style(&mut self, p: &Params) {
        if p.len() == 0 { self.cur.style = Style::default(); return; }
        let mut i = 0;
        while i < p.len() {
            let v = p.value(i);
            // What belongs to this number after colons.
            let mut end = i + 1;
            while p.is_sub(end) { end += 1; }
            let subs = end - i - 1;
            let s = &mut self.cur.style;
            match v {
                0 => *s = Style::default(),
                1 => s.attrs |= BOLD,
                2 => s.attrs |= DIM,
                3 => s.attrs |= ITALIC,
                4 => if subs > 0 && p.value(i + 1) == 0 { s.attrs &= !UNDERLINE } else { s.attrs |= UNDERLINE },
                7 => s.attrs |= INVERSE,
                8 => s.attrs |= HIDDEN,
                9 => s.attrs |= STRIKE,
                21 => s.attrs |= UNDERLINE,
                22 => s.attrs &= !(BOLD | DIM),
                23 => s.attrs &= !ITALIC,
                24 => s.attrs &= !UNDERLINE,
                27 => s.attrs &= !INVERSE,
                28 => s.attrs &= !HIDDEN,
                29 => s.attrs &= !STRIKE,
                30..=37 => s.fg = Color::Indexed((v - 30) as u8),
                39 => s.fg = Color::Default,
                40..=47 => s.bg = Color::Indexed((v - 40) as u8),
                49 => s.bg = Color::Default,
                90..=97 => s.fg = Color::Indexed((v - 90 + 8) as u8),
                100..=107 => s.bg = Color::Indexed((v - 100 + 8) as u8),
                38 | 48 | 58 => {
                    let byte = |at: usize| p.value(at).min(255) as u8;
                    // 38:2::r:g:b, 38:2:r:g:b and 38:5:n, or the same with semicolons.
                    let color = match p.value(i + 1) {
                        5 => { if subs == 0 { end = i + 3; } Some(Color::Indexed(byte(i + 2))) }
                        2 => {
                            let at = if subs >= 5 { i + 3 } else { i + 2 };
                            if subs == 0 { end = i + 5; }
                            Some(Color::Rgb(byte(at), byte(at + 1), byte(at + 2)))
                        }
                        _ => None,
                    };
                    if let Some(color) = color { match v { 38 => s.fg = color, 48 => s.bg = color, _ => {} } }
                }
                _ => {}
            }
            i = end;
        }
    }

    // ---- Size ----

    pub fn resize(&mut self, cols: usize, rows: usize) {
        let (cols, rows) = (cols.clamp(2, 1000), rows.clamp(1, 1000));
        if (cols, rows) == (self.cols, self.rows) { return; }
        let mut cursor = if self.in_alt { self.saved[0] } else { self.cur };
        self.fit_main(cols, rows, &mut cursor);
        if self.in_alt {
            self.saved[0] = cursor;
            for row in &mut self.alt { row.cut(cols, cols); if cols < self.cols && row.cells[cols - 1].ch.width() == Some(2) { row.cells[cols - 1].clear(); } row.cells.resize(cols, BLANK.clone()); row.wrapped = false; }
            while self.alt.len() > rows { if self.cur.y + 1 < self.alt.len() { self.alt.pop_back(); } else { self.alt.pop_front(); self.cur.y = self.cur.y.saturating_sub(1); } }
            while self.alt.len() < rows { self.alt.push_back(Row::blank(cols, Color::Default)); }
        } else { self.cur = cursor; }
        let known = self.tabs.len();
        self.tabs.extend((known..cols).map(|x| x % 8 == 0));
        (self.cols, self.rows, self.top, self.bottom) = (cols, rows, 0, rows - 1);
        self.cur.full = false;
        self.keep_cursor_inside();
        self.selection = None;
        self.view = self.view.min(self.history());
    }

    /// Gives the main screen another size. Lines that were wrapped are wrapped anew.
    fn fit_main(&mut self, cols: usize, rows: usize, cursor: &mut Cursor) {
        let mut at = self.main.len() - self.rows + cursor.y;
        while self.main.len() > at + 1 && self.main.back().is_some_and(Row::is_blank) { self.main.pop_back(); }
        if cols != self.cols {
            let offset = cursor.x + cursor.full as usize;
            let mut lines = VecDeque::with_capacity(self.main.len());
            let mut text: Vec<Cell> = Vec::new();
            let mut place = None;
            let (mut new_at, mut new_x) = (0, 0);
            let count = self.main.len();
            for (i, mut row) in std::mem::take(&mut self.main).into_iter().enumerate() {
                if i == at { place = Some(text.len() + offset); }
                let goes_on = row.wrapped && i + 1 < count;
                if goes_on { row.cells.resize(self.cols, BLANK.clone()); } else { row.trim(); }
                text.append(&mut row.cells);
                if goes_on { continue; }
                let mut start = 0;
                loop {
                    let mut end = (start + cols).min(text.len());
                    if end < text.len() && text[end].ch == RIGHT_HALF && end > start + 1 { end -= 1; }
                    let last = end == text.len();
                    if let Some(p) = place && p >= start && (p < end || last) { (new_at, new_x) = (lines.len(), (p - start).min(cols - 1)); place = None; }
                    lines.push_back(Row { cells: text[start..end].to_vec(), wrapped: !last });
                    start = end;
                    if last { break; }
                }
                text.clear();
            }
            self.main = lines;
            (at, cursor.x) = (new_at, new_x);
        }
        // The cursor keeps its place on screen. When it is on the last row, a higher screen shows more of the history.
        let row = if cursor.y + 1 == self.rows { (cursor.y + rows).saturating_sub(self.rows) } else { cursor.y.min(rows - 1) };
        let len = self.main.len().max(at.saturating_sub(row) + rows);
        while self.main.len() < len { self.main.push_back(Row::blank(cols, Color::Default)); }
        while self.main.len() > rows + self.limit { self.main.pop_front(); self.dropped += 1; at = at.saturating_sub(1); }
        let first = self.main.len() - rows;
        cursor.y = at.saturating_sub(first);
        cursor.full = false;
        for row in self.main.iter_mut().skip(first) { row.cells.resize(cols, BLANK.clone()); }
    }

    // ---- Selection ----

    fn base(&self) -> u64 { if self.in_alt { 0 } else { self.dropped } }
    fn place(&self, y: usize, cell: usize, border: usize) -> (u64, usize, usize) { (self.base() + (self.first_visible() + y.min(self.rows - 1)) as u64, cell.min(self.cols - 1), border.min(self.cols)) }
    fn line(&self, line: u64) -> &Row { let i = line.saturating_sub(self.base()) as usize; &self.lines()[i.min(self.lines().len() - 1)] }

    pub fn select(&mut self, y: usize, cell: usize, border: usize, unit: Unit) { let at = self.place(y, cell, border); self.selection = Some(Selection { unit, from: at, to: at }); }
    pub fn extend_selection(&mut self, y: usize, cell: usize, border: usize) {
        let at = self.place(y, cell, border);
        match &mut self.selection { Some(s) => s.to = at, None => self.selection = Some(Selection { unit: Unit::Character, from: at, to: at }) }
    }
    pub fn select_all(&mut self) {
        let (first, last) = (self.base(), self.base() + self.lines().len() as u64 - 1);
        self.selection = Some(Selection { unit: Unit::Character, from: (first, 0, 0), to: (last, self.cols - 1, self.cols) });
    }
    pub fn clear_selection(&mut self) { self.selection = None; }

    fn word(&self, line: u64, x: usize) -> (usize, usize) {
        let kind = |x: usize| match self.line(line).get(x).ch { c if c.is_whitespace() => 0, '"' | '\'' | '`' | '(' | ')' | '[' | ']' | '{' | '}' | '<' | '>' | '|' | ';' | ',' => 1, _ => 2 };
        let (mut from, mut to, wanted) = (x, x + 1, kind(x));
        while from > 0 && kind(from - 1) == wanted { from -= 1; }
        while to < self.cols && kind(to) == wanted { to += 1; }
        (from, to)
    }

    /// First cell, and the one after the last.
    pub fn selected(&self) -> Option<((u64, usize), (u64, usize))> {
        let s = self.selection?;
        let (a, b) = if (s.from.0, s.from.1) <= (s.to.0, s.to.1) { (s.from, s.to) } else { (s.to, s.from) };
        let range = match s.unit {
            Unit::Character => { let (a, b) = ((s.from.0, s.from.2), (s.to.0, s.to.2)); if a <= b { (a, b) } else { (b, a) } }
            Unit::Word => ((a.0, self.word(a.0, a.1).0), (b.0, self.word(b.0, b.1).1)),
            Unit::Line => {
                let (mut from, mut to) = (a.0, b.0);
                let end = self.base() + self.lines().len() as u64 - 1;
                while from > self.base() && self.line(from - 1).wrapped { from -= 1; }
                while to < end && self.line(to).wrapped { to += 1; }
                ((from, 0), (to, self.cols))
            }
        };
        (range.0 < range.1 && range.1.0 >= self.base()).then_some(range)
    }

    /// The selected cells of a row on screen.
    pub fn selected_in(&self, y: usize) -> Option<(usize, usize)> {
        let (from, to) = self.selected()?;
        let line = self.base() + (self.first_visible() + y) as u64;
        if line < from.0 || line > to.0 { return None; }
        let (a, b) = (if line == from.0 { from.1 } else { 0 }, if line == to.0 { to.1 } else { self.cols });
        (a < b).then_some((a, b))
    }

    pub fn selected_text(&self) -> String {
        let Some((from, to)) = self.selected() else { return String::new() };
        let mut text = String::new();
        for line in from.0.max(self.base())..=to.0 {
            let row = self.line(line);
            let (a, b) = (if line == from.0 { from.1 } else { 0 }, if line == to.0 { to.1 } else { self.cols });
            let start = text.len();
            for x in a..b {
                let cell = row.get(x);
                if cell.ch == RIGHT_HALF { continue; }
                text.push(cell.ch);
                if let Some(marks) = &cell.marks { text.push_str(marks); }
            }
            if row.wrapped && line < to.0 { continue; }
            text.truncate(start + text[start..].trim_end_matches(' ').len());
            if line < to.0 { text.push_str("\r\n"); }
        }
        text
    }

    /// The web address at a place, which may go over several rows.
    pub fn link_at(&self, y: usize, x: usize) -> Option<String> {
        let here = self.first_visible() + y.min(self.rows - 1);
        let lines = self.lines();
        let (mut from, mut to) = (here, here);
        while from > 0 && here - from < 20 && lines[from - 1].wrapped { from -= 1; }
        while to + 1 < lines.len() && to - here < 20 && lines[to].wrapped { to += 1; }
        let text: Vec<char> = (from..=to).flat_map(|l| (0..self.cols).map(move |x| lines[l].get(x).ch)).collect();
        let at = (here - from) * self.cols + x.min(self.cols - 1);
        let ends = |c: char| c.is_whitespace() || c.is_control() || matches!(c, '"' | '\'' | '`' | '<' | '>' | '|');
        if ends(text[at]) { return None; }
        let start = text[..at].iter().rposition(|c| ends(*c)).map_or(0, |i| i + 1);
        let end = text[at..].iter().position(|c| ends(*c)).map_or(text.len(), |i| at + i);
        let word: String = text[start..end].iter().collect();
        let link = &word[word.find("https://").or_else(|| word.find("http://"))?..];
        let link = link.trim_end_matches(['.', ',', ';', ':', '!', '?', ')', ']', '}']);
        (link.len() > 8).then(|| link.to_string())
    }
}

/// The line drawing characters that programs reach through a second character set.
fn line_drawing(c: char) -> char {
    const DRAWING: [char; 31] = ['◆', '▒', '␉', '␌', '␍', '␊', '°', '±', '␤', '␋', '┘', '┐', '┌', '└', '┼', '⎺', '⎻', '─', '⎼', '⎽', '├', '┤', '┴', '┬', '│', '≤', '≥', 'π', '≠', '£', '·'];
    if ('`'..='~').contains(&c) { DRAWING[c as usize - '`' as usize] } else { c }
}

impl Handler for Term {
    fn print(&mut self, c: char) {
        let c = if self.cur.lines[self.cur.set] { line_drawing(c) } else { c };
        let width = if c < '\u{7f}' { 1 } else { match c.width() { Some(w) => w.min(2), None => return } };
        if width == 0 {
            // Joins the character before it.
            let (x, y) = (if self.cur.full { self.cur.x } else if self.cur.x > 0 { self.cur.x - 1 } else { return }, self.cur.y);
            let row = self.row(y);
            let x = if x > 0 && row.cells[x].ch == RIGHT_HALF { x - 1 } else { x };
            let marks = row.cells[x].marks.get_or_insert_default();
            if marks.len() < 64 { marks.push(c); }
            return;
        }
        self.last = c;
        if self.cur.full { self.wrap(); }
        if width == 2 && self.cur.x + 1 >= self.cols {
            if !self.autowrap { return; }
            self.wrap();
        }
        let (x, y, cols, style) = (self.cur.x, self.cur.y, self.cols, self.cur.style);
        if self.insert { self.insert_cells(x, width); }
        let row = self.row(y);
        row.cut(x, x + width);
        row.cells[x] = Cell { ch: c, style, marks: None };
        if width == 2 { row.cells[x + 1] = Cell { ch: RIGHT_HALF, style, marks: None }; }
        if x + width >= cols { self.cur.x = cols - 1; self.cur.full = self.autowrap; } else { self.cur.x = x + width; }
    }

    fn control(&mut self, b: u8) {
        match b {
            0x08 => { self.cur.x = self.cur.x.saturating_sub(1); self.cur.full = false; }
            0x09 => { let x = self.cur.x; self.go_column((x + 1..self.cols).find(|x| self.tabs[*x]).unwrap_or(self.cols - 1)); }
            0x0a..=0x0c => { if self.new_line { self.cur.x = 0; } self.cur.full = false; self.line_feed(); }
            0x0d => self.go_column(0),
            0x0e => self.cur.set = 1,
            0x0f => self.cur.set = 0,
            _ => {}
        }
    }

    fn escape(&mut self, between: u8, last: u8) {
        match (between, last) {
            (0, b'7') => self.saved[self.in_alt as usize] = self.cur,
            (0, b'8') => { self.cur = self.saved[self.in_alt as usize]; self.keep_cursor_inside(); }
            (0, b'D') => { self.cur.full = false; self.line_feed(); }
            (0, b'E') => { self.go_column(0); self.line_feed(); }
            (0, b'H') => { let x = self.cur.x; self.tabs[x] = true; }
            (0, b'M') => { self.cur.full = false; if self.cur.y == self.top { self.scroll_down(self.top, self.bottom, 1); } else { self.cur.y = self.cur.y.saturating_sub(1); } }
            (0, b'Z') => self.out.extend_from_slice(b"\x1b[?62;22c"),
            (0, b'c') => self.reset(),
            (b'(', set) => self.cur.lines[0] = set == b'0',
            (b')', set) => self.cur.lines[1] = set == b'0',
            (b'#', b'8') => { let e = Cell { ch: 'E', ..BLANK.clone() }; for y in 0..self.rows { self.row(y).cells.fill(e.clone()); } }
            _ => {}
        }
    }

    fn csi(&mut self, p: &Params, last: u8) {
        let n = p.times(0);
        let (x, y) = (self.cur.x, self.cur.y);
        match (p.prefix, p.between, last) {
            (0, 0, b'@') => { self.insert_cells(x, n); self.cur.full = false; }
            (0, 0, b'A') => self.go_up(n),
            (0, 0, b'B' | b'e') => self.go_down(n),
            (0, 0, b'C' | b'a') => self.go_column(x.saturating_add(n)),
            (0, 0, b'D') => self.go_column(x.saturating_sub(n)),
            (0, 0, b'E') => { self.go_down(n); self.go_column(0); }
            (0, 0, b'F') => { self.go_up(n); self.go_column(0); }
            (0, 0, b'G' | b'`') => self.go_column(n - 1),
            (0, 0, b'H' | b'f') => self.go(p.times(1) - 1, n - 1),
            (0, 0, b'I') => for _ in 0..n.min(self.cols) { self.control(0x09); },
            (0, 0, b'J') | (b'?', 0, b'J') => self.erase_display(p.value(0)),
            (0, 0, b'K') | (b'?', 0, b'K') => {
                let (cols, bg) = (self.cols, self.cur.style.bg);
                match p.value(0) { 0 => self.row(y).erase(x, cols, bg), 1 => self.row(y).erase(0, x + 1, bg), 2 => self.row(y).erase(0, cols, bg), _ => {} }
            }
            (0, 0, b'L') => if y >= self.top && y <= self.bottom { self.scroll_down(y, self.bottom, n); self.go_column(0); },
            (0, 0, b'M') => if y >= self.top && y <= self.bottom { self.scroll_up(y, self.bottom, n, false); self.go_column(0); },
            (0, 0, b'P') => { self.delete_cells(x, n); self.cur.full = false; }
            (0, 0, b'S') => self.scroll_up(self.top, self.bottom, n, true),
            (0, 0, b'T') => if p.len() <= 1 { self.scroll_down(self.top, self.bottom, n) },
            (0, 0, b'X') => { let bg = self.cur.style.bg; self.row(y).erase(x, x.saturating_add(n), bg); self.cur.full = false; }
            (0, 0, b'Z') => { let to = (0..n).fold(x, |x, _| (0..x).rev().find(|x| self.tabs[*x]).unwrap_or(0)); self.go_column(to); }
            (0, 0, b'b') => { let c = self.last; for _ in 0..n.min(self.cols * self.rows) { self.print(c); } }
            (0, 0, b'c') => if p.value(0) == 0 { self.out.extend_from_slice(b"\x1b[?62;22c") },
            (b'>', 0, b'c') => if p.value(0) == 0 { self.out.extend_from_slice(b"\x1b[>0;10;0c") },
            (0, 0, b'd') => { let x = self.cur.x; self.go(x, n - 1); }
            (0, 0, b'g') => match p.value(0) { 0 => self.tabs[x] = false, 3 => self.tabs.fill(false), _ => {} },
            (0 | b'?', 0, b'h' | b'l') => for i in 0..p.len() { self.mode(p.prefix, p.value(i), last == b'h'); },
            (0, 0, b'm') => self.style(p),
            (0, 0, b'n') => match p.value(0) {
                5 => self.out.extend_from_slice(b"\x1b[0n"),
                6 => { let row = if self.cur.origin { y.saturating_sub(self.top) } else { y }; self.out.extend_from_slice(format!("\x1b[{};{}R", row + 1, x + 1).as_bytes()); }
                _ => {}
            },
            (b'?', b'$', b'p') => { let m = p.value(0); self.out.extend_from_slice(format!("\x1b[?{};{}$y", m, self.mode_state(m)).as_bytes()); }
            (0, b'!', b'p') => self.soft_reset(),
            (0, b' ', b'q') => self.shape = match p.value(0) { 3 | 4 => CursorShape::Underline, 5 | 6 => CursorShape::Bar, _ => CursorShape::Block },
            (0, 0, b'r') => {
                let (top, bottom) = (n - 1, if p.value(1) == 0 { self.rows } else { (p.value(1) as usize).min(self.rows) } - 1);
                if top < bottom { (self.top, self.bottom) = (top, bottom); self.go(0, 0); }
            }
            (0, 0, b's') => self.saved[self.in_alt as usize] = self.cur,
            (0, 0, b't') => if p.value(0) == 18 { self.out.extend_from_slice(format!("\x1b[8;{};{}t", self.rows, self.cols).as_bytes()) },
            (0, 0, b'u') => { self.cur = self.saved[self.in_alt as usize]; self.keep_cursor_inside(); }
            _ => {}
        }
    }

    fn osc(&mut self, text: &[u8]) {
        let end = text.iter().position(|b| *b == b';').unwrap_or(text.len());
        let (kind, rest) = (&text[..end], text.get(end + 1..).unwrap_or(&[]));
        match kind {
            b"0" | b"2" => { self.title = String::from_utf8_lossy(rest).chars().filter(|c| !c.is_control()).take(200).collect(); self.title_changed = true; }
            b"10" | b"11" if rest == b"?" => {
                let c = if kind == b"10" { self.colors.0 } else { self.colors.1 };
                let (r, g, b) = (c >> 16 & 255, c >> 8 & 255, c & 255);
                self.out.extend_from_slice(format!("\x1b]{};rgb:{r:02x}{r:02x}/{g:02x}{g:02x}/{b:02x}{b:02x}\x1b\\", String::from_utf8_lossy(kind)).as_bytes());
            }
            _ => {}
        }
    }
}
