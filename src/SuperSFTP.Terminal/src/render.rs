//! Draws the screen with Direct2D into a SwapChainPanel. All sizes are in pixels.

use crate::term::*;
use std::collections::HashMap;
use std::ffi::c_void;
use std::mem::ManuallyDrop;
use unicode_width::UnicodeWidthChar;
use windows::Win32::Foundation::HMODULE;
use windows::Win32::Graphics::Direct2D::Common::*;
use windows::Win32::Graphics::Direct2D::*;
use windows::Win32::Graphics::Direct3D::{D3D_DRIVER_TYPE_HARDWARE, D3D_DRIVER_TYPE_WARP};
use windows::Win32::Graphics::Direct3D11::*;
use windows::Win32::Graphics::DirectWrite::*;
use windows::Win32::Graphics::Dxgi::Common::*;
use windows::Win32::Graphics::Dxgi::*;
use windows_core::{HRESULT, HSTRING, IUnknown, IUnknown_Vtbl, Interface, Result, interface, w};
use windows_numerics::{Matrix3x2, Vector2};

#[allow(non_snake_case)]
mod panel {
    use super::*;
    /// The part of the WinUI SwapChainPanel that takes what is drawn here.
    #[interface("63aad0b8-7c24-40ff-85a8-640d944cc325")]
    pub unsafe trait ISwapChainPanelNative: IUnknown {
        pub unsafe fn SetSwapChain(&self, chain: *mut c_void) -> HRESULT;
    }
}
use panel::ISwapChainPanelNative;

const DARK: [u32; 16] = [0x3b3b3b, 0xf14c4c, 0x23d18b, 0xe5c07b, 0x3b8eea, 0xd670d6, 0x29b8db, 0xcccccc, 0x767676, 0xff6b6b, 0x4ee6a0, 0xf5e07a, 0x6cb6ff, 0xe58ae5, 0x5fd7f0, 0xffffff];
const LIGHT: [u32; 16] = [0x000000, 0xc42b1c, 0x0f7b0f, 0x8a6100, 0x0451a5, 0xa000a0, 0x0f6f80, 0x5d5d5d, 0x767676, 0xd13438, 0x128a12, 0x9d6f00, 0x0f6cbd, 0xb4009e, 0x038387, 0x3b3b3b];

pub struct Theme {
    pub dark: bool,
    pub accent: u32,
    /// Alpha, red, green and blue of the ground, through which the material of the window shows.
    pub ground: u32,
}

impl Theme {
    pub fn text(&self) -> u32 { if self.dark { 0xf2f2f2 } else { 0x1a1a1a } }
    /// About what lies behind the text, with the material of the window.
    pub fn back(&self) -> u32 { if self.dark { 0x202020 } else { 0xf9f9f9 } }
    fn color(&self, c: Color, default: u32) -> u32 {
        match c {
            Color::Default => default,
            Color::Rgb(r, g, b) => (r as u32) << 16 | (g as u32) << 8 | b as u32,
            Color::Indexed(i) => match i as u32 {
                i @ 0..=15 => if self.dark { DARK[i as usize] } else { LIGHT[i as usize] },
                i @ 16..=231 => { let step = |n: u32| if n == 0 { 0 } else { 55 + n * 40 }; let i = i - 16; step(i / 36) << 16 | step(i / 6 % 6) << 8 | step(i % 6) }
                i => (8 + (i - 232) * 10) * 0x010101,
            },
        }
    }
}

fn rgba(c: u32, a: f32) -> D2D1_COLOR_F { D2D1_COLOR_F { r: (c >> 16 & 255) as f32 / 255.0, g: (c >> 8 & 255) as f32 / 255.0, b: (c & 255) as f32 / 255.0, a } }
fn rect(x: f32, y: f32, w: f32, h: f32) -> D2D_RECT_F { D2D_RECT_F { left: x, top: y, right: x + w, bottom: y + h } }

/// Index of the symbol font in `Font::faces`.
const SYMBOLS: usize = 4;

struct Font {
    /// Regular, bold, italic, and both. The font for symbols joins them when a symbol is missing.
    faces: Vec<IDWriteFontFace>,
    symbols_loaded: bool,
    formats: [IDWriteTextFormat; 4],
    glyphs: [HashMap<char, u16>; 5],
    /// Characters that the font lacks, which come from another one.
    foreign: HashMap<(usize, String), IDWriteTextLayout>,
    size: f32,
    width: f32,
    height: f32,
    baseline: f32,
}

