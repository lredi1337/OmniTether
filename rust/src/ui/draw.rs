//! Рисование окна: список фигур и текстов → картинка в памяти → экран. Без видеокарты и библиотек: так окно почти не занимает памяти.

use std::{cell::RefCell, collections::HashMap, ptr::null_mut, sync::Arc};

use omnitether::{cam::Picture, win::wide};
use qrcodegen::QrCode;
use windows_sys::Win32::{
    Foundation::RECT,
    Graphics::Gdi::{
        BI_RGB, BITMAPINFO, BITMAPINFOHEADER, BitBlt, CLEARTYPE_QUALITY, CreateCompatibleDC, CreateDIBSection, CreateFontW, DEFAULT_CHARSET, DIB_RGB_COLORS,
        DT_CALCRECT, DT_CENTER, DT_END_ELLIPSIS, DT_LEFT, DT_NOPREFIX, DT_RIGHT, DT_SINGLELINE, DT_VCENTER, DT_WORDBREAK, DeleteDC, DeleteObject, DrawTextW,
        GdiFlush, GetTextFaceW, HBITMAP, HDC, HFONT, IntersectClipRect, RestoreDC, SRCCOPY, SaveDC, SelectObject, SetBkMode, SetTextColor, TRANSPARENT,
    },
};

pub type Color = u32;

/// Цвета в виде 0xRRGGBB, те же, что в версии на C#.
pub mod color {
    use super::Color;
    pub const BG: Color = 0x0E0F11;
    pub const SIDEBAR: Color = 0x141518;
    pub const CARD: Color = 0x1A1B1F;
    pub const INPUT: Color = 0x202126;
    pub const BUTTON: Color = 0x222328;
    pub const LINE: Color = 0x2A2B31;
    pub const HOVER: Color = 0x2A2B31;
    pub const PRESS: Color = 0x33343B;
    /// Рамка под курсором.
    pub const EDGE: Color = 0x3E3F47;
    /// Надпись на недоступной кнопке.
    pub const OFF: Color = 0x55565E;
    /// Фон предпросмотра камеры.
    pub const SCREEN: Color = 0x08090A;
    pub const TEXT: Color = 0xECECEF;
    pub const DIM: Color = 0x8E8F98;
    pub const ACCENT: Color = 0xE53935;
    pub const ACCENT_HOVER: Color = 0xF04B46;
    pub const ACCENT_PRESS: Color = 0xB71C1C;
    pub const ACCENT_BG: Color = 0x2A1A1B;
    pub const GREEN: Color = 0x2ECC71;
    pub const YELLOW: Color = 0xF1C40F;
    pub const WHITE: Color = 0xFFFFFF;
}

/// COLORREF: порядок байтов обратный.
pub fn colorref(c: Color) -> u32 {
    c.swap_bytes() >> 8
}

