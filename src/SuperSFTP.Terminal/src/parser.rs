//! Splits what a program writes into text, control characters and escape sequences.

/// What the parser finds. The terminal acts on it.
pub trait Handler {
    fn print(&mut self, c: char);
    fn control(&mut self, b: u8);
    /// `between` is the byte between ESC and the last one, or 0.
    fn escape(&mut self, between: u8, last: u8);
    fn csi(&mut self, params: &Params, last: u8);
    fn osc(&mut self, text: &[u8]);
}

const MOST: usize = 32;
const LONGEST_STRING: usize = 4096;

/// The numbers of a control sequence.
#[derive(Default, Clone)]
pub struct Params {
    values: [u16; MOST],
    /// Whether a number belongs to the one before it, as after a colon.
    sub: [bool; MOST],
    count: usize,
    /// "?", ">", "<", "=" or 0.
    pub prefix: u8,
    /// A byte such as "$" or a space before the last one, or 0.
    pub between: u8,
}

impl Params {
    pub fn len(&self) -> usize { self.count }
    pub fn value(&self, i: usize) -> u16 { if i < self.count { self.values[i] } else { 0 } }
    pub fn is_sub(&self, i: usize) -> bool { i < self.count && self.sub[i] }
    /// A count, for which nothing and zero mean one.
    pub fn times(&self, i: usize) -> usize { self.value(i).max(1) as usize }

    fn digit(&mut self, d: u16) {
        if self.count == 0 { self.count = 1; }
        let v = &mut self.values[self.count - 1];
        *v = v.saturating_mul(10).saturating_add(d);
    }

    /// Returns false when there are too many.
    fn next(&mut self, sub: bool) -> bool {
        if self.count == 0 { self.count = 1; }
        if self.count == MOST { return false; }
        self.values[self.count] = 0;
        self.sub[self.count] = sub;
        self.count += 1;
        true
    }
}

#[derive(Default, Clone, Copy, PartialEq)]
enum State { #[default] Text, Escape, EscapeBetween(u8), Csi, CsiIgnore, Osc, Ignored }

#[derive(Default)]
pub struct Parser {
    state: State,
    params: Params,
    string: Vec<u8>,
    // A character of several bytes that is not complete yet.
    missing: u8,
    partial: u32,
    least: u32,
}

impl Parser {
    pub fn feed<H: Handler>(&mut self, bytes: &[u8], h: &mut H) {
        for &b in bytes { self.byte(b, h); }
    }

    fn byte<H: Handler>(&mut self, b: u8, h: &mut H) {
        match self.state {
            State::Text => self.text(b, h),
            State::Osc => match b {
                0x07 | 0x18 | 0x1a => { if b == 0x07 { h.osc(&self.string); } self.state = State::Text; }
                // The backslash that follows does nothing.
                0x1b => { h.osc(&self.string); self.state = State::Escape; }
                0x20.. if self.string.len() < LONGEST_STRING => self.string.push(b),
                _ => {}
            },
            State::Ignored => match b { 0x18 | 0x1a => self.state = State::Text, 0x1b => self.state = State::Escape, _ => {} },
            _ if b == 0x1b => self.state = State::Escape,
            _ if b == 0x18 || b == 0x1a => self.state = State::Text,
            _ if b < 0x20 => h.control(b),
            _ if b >= 0x7f => {}
            State::Escape => self.escape(b, h),
            State::EscapeBetween(between) => if b >= 0x30 { self.state = State::Text; h.escape(between, b); },
            State::Csi => self.csi(b, h),
            State::CsiIgnore => if b >= 0x40 { self.state = State::Text; },
        }
    }

    fn escape<H: Handler>(&mut self, b: u8, h: &mut H) {
        match b {
            b'[' => { self.params = Params::default(); self.state = State::Csi; }
            b']' => { self.string.clear(); self.state = State::Osc; }
            b'P' | b'X' | b'^' | b'_' => self.state = State::Ignored,
            0x20..=0x2f => self.state = State::EscapeBetween(b),
            _ => { self.state = State::Text; h.escape(0, b); }
        }
    }

    fn csi<H: Handler>(&mut self, b: u8, h: &mut H) {
        let p = &mut self.params;
        match b {
            b'0'..=b'9' => p.digit((b - b'0') as u16),
            b';' | b':' => if !p.next(b == b':') { self.state = State::CsiIgnore; },
            b'<'..=b'?' => if p.count == 0 && p.prefix == 0 { p.prefix = b } else { self.state = State::CsiIgnore },
            0x20..=0x2f => p.between = b,
            _ => { self.state = State::Text; h.csi(&self.params, b); }
        }
    }

    fn text<H: Handler>(&mut self, b: u8, h: &mut H) {
        if self.missing > 0 {
            if b & 0xc0 == 0x80 {
                self.partial = self.partial << 6 | (b & 0x3f) as u32;
                self.missing -= 1;
                if self.missing == 0 { h.print(char::from_u32(self.partial).filter(|_| self.partial >= self.least).unwrap_or('\u{fffd}')); }
                return;
            }
            self.missing = 0;
            h.print('\u{fffd}');
        }
        match b {
            0x1b => self.state = State::Escape,
            0..=0x1f => h.control(b),
            0x20..=0x7e => h.print(b as char),
            0x7f => {}
            0xc2..=0xdf => (self.missing, self.partial, self.least) = (1, (b & 0x1f) as u32, 0x80),
            0xe0..=0xef => (self.missing, self.partial, self.least) = (2, (b & 0x0f) as u32, 0x800),
            0xf0..=0xf4 => (self.missing, self.partial, self.least) = (3, (b & 0x07) as u32, 0x10000),
            _ => h.print('\u{fffd}'),
        }
    }
}