impl Font {
    unsafe fn load(dwrite: &IDWriteFactory, family: &str, size: f32) -> Result<Font> {
        unsafe {
            let mut fonts = None;
            dwrite.GetSystemFontCollection(&mut fonts, false)?;
            let fonts = fonts.unwrap();
            let mut index = 0;
            for name in family.split(',').map(str::trim).chain(["Cascadia Mono", "Consolas", "Courier New"]) {
                let (mut at, mut exists) = (0, Default::default());
                if name.is_empty() { continue; }
                fonts.FindFamilyName(&HSTRING::from(name), &mut at, &mut exists)?;
                if exists.as_bool() { index = at; break; }
            }
            let family = fonts.GetFontFamily(index)?;
            let name = HSTRING::from(family_name(&family)?);
            let look = |i: usize| (if i & 1 != 0 { DWRITE_FONT_WEIGHT_BOLD } else { DWRITE_FONT_WEIGHT_NORMAL }, if i & 2 != 0 { DWRITE_FONT_STYLE_ITALIC } else { DWRITE_FONT_STYLE_NORMAL });
            let face = |i: usize| { let (weight, style) = look(i); family.GetFirstMatchingFont(weight, DWRITE_FONT_STRETCH_NORMAL, style)?.CreateFontFace() };
            let faces = vec![face(0)?, face(1)?, face(2)?, face(3)?];

            let mut metrics = DWRITE_FONT_METRICS::default();
            faces[0].GetMetrics(&mut metrics);
            let unit = size / metrics.designUnitsPerEm as f32;
            let mut zero = 0;
            faces[0].GetGlyphIndices(&('0' as u32), 1, &mut zero)?;
            let mut glyph = DWRITE_GLYPH_METRICS::default();
            faces[0].GetDesignGlyphMetrics(&zero, 1, &mut glyph, false)?;
            let width = (glyph.advanceWidth as f32 * unit).round().max(1.0);
            let (ascent, descent, gap) = (metrics.ascent as f32 * unit, metrics.descent as f32 * unit, metrics.lineGap.max(0) as f32 * unit);
            let height = (ascent + descent + gap).ceil().max(1.0);
            let baseline = (ascent + gap / 2.0).round();

            let format = |i: usize| -> Result<IDWriteTextFormat> {
                let (weight, style) = look(i);
                let f = dwrite.CreateTextFormat(&name, None, weight, style, DWRITE_FONT_STRETCH_NORMAL, size, w!(""))?;
                f.SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP)?;
                f.SetLineSpacing(DWRITE_LINE_SPACING_METHOD_UNIFORM, height, baseline)?;
                Ok(f)
            };
            Ok(Font { faces, symbols_loaded: false, formats: [format(0)?, format(1)?, format(2)?, format(3)?], glyphs: Default::default(), foreign: HashMap::new(), size, width, height, baseline })
        }
    }

    /// The glyph of a symbol of Nerd Fonts from the font that comes with the program, for a font without them.
    unsafe fn symbol(&mut self, dwrite: &IDWriteFactory, c: char) -> u16 {
        if !matches!(c, '\u{e000}'..='\u{f8ff}' | '\u{f0000}'..='\u{ffffd}' | '\u{23fb}'..='\u{23fe}' | '\u{2b58}') { return 0; }
        if !self.symbols_loaded {
            self.symbols_loaded = true;
            if let Ok(face) = unsafe { symbol_font(dwrite) } { self.faces.push(face); }
        }
        if self.faces.len() > SYMBOLS { unsafe { self.glyph(SYMBOLS, c) } } else { 0 }
    }

    /// 0 for a character that the font lacks.
    unsafe fn glyph(&mut self, face: usize, c: char) -> u16 {
        let f = &self.faces[face];
        *self.glyphs[face].entry(c).or_insert_with(|| { let mut g = 0; unsafe { let _ = f.GetGlyphIndices(&(c as u32), 1, &mut g); } g })
    }
}

unsafe fn family_name(family: &IDWriteFontFamily) -> Result<String> {
    unsafe {
        let names = family.GetFamilyNames()?;
        let mut name = vec![0u16; names.GetStringLength(0)? as usize + 1];
        names.GetString(0, &mut name)?;
        Ok(String::from_utf16_lossy(&name[..name.len() - 1]))
    }
}