fn mix(under: Color, over: Color, part: f32) -> Color {
    let channel = |shift: u32| {
        let (a, b) = ((under >> shift & 255) as f32, (over >> shift & 255) as f32);
        ((a + (b - a) * part + 0.5) as u32) << shift
    };
    channel(16) | channel(8) | channel(0)
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Rect {
    pub l: i32,
    pub t: i32,
    pub r: i32,
    pub b: i32,
}

impl Rect {
    pub fn new(x: i32, y: i32, w: i32, h: i32) -> Self {
        Self { l: x, t: y, r: x + w, b: y + h }
    }
    pub fn w(&self) -> i32 {
        self.r - self.l
    }
    pub fn h(&self) -> i32 {
        self.b - self.t
    }
    pub fn has(&self, x: i32, y: i32) -> bool {
        (self.l..self.r).contains(&x) && (self.t..self.b).contains(&y)
    }
    pub fn inset(&self, n: i32) -> Self {
        Self { l: self.l + n, t: self.t + n, r: self.r - n, b: self.b - n }
    }
    pub fn and(&self, o: &Self) -> Self {
        Self { l: self.l.max(o.l), t: self.t.max(o.t), r: self.r.min(o.r), b: self.b.min(o.b) }
    }
    /// Наименьший прямоугольник, в котором помещаются оба.
    pub fn with(&self, o: &Self) -> Self {
        if self.is_empty() {
            return *o;
        }
        Self { l: self.l.min(o.l), t: self.t.min(o.t), r: self.r.max(o.r), b: self.b.max(o.b) }
    }
    pub fn is_empty(&self) -> bool {
        self.l >= self.r || self.t >= self.b
    }
}

impl From<Rect> for RECT {
    fn from(r: Rect) -> Self {
        Self { left: r.l, top: r.t, right: r.r, bottom: r.b }
    }
}

impl From<RECT> for Rect {
    fn from(r: RECT) -> Self {
        Self { l: r.left, t: r.top, r: r.right, b: r.bottom }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum Style {
    Title,
    Logo,
    Heading,
    /// Название в строке.
    Name,
    Nav,
    Body,
    Small,
    Mono,
    /// Значок из системного шрифта; число — размер.
    Icon(u8),
}

impl Style {
    /// Шрифты по предпочтению, размер в точках при 100 % и жирность.
    fn font(self) -> (&'static [&'static str], f32, i32) {
        const DISPLAY: &[&str] = &["Segoe UI Variable Display", "Segoe UI"];
        const TEXT: &[&str] = &["Segoe UI Variable Text", "Segoe UI"];
        match self {
            Self::Title => (DISPLAY, 26.0, 600),
            Self::Logo => (DISPLAY, 23.0, 700),
            Self::Heading => (TEXT, 15.5, 600),
            Self::Name => (TEXT, 13.5, 600),
            Self::Nav => (TEXT, 13.5, 400),
            Self::Body => (TEXT, 13.0, 400),
            Self::Small => (TEXT, 12.0, 400),
            Self::Mono => (&["Cascadia Mono", "Consolas"], 12.0, 400),
            Self::Icon(size) => (&["Segoe Fluent Icons", "Segoe MDL2 Assets"], size as f32, 400),
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Align {
    Left,
    Center,
    Right,
    /// С переносом строк; остальные — в одну строку.
    Wrap,
}

#[derive(Clone, PartialEq)]
pub enum Item {
    Box { r: Rect, radius: i32, fill: Color, border: Option<Color> },
    Text { r: Rect, text: String, style: Style, color: Color, align: Align },
    Picture { r: Rect, picture: Arc<Picture> },
    Qr { r: Rect, code: Arc<QrCode> },
}

impl Item {
    pub fn rect(&self) -> Rect {
        match self {
            Self::Box { r, .. } | Self::Text { r, .. } | Self::Picture { r, .. } | Self::Qr { r, .. } => *r,
        }
    }
}

/// Шрифты для одного масштаба экрана; здесь же измеряется текст.
pub struct Fonts {
    dc: HDC,
    scale: f32,
    made: RefCell<HashMap<Style, HFONT>>,
}

impl Fonts {
    pub fn new(scale: f32) -> Self {
        // SAFETY: контекст в памяти удаляется в Drop
        Self { dc: unsafe { CreateCompatibleDC(null_mut()) }, scale, made: Default::default() }
    }

    pub fn get(&self, style: Style) -> HFONT {
        *self.made.borrow_mut().entry(style).or_insert_with(|| {
            let (names, size, weight) = style.font();
            let height = -(size * self.scale).round() as i32;
            let mut font: HFONT = null_mut();
            for name in names {
                let face = wide(name);
                // SAFETY: строка заканчивается нулём; прежний вариант шрифта ни к чему не выбран
                unsafe {
                    if !font.is_null() {
                        DeleteObject(font);
                    }
                    font = CreateFontW(height, 0, 0, 0, weight, 0, 0, 0, DEFAULT_CHARSET.into(), 0, 0, CLEARTYPE_QUALITY.into(), 0, face.as_ptr());
                    let old = SelectObject(self.dc, font);
                    let mut got = [0u16; 64];
                    let n = GetTextFaceW(self.dc, 64, got.as_mut_ptr());
                    SelectObject(self.dc, old);
                    if got[..n.max(0) as usize] == face[..] {
                        break; // если шрифта нет, Windows подставляет другой
                    }
                }
            }
            font
        })
    }

    /// Ширина и высота текста; `width` — где переносить.
    pub fn measure(&self, text: &str, style: Style, width: Option<i32>) -> (i32, i32) {
        let mut s: Vec<u16> = text.encode_utf16().collect();
        let mut r = RECT { left: 0, top: 0, right: width.unwrap_or(i32::MAX / 2), bottom: 0 };
        let wrap = if width.is_some() { DT_WORDBREAK } else { DT_SINGLELINE };
        // SAFETY: длина строки передана; с DT_CALCRECT меняется только r
        unsafe {
            let old = SelectObject(self.dc, self.get(style));
            DrawTextW(self.dc, s.as_mut_ptr(), s.len() as i32, &mut r, DT_CALCRECT | DT_NOPREFIX | wrap);
            SelectObject(self.dc, old);
        }
        (r.right, r.bottom)
    }
}

impl Drop for Fonts {
    fn drop(&mut self) {
        // SAFETY: шрифты ни к какому контексту не выбраны; всё создано нами
        unsafe {
            self.made.get_mut().values().for_each(|&f| _ = DeleteObject(f));
            DeleteDC(self.dc);
        }
    }
}

/// Картинка окна в памяти.
pub struct Canvas {
    dc: HDC,
    bitmap: HBITMAP,
    bits: *mut u32,
    pub w: i32,
    pub h: i32,
}

impl Canvas {
    pub fn new(w: i32, h: i32) -> Option<Self> {
        let (w, h) = (w.max(1), h.max(1));
        let header = BITMAPINFOHEADER {
            biSize: size_of::<BITMAPINFOHEADER>() as u32,
            biWidth: w,
            biHeight: -h, // строки сверху вниз
            biPlanes: 1,
            biBitCount: 32,
            biCompression: BI_RGB,
            ..Default::default()
        };
        let info = BITMAPINFO { bmiHeader: header, ..Default::default() };
        let mut bits = null_mut();
        // SAFETY: описание живёт до конца вызова; bits действителен, пока жив bitmap
        unsafe {
            let bitmap = CreateDIBSection(null_mut(), &info, DIB_RGB_COLORS, &mut bits, null_mut(), 0);
            if bitmap.is_null() {
                return None;
            }
            let dc = CreateCompatibleDC(null_mut());
            SelectObject(dc, bitmap);
            SetBkMode(dc, TRANSPARENT as i32);
            Some(Self { dc, bitmap, bits: bits.cast(), w, h })
        }
    }

    fn whole(&self) -> Rect {
        Rect::new(0, 0, self.w, self.h)
    }

    fn row(&mut self, y: i32) -> &mut [u32] {
        assert!((0..self.h).contains(&y));
        // SAFETY: строка y целиком внутри картинки w × h, а &mut self не даёт взять её дважды
        unsafe { std::slice::from_raw_parts_mut(self.bits.add(y as usize * self.w as usize), self.w as usize) }
    }

    /// Нарисовать то, что попадает в `clip`.
    pub fn draw(&mut self, item: &Item, clip: Rect, fonts: &Fonts) {
        let clip = clip.and(&self.whole());
        if item.rect().and(&clip).is_empty() {
            return;
        }
        match item {
            Item::Box { r, radius, fill, border } => {
                self.start_pixels();
                if let Some(c) = border {
                    let line = (fonts.scale + 0.25) as i32;
                    self.fill(*r, *radius, *c, clip);
                    self.fill(r.inset(line), radius - line, *fill, clip);
                } else {
                    self.fill(*r, *radius, *fill, clip);
                }
            }
            Item::Text { r, text, style, color, align } => self.text(*r, text, fonts.get(*style), *color, *align, clip),
            Item::Picture { r, picture: p } => {
                self.start_pixels();
                let place = Rect::new(r.l, r.t, p.width as i32, p.height as i32).and(&clip);
                for y in place.t..place.b {
                    let from = (y - r.t) as usize * p.width + (place.l - r.l) as usize;
                    let n = place.w().max(0) as usize;
                    self.row(y)[place.l as usize..][..n].copy_from_slice(&p.pixels[from..][..n]);
                }
            }
            Item::Qr { r, code } => {
                self.start_pixels();
                let size = r.w() / code.size();
                for y in 0..code.size() {
                    for x in (0..code.size()).filter(|&x| code.get_module(x, y)) {
                        self.fill(Rect::new(r.l + x * size, r.t + y * size, size, size), 0, color::SIDEBAR, clip);
                    }
                }
            }
        }
    }

    /// Дождаться, пока Windows допишет текст, прежде чем трогать точки самим.
    fn start_pixels(&self) {
        // SAFETY: вызов без параметров
        unsafe { GdiFlush() };
    }

    /// Прямоугольник со сглаженными углами; круг — когда радиус равен половине стороны.
    fn fill(&mut self, r: Rect, radius: i32, c: Color, clip: Rect) {
        let v = r.and(&clip);
        if v.is_empty() {
            return;
        }
        let radius = radius.clamp(0, r.w().min(r.h()) / 2);
        let middle = (r.l + radius, r.r - radius);
        for y in v.t..v.b {
            // на сколько строка заходит в скруглённую часть
            let dy = (r.t + radius - y).max(y + 1 - (r.b - radius)).max(0) as f32 - 0.5;
            let row = self.row(y);
            if dy < 0.0 {
                row[v.l as usize..v.r as usize].fill(c);
                continue;
            }
            for x in v.l..v.r {
                if (middle.0..middle.1).contains(&x) {
                    let end = middle.1.min(v.r);
                    row[x as usize..end as usize].fill(c);
                    break;
                }
                row[x as usize] = corner(row[x as usize], c, (r.l + radius - x) as f32 - 0.5, dy, radius as f32);
            }
            for x in middle.1.max(v.l)..v.r {
                row[x as usize] = corner(row[x as usize], c, (x + 1 - middle.1) as f32 - 0.5, dy, radius as f32);
            }
        }
    }

    fn text(&mut self, r: Rect, text: &str, font: HFONT, color: Color, align: Align, clip: Rect) {
        let mut s: Vec<u16> = text.encode_utf16().collect();
        let line = DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS;
        let flags = match align {
            Align::Left => line | DT_LEFT,
            Align::Center => line | DT_CENTER,
            Align::Right => line | DT_RIGHT,
            Align::Wrap => DT_WORDBREAK,
        };
        // SAFETY: контекст и шрифт живы, длина строки передана; SaveDC и RestoreDC возвращают область и шрифт
        unsafe {
            let saved = SaveDC(self.dc);
            IntersectClipRect(self.dc, clip.l, clip.t, clip.r, clip.b);
            SelectObject(self.dc, font);
            SetTextColor(self.dc, colorref(color));
            DrawTextW(self.dc, s.as_mut_ptr(), s.len() as i32, &mut r.into(), flags | DT_NOPREFIX);
            RestoreDC(self.dc, saved);
        }
    }

    pub fn show(&self, to: HDC, r: Rect) {
        // SAFETY: оба контекста живы
        unsafe { BitBlt(to, r.l, r.t, r.w(), r.h(), self.dc, r.l, r.t, SRCCOPY) };
    }

    #[cfg(test)]
    fn at(&mut self, x: i32, y: i32) -> Color {
        self.row(y)[x as usize] & 0xFF_FFFF
    }
}

impl Drop for Canvas {
    fn drop(&mut self) {
        // SAFETY: оба объекта созданы нами; картинку удаляем после контекста, в котором она выбрана
        unsafe {
            DeleteDC(self.dc);
            DeleteObject(self.bitmap);
        }
    }
}

/// Точка угла: `dx`, `dy` — расстояние её середины от центра скругления.
fn corner(under: Color, c: Color, dx: f32, dy: f32, radius: f32) -> Color {
    let part = radius - dx.hypot(dy) + 0.5;
    if part >= 1.0 {
        c
    } else if part <= 0.0 {
        under
    } else {
        mix(under, c, part)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const ALL: Rect = Rect { l: 0, t: 0, r: 1000, b: 1000 };

    #[test]
    fn boxes() {
        let (mut c, fonts) = (Canvas::new(40, 30).unwrap(), Fonts::new(1.0));
        let r = Rect::new(5, 5, 20, 20);
        c.draw(&Item::Box { r, radius: 8, fill: color::GREEN, border: None }, ALL, &fonts);
        assert_eq!([c.at(5, 5), c.at(24, 24), c.at(4, 15), c.at(25, 15)], [0; 4], "углы и соседи не закрашены");
        assert_eq!([c.at(15, 5), c.at(15, 24), c.at(5, 15), c.at(24, 15), c.at(15, 15)], [color::GREEN; 5]);
        // слева и справа, сверху и снизу одинаково
        for (x, y) in (0..20).flat_map(|x| (0..20).map(move |y| (x, y))) {
            assert_eq!(c.at(5 + x, 5 + y), c.at(24 - x, 24 - y), "{x} {y}");
            assert_eq!(c.at(5 + x, 5 + y), c.at(5 + y, 5 + x), "{x} {y}");
        }
        c.draw(&Item::Box { r: Rect::new(-10, -10, 100, 100), radius: 0, fill: 0xFF, border: Some(1) }, Rect::new(0, 0, 3, 3), &fonts);
        assert_eq!((c.at(2, 2), c.at(3, 2), c.at(15, 15)), (0xFF, 0, color::GREEN), "за пределами clip ничего не меняется");
    }

    #[test]
    fn text_and_pictures() {
        let (mut c, fonts) = (Canvas::new(100, 40).unwrap(), Fonts::new(1.0));
        let (w, h) = fonts.measure("Привет", Style::Body, None);
        assert!((30..60).contains(&w) && (12..24).contains(&h));
        assert!(fonts.measure("Привет Привет Привет", Style::Body, Some(w + 2)).1 >= h * 3);
        let text = Item::Text { r: Rect::new(0, 0, 100, 40), text: "Привет".into(), style: Style::Body, color: color::WHITE, align: Align::Center };
        c.draw(&text, Rect::new(0, 0, 50, 40), &fonts);
        c.start_pixels();
        let lit = |c: &mut Canvas, from, to| (from..to).any(|x| (0..40).any(|y| c.at(x, y) != 0));
        assert!(lit(&mut c, 25, 50) && !lit(&mut c, 50, 100), "clip действует и на текст");

        let picture = Arc::new(Picture { width: 2, height: 2, pixels: vec![1, 2, 3, 4] });
        c.draw(&Item::Picture { r: Rect::new(98, 38, 2, 2), picture: picture.clone() }, ALL, &fonts);
        c.draw(&Item::Picture { r: Rect::new(-1, -1, 2, 2), picture }, ALL, &fonts);
        assert_eq!([c.at(98, 38), c.at(99, 38), c.at(98, 39), c.at(99, 39), c.at(0, 0)], [1, 2, 3, 4, 4]);
        assert_eq!(colorref(0x112233), 0x332211);
    }
}