/// All installed font families.
unsafe fn families(dwrite: &IDWriteFactory) -> Result<Vec<(String, IDWriteFontFamily)>> {
    unsafe {
        let mut fonts = None;
        dwrite.GetSystemFontCollection(&mut fonts, false)?;
        let fonts = fonts.unwrap();
        Ok((0..fonts.GetFontFamilyCount()).filter_map(|i| { let family = fonts.GetFontFamily(i).ok()?; Some((family_name(&family).ok()?, family)) }).collect())
    }
}

/// The font beside the program, which is not installed.
unsafe fn symbol_font(dwrite: &IDWriteFactory) -> Result<IDWriteFontFace> {
    let program = std::env::current_exe().map_err(|_| windows_core::Error::empty())?;
    let path = HSTRING::from(program.with_file_name("Assets").join("SymbolsNerdFontMono-Regular.ttf").as_os_str());
    unsafe { dwrite.CreateFontFace(DWRITE_FONT_FACE_TYPE_TRUETYPE, &[Some(dwrite.CreateFontFileReference(&path, None)?)], 0, DWRITE_FONT_SIMULATIONS_NONE) }
}

/// Names of the installed fonts that suit a terminal. Many Nerd Fonts do not call themselves monospaced, since their symbols
/// are wider than their letters.
pub fn terminal_fonts() -> Result<Vec<String>> {
    unsafe {
        let dwrite: IDWriteFactory = DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED)?;
        let suits = |name: &str, family: &IDWriteFontFamily| {
            if name.starts_with("Symbols Nerd Font") || name.ends_with("Nerd Font Propo") { return false; }
            name.contains("Nerd Font") || family.GetFont(0).and_then(|f| f.cast::<IDWriteFont1>()).is_ok_and(|f| f.IsMonospacedFont().as_bool() && !f.IsSymbolFont().as_bool())
        };
        let mut names: Vec<String> = families(&dwrite)?.into_iter().filter(|(name, family)| suits(name, family)).map(|f| f.0).collect();
        names.sort_by_key(|n| n.to_lowercase());
        Ok(names)
    }
}

/// What belongs to the graphics device, and has to be made again when that goes away.
struct Surface { chain: IDXGISwapChain1, context: ID2D1DeviceContext, brush: ID2D1SolidColorBrush, size: (u32, u32), scale: f32, target: Option<ID2D1Bitmap1> }

pub struct Renderer {
    d2d: ID2D1Factory1,
    dwrite: IDWriteFactory,
    panel: Option<ISwapChainPanelNative>,
    surface: Option<Surface>,
    font: Option<Font>,
    family: String,
    /// Font size at 100 %.
    points: f32,
    pub size: (u32, u32),
    pub scale: f32,
    pub theme: Theme,
}

impl Renderer {
    /// `panel` is any interface of a WinUI SwapChainPanel.
    pub unsafe fn new(panel: *mut c_void) -> Result<Renderer> {
        unsafe {
            let panel = IUnknown::from_raw_borrowed(&panel).ok_or_else(windows_core::Error::empty)?.cast()?;
            Ok(Renderer {
                d2d: D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None)?, dwrite: DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED)?, panel: Some(panel),
                surface: None, font: None, family: String::new(), points: 14.0, size: (0, 0), scale: 1.0, theme: Theme { dark: true, accent: 0x0078d4, ground: 0 },
            })
        }
    }

    pub fn set_font(&mut self, family: &str, points: f32) { (self.family, self.points, self.font) = (family.to_string(), points.clamp(5.0, 100.0), None); }
    pub fn set_scale(&mut self, scale: f32) { if scale != self.scale { (self.scale, self.font) = (scale, None); } }

    fn font(&mut self) -> Result<&mut Font> {
        if self.font.is_none() { self.font = Some(unsafe { Font::load(&self.dwrite, &self.family, self.points * self.scale)? }); }
        Ok(self.font.as_mut().unwrap())
    }

    /// Width and height of a cell.
    pub fn cell(&mut self) -> (f32, f32) { self.font().map_or((8.0, 16.0), |f| (f.width, f.height)) }

    /// Lets go of the panel, which belongs to the thread of the window. Nothing is drawn after this.
    pub fn detach(&mut self) {
        if let Some(panel) = self.panel.take() { unsafe { let _ = panel.SetSwapChain(std::ptr::null_mut()); } }
        self.surface = None;
    }

    unsafe fn make_surface(&self) -> Result<Surface> {
        unsafe {
            let mut device = None;
            let make = |kind, device: &mut Option<ID3D11Device>| D3D11CreateDevice(None, kind, HMODULE::default(), D3D11_CREATE_DEVICE_BGRA_SUPPORT, None, D3D11_SDK_VERSION, Some(device), None, None);
            make(D3D_DRIVER_TYPE_HARDWARE, &mut device).or_else(|_| make(D3D_DRIVER_TYPE_WARP, &mut device))?;
            let dxgi: IDXGIDevice = device.unwrap().cast()?;
            let context = self.d2d.CreateDevice(&dxgi)?.CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE)?;
            // Text over a transparent ground cannot use the colors of subpixels.
            context.SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
            let factory: IDXGIFactory2 = dxgi.GetAdapter()?.GetParent()?;
            let about = DXGI_SWAP_CHAIN_DESC1 {
                Width: self.size.0, Height: self.size.1, Format: DXGI_FORMAT_B8G8R8A8_UNORM, SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 }, BufferUsage: DXGI_USAGE_RENDER_TARGET_OUTPUT,
                // With two, drawing twice between frames of the screen would wait for the screen.
                BufferCount: 3, Scaling: DXGI_SCALING_STRETCH, SwapEffect: DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL, AlphaMode: DXGI_ALPHA_MODE_PREMULTIPLIED, ..Default::default()
            };
            let chain = factory.CreateSwapChainForComposition(&dxgi, &about, None)?;
            let brush = context.CreateSolidColorBrush(&rgba(0, 1.0), None)?;
            if let Some(panel) = &self.panel { panel.SetSwapChain(chain.as_raw()).ok()?; }
            Ok(Surface { chain, context, brush, size: self.size, scale: 0.0, target: None })
        }
    }

    unsafe fn prepare(&mut self) -> Result<()> {
        unsafe {
            if self.surface.is_none() { self.surface = Some(self.make_surface()?); }
            let s = self.surface.as_mut().unwrap();
            if s.size != self.size {
                s.context.SetTarget(None);
                s.target = None;
                s.chain.ResizeBuffers(0, self.size.0, self.size.1, DXGI_FORMAT_UNKNOWN, DXGI_SWAP_CHAIN_FLAG(0))?;
                s.size = self.size;
            }
            if s.scale != self.scale {
                // The panel enlarges what it shows on a scaled screen; it is drawn in that size already.
                let small = 1.0 / self.scale;
                s.chain.cast::<IDXGISwapChain2>()?.SetMatrixTransform(&DXGI_MATRIX_3X2_F { _11: small, _22: small, ..Default::default() })?;
                s.scale = self.scale;
            }
            if s.target.is_none() {
                let surface: IDXGISurface = s.chain.GetBuffer(0)?;
                let about = D2D1_BITMAP_PROPERTIES1 {
                    pixelFormat: D2D1_PIXEL_FORMAT { format: DXGI_FORMAT_B8G8R8A8_UNORM, alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED }, dpiX: 96.0, dpiY: 96.0,
                    bitmapOptions: D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS_CANNOT_DRAW, ..Default::default()
                };
                let bitmap = s.context.CreateBitmapFromDxgiSurface(&surface, Some(&about))?;
                s.context.SetTarget(&bitmap);
                s.target = Some(bitmap);
            }
            Ok(())
        }
    }

    pub fn render(&mut self, term: &Term, focused: bool) -> Result<()> {
        if self.size.0 == 0 || self.size.1 == 0 || self.panel.is_none() { return Ok(()); }
        let first = unsafe { self.draw(term, focused) };
        if first.is_ok() { return first; }
        // The graphics driver may have been replaced, or the screen changed. A new device gets one chance.
        self.surface = None;
        unsafe { self.draw(term, focused) }
    }

    unsafe fn draw(&mut self, term: &Term, focused: bool) -> Result<()> {
        unsafe {
            self.font()?;
            self.prepare()?;
            let (s, font) = (self.surface.as_ref().unwrap(), self.font.as_mut().unwrap());
            let mut painter = Painter { d2d: &self.d2d, context: &s.context, brush: &s.brush, dwrite: &self.dwrite, font, theme: &self.theme };
            s.context.BeginDraw();
            s.context.Clear(Some(&rgba(self.theme.ground, (self.theme.ground >> 24) as f32 / 255.0)));
            for y in 0..term.rows { painter.row(term, y, focused); }
            s.context.EndDraw(None, None)?;
            s.chain.Present(0, DXGI_PRESENT(0)).ok()
        }
    }
}

struct Painter<'a> { d2d: &'a ID2D1Factory1, context: &'a ID2D1DeviceContext, brush: &'a ID2D1SolidColorBrush, dwrite: &'a IDWriteFactory, font: &'a mut Font, theme: &'a Theme }

/// Neighbors that are drawn at once.
#[derive(Default)]
struct Run { face: usize, color: u32, alpha: f32, x: f32, glyphs: Vec<u16>, advances: Vec<f32> }

impl Painter<'_> {
    unsafe fn fill(&self, r: D2D_RECT_F, color: u32, alpha: f32) { unsafe { self.brush.SetColor(&rgba(color, alpha)); self.context.FillRectangle(&r, self.brush); } }

    unsafe fn flush(&self, run: &mut Run, top: f32) {
        if !run.glyphs.is_empty() {
            unsafe { self.glyphs(run, self.font.size, top + self.font.baseline); }
        }
        run.glyphs.clear();
        run.advances.clear();
    }

    unsafe fn glyphs(&self, run: &Run, size: f32, baseline: f32) {
        let glyphs = DWRITE_GLYPH_RUN {
            fontFace: ManuallyDrop::new(Some(self.font.faces[run.face].clone())), fontEmSize: size, glyphCount: run.glyphs.len() as u32,
            glyphIndices: run.glyphs.as_ptr(), glyphAdvances: run.advances.as_ptr(), ..Default::default()
        };
        unsafe {
            self.brush.SetColor(&rgba(run.color, run.alpha));
            self.context.DrawGlyphRun(Vector2 { X: run.x, Y: baseline }, &glyphs, None, self.brush, DWRITE_MEASURING_MODE_NATURAL);
        }
        drop(ManuallyDrop::into_inner(glyphs.fontFace));
    }

    /// Draws a symbol from the font of the program. There each one fills a square, whose middle belongs in the middle of the line.
    unsafe fn symbol(&self, c: char, run: &Run, top: f32, space_follows: bool) {
        // How far the middle of the square lies above the baseline.
        const MIDDLE: f32 = 0.3;
        let (w, h) = (self.font.width, self.font.height);
        if ('\u{e0c0}'..='\u{e0d7}').contains(&c) {
            // More separators, which are as high as the line.
            let stretch = h / w;
            let middle = top + h / 2.0;
            unsafe {
                self.context.SetTransform(&Matrix3x2 { M11: 1.0, M12: 0.0, M21: 0.0, M22: stretch, M31: 0.0, M32: middle * (1.0 - stretch) });
                self.glyphs(run, w, middle + MIDDLE * w);
                self.context.SetTransform(&Matrix3x2::identity());
            }
            return;
        }
        // In one cell they are hard to make out, so they reach into a space that follows.
        let size = if space_follows { (1.6 * w).min(h) } else { w };
        unsafe { self.glyphs(run, size, top + h / 2.0 + MIDDLE * size); }
    }

    unsafe fn row(&mut self, term: &Term, y: usize, focused: bool) {
        unsafe {
            let (w, h, t) = (self.font.width, self.font.height, self.theme);
            let (row, top) = (term.visible(y), y as f32 * h);
            let selected = term.selected_in(y).unwrap_or((0, 0));
            let cursor = term.cursor().filter(|c| c.1 == y && term.show_cursor).map(|c| c.0);
            // The cursor covers a wide character as a whole.
            let cursor = cursor.map(|x| if x > 0 && row.get(x).ch == RIGHT_HALF { x - 1 } else { x });
            let cursor_width = cursor.map_or(w, |x| if x + 1 < term.cols && row.get(x + 1).ch == RIGHT_HALF { 2.0 * w } else { w });
            let solid = cursor.filter(|_| focused && term.shape == CursorShape::Block);

            // Text color, its opacity, and the ground when it is not that of the panel.
            let look = |x: usize| {
                let s = row.get(x).style;
                let fg = match s.fg { Color::Indexed(i @ 0..=7) if s.attrs & BOLD != 0 => Color::Indexed(i + 8), c => c };
                let (mut text, mut back) = (t.color(fg, t.text()), (s.bg != Color::Default).then(|| t.color(s.bg, 0)));
                if (s.attrs & INVERSE != 0) != term.inverted { (text, back) = (back.unwrap_or(t.back()), Some(text)); }
                (text, if s.attrs & HIDDEN != 0 { 0.0 } else if s.attrs & DIM != 0 { 0.6 } else { 1.0 }, back)
            };

            let mut x = 0;
            while x < term.cols {
                let back = look(x).2;
                let start = x;
                while x < term.cols && look(x).2 == back { x += 1; }
                if let Some(back) = back { self.fill(rect(start as f32 * w, top, (x - start) as f32 * w, h), back, 1.0); }
            }
            if selected.0 < selected.1 { self.fill(rect(selected.0 as f32 * w, top, (selected.1 - selected.0) as f32 * w, h), t.accent, if focused { 0.45 } else { 0.25 }); }
            if let Some(x) = solid { self.fill(rect(x as f32 * w, top, cursor_width, h), t.text(), 1.0); }

            let mut run = Run::default();
            for x in 0..term.cols {
                let cell = row.get(x);
                if cell.ch == RIGHT_HALF { continue; }
                let left = x as f32 * w;
                let (mut color, alpha, _) = look(x);
                if solid == Some(x) { color = t.back(); }
                let attrs = cell.style.attrs;
                let wide = x + 1 < term.cols && row.get(x + 1).ch == RIGHT_HALF;
                let width = if wide { 2.0 * w } else { w };
                if attrs & (UNDERLINE | STRIKE) != 0 && alpha > 0.0 {
                    let thick = self.thickness();
                    if attrs & UNDERLINE != 0 { self.fill(rect(left, (top + self.font.baseline + thick + 1.0).min(top + h - thick), width, thick), color, alpha); }
                    if attrs & STRIKE != 0 { self.fill(rect(left, (top + self.font.baseline - self.font.size * 0.28).round(), width, thick), color, alpha); }
                }
                let face = (attrs & BOLD != 0) as usize | ((attrs & ITALIC != 0) as usize) << 1;
                if (run.face, run.color, run.alpha) != (face, color, alpha) || cell.ch == ' ' && run.glyphs.is_empty() { self.flush(&mut run, top); (run.face, run.color, run.alpha) = (face, color, alpha); }
                if alpha == 0.0 || (cell.ch == ' ' && cell.marks.is_none() && run.glyphs.is_empty()) { continue; }
                if self.block(cell.ch, left, top, color, alpha) || self.line(cell.ch, left, top, color, alpha) || self.separator(cell.ch, left, top, color, alpha) { self.flush(&mut run, top); continue; }
                let glyph = if cell.marks.is_some() { 0 } else { self.font.glyph(face, cell.ch) };
                if glyph == 0 {
                    self.flush(&mut run, top);
                    let symbol = if cell.marks.is_some() { 0 } else { self.font.symbol(self.dwrite, cell.ch) };
                    if symbol != 0 {
                        let space_follows = x + 1 < term.cols && row.get(x + 1).ch == ' ';
                        self.symbol(cell.ch, &Run { face: SYMBOLS, color, alpha, x: left, glyphs: vec![symbol], advances: vec![width] }, top, space_follows);
                        continue;
                    }
                    self.foreign(cell, face, left, top, color, alpha);
                    continue;
                }
                if run.glyphs.is_empty() { run.x = left; }
                run.glyphs.push(glyph);
                run.advances.push(width);
            }
            self.flush(&mut run, top);

            if let Some(x) = cursor.filter(|_| solid.is_none()) {
                let (left, line) = (x as f32 * w, (self.font.size / 10.0).round().max(1.0));
                match term.shape {
                    CursorShape::Bar => self.fill(rect(left, top, line, h), t.text(), 1.0),
                    CursorShape::Underline => self.fill(rect(left, top + h - line, cursor_width, line), t.text(), 1.0),
                    CursorShape::Block => {
                        self.brush.SetColor(&rgba(t.text(), 0.7));
                        self.context.DrawRectangle(&rect(left + 0.5, top + 0.5, cursor_width - 1.0, h - 1.0), self.brush, 1.0, None);
                    }
                }
            }
        }
    }

    /// Draws a character that the font lacks, or one with accents.
    unsafe fn foreign(&mut self, cell: &Cell, face: usize, left: f32, top: f32, color: u32, alpha: f32) {
        let mut text = String::from(cell.ch);
        if let Some(marks) = &cell.marks { text.push_str(marks); }
        let key = (face, text);
        if !self.font.foreign.contains_key(&key) {
            if self.font.foreign.len() > 2000 { self.font.foreign.clear(); }
            let wide: Vec<u16> = key.1.encode_utf16().collect();
            let room = cell.ch.width().unwrap_or(1).max(1) as f32 * self.font.width;
            let Ok(layout) = (unsafe { self.dwrite.CreateTextLayout(&wide, &self.font.formats[face], room, self.font.height) }) else { return };
            self.font.foreign.insert(key.clone(), layout);
        }
        unsafe {
            self.brush.SetColor(&rgba(color, alpha));
            self.context.DrawTextLayout(Vector2 { X: left, Y: top }, &self.font.foreign[&key], self.brush, D2D1_DRAW_TEXT_OPTIONS_ENABLE_COLOR_FONT);
        }
    }

    /// Draws in a cell without touching its neighbors.
    unsafe fn clipped(&self, area: D2D_RECT_F, color: u32, alpha: f32, draw: impl FnOnce()) {
        unsafe {
            self.brush.SetColor(&rgba(color, alpha));
            self.context.PushAxisAlignedClip(&area, D2D1_ANTIALIAS_MODE_ALIASED);
            draw();
            self.context.PopAxisAlignedClip();
        }
    }

    unsafe fn stroke(&self, from: (f32, f32), to: (f32, f32), thick: f32) {
        unsafe { self.context.DrawLine(Vector2 { X: from.0, Y: from.1 }, Vector2 { X: to.0, Y: to.1 }, self.brush, thick, None); }
    }

    unsafe fn triangle(&self, corners: [(f32, f32); 3]) -> Result<()> {
        unsafe {
            let [a, b, c] = corners.map(|(x, y)| Vector2 { X: x, Y: y });
            let shape = self.d2d.CreatePathGeometry()?;
            let sink = shape.Open()?;
            sink.BeginFigure(a, D2D1_FIGURE_BEGIN_FILLED);
            sink.AddLine(b);
            sink.AddLine(c);
            sink.EndFigure(D2D1_FIGURE_END_CLOSED);
            sink.Close()?;
            self.context.FillGeometry(&shape, self.brush, None);
            Ok(())
        }
    }

    /// The Powerline shapes between the parts of a prompt. They have to be exactly as high as a line, which those of a font
    /// rarely are, or edges show.
    unsafe fn separator(&self, c: char, left: f32, top: f32, color: u32, alpha: f32) -> bool {
        if !('\u{e0b0}'..='\u{e0bf}').contains(&c) { return false; }
        let (w, h) = (self.font.width, self.font.height);
        let (right, bottom, middle, thick) = (left + w, top + h, top + h / 2.0, self.thickness());
        let (tl, tr, bl, br) = ((left, top), (right, top), (left, bottom), (right, bottom));
        let half_circle = |x: f32, inset: f32| D2D1_ELLIPSE { point: Vector2 { X: x, Y: middle }, radiusX: w - inset, radiusY: h / 2.0 - inset };
        unsafe {
            self.clipped(rect(left, top, w, h), color, alpha, || {
                match c as u32 - 0xe0b0 {
                    0 => { let _ = self.triangle([tl, (right, middle), bl]); }
                    1 => { self.stroke(tl, (right, middle), thick); self.stroke((right, middle), bl, thick); }
                    2 => { let _ = self.triangle([tr, (left, middle), br]); }
                    3 => { self.stroke(tr, (left, middle), thick); self.stroke((left, middle), br, thick); }
                    4 => self.context.FillEllipse(&half_circle(left, 0.0), self.brush),
                    5 => self.context.DrawEllipse(&half_circle(left, thick / 2.0), self.brush, thick, None),
                    6 => self.context.FillEllipse(&half_circle(right, 0.0), self.brush),
                    7 => self.context.DrawEllipse(&half_circle(right, thick / 2.0), self.brush, thick, None),
                    8 => { let _ = self.triangle([tl, bl, br]); }
                    10 => { let _ = self.triangle([tr, br, bl]); }
                    12 => { let _ = self.triangle([tl, tr, bl]); }
                    14 => { let _ = self.triangle([tl, tr, br]); }
                    9 | 15 => self.stroke(tl, br, thick),
                    _ => self.stroke(bl, tr, thick),
                }
            });
        }
        true
    }

    fn thickness(&self) -> f32 { (self.font.size / 14.0).round().max(1.0) }

    /// Thin lines and their corners, which prompts of two lines are framed with. They meet at any height of a line.
    unsafe fn line(&self, c: char, left: f32, top: f32, color: u32, alpha: f32) -> bool {
        const UP: u8 = 1;
        const RIGHT: u8 = 2;
        const DOWN: u8 = 4;
        const LEFT: u8 = 8;
        let (arms, round) = match c {
            '─' => (LEFT | RIGHT, false),
            '│' => (UP | DOWN, false),
            '┌' => (RIGHT | DOWN, false),
            '┐' => (LEFT | DOWN, false),
            '└' => (UP | RIGHT, false),
            '┘' => (UP | LEFT, false),
            '├' => (UP | RIGHT | DOWN, false),
            '┤' => (UP | LEFT | DOWN, false),
            '┬' => (LEFT | RIGHT | DOWN, false),
            '┴' => (LEFT | RIGHT | UP, false),
            '┼' => (LEFT | RIGHT | UP | DOWN, false),
            '╭' => (RIGHT | DOWN, true),
            '╮' => (LEFT | DOWN, true),
            '╰' => (UP | RIGHT, true),
            '╯' => (UP | LEFT, true),
            '╴' => (LEFT, false),
            '╵' => (UP, false),
            '╶' => (RIGHT, false),
            '╷' => (DOWN, false),
            _ => return false,
        };
        let (w, h, thick) = (self.font.width, self.font.height, self.thickness());
        let has = |arm: u8| arms & arm != 0;
        // Where the lines of the cell cross.
        let (x, y) = (((w - thick) / 2.0).floor(), ((h - thick) / 2.0).floor());
        // A round corner takes the place of the crossing, and of a part of both lines.
        let radius = if round { (x.min(y).min(w - x - thick).min(h - y - thick)).max(0.0) } else { 0.0 };
        let bar = |from_x: f32, from_y: f32, to_x: f32, to_y: f32| {
            if to_x > from_x && to_y > from_y { unsafe { self.fill(rect(left + from_x, top + from_y, to_x - from_x, to_y - from_y), color, alpha) } }
        };
        if !round { bar(if has(LEFT) { 0.0 } else { x }, y, if has(RIGHT) { w } else { x + thick }, y + thick); }
        else if has(LEFT) { bar(0.0, y, x - radius, y + thick); }
        else { bar(x + thick + radius, y, w, y + thick); }
        if has(UP) { bar(x, 0.0, x + thick, y - radius); }
        if has(DOWN) { bar(x, y + thick + radius, x + thick, h); }
        if round {
            let center = (if has(LEFT) { x - radius } else { x + thick + radius }, if has(UP) { y - radius } else { y + thick + radius });
            let area = rect(left + if has(LEFT) { x - radius } else { x }, top + if has(UP) { y - radius } else { y }, radius + thick, radius + thick);
            let r = radius + thick / 2.0;
            let circle = D2D1_ELLIPSE { point: Vector2 { X: left + center.0, Y: top + center.1 }, radiusX: r, radiusY: r };
            unsafe { self.clipped(area, color, alpha, || self.context.DrawEllipse(&circle, self.brush, thick, None)); }
        }
        true
    }

    /// Bars and blocks fill their cell to the edge, so that progress bars have no gaps.
    unsafe fn block(&self, c: char, left: f32, top: f32, color: u32, alpha: f32) -> bool {
        if !('\u{2580}'..='\u{259f}').contains(&c) { return false; }
        let (w, h) = (self.font.width, self.font.height);
        let part = |x: f32, y: f32, pw: f32, ph: f32| {
            let (x0, y0, x1, y1) = ((x * w).round(), (y * h).round(), ((x + pw) * w).round(), ((y + ph) * h).round());
            unsafe { self.fill(rect(left + x0, top + y0, (x1 - x0).max(1.0), (y1 - y0).max(1.0)), color, alpha) }
        };
        let n = c as u32;
        match n {
            0x2580 => part(0.0, 0.0, 1.0, 0.5),
            0x2581..=0x2588 => { let f = (n - 0x2580) as f32 / 8.0; part(0.0, 1.0 - f, 1.0, f) }
            0x2589..=0x258f => part(0.0, 0.0, (0x2590 - n) as f32 / 8.0, 1.0),
            0x2590 => part(0.5, 0.0, 0.5, 1.0),
            0x2591..=0x2593 => unsafe { self.fill(rect(left, top, w, h), color, alpha * (n - 0x2590) as f32 / 4.0) },
            0x2594 => part(0.0, 0.0, 1.0, 0.125),
            0x2595 => part(0.875, 0.0, 0.125, 1.0),
            _ => {
                // Upper left, upper right, lower left, lower right.
                let quarters = [0b0010, 0b0001, 0b1000, 0b1011, 0b1001, 0b1110, 0b1101, 0b0100, 0b0110, 0b0111][(n - 0x2596) as usize];
                for (bit, x, y) in [(8, 0.0, 0.0), (4, 0.5, 0.0), (2, 0.0, 0.5), (1, 0.5, 0.5)] { if quarters & bit != 0 { part(x, y, 0.5, 0.5); } }
            }
        }
        true
    }
}
