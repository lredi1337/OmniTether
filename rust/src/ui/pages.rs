//! Что и где нарисовано в окне. Страница каждый раз строится заново по текущему состоянию.
#![allow(clippy::too_many_arguments)] // место, размер и содержимое: структура ради каждой фигуры только удлинит код

use std::{
    net::Ipv4Addr,
    sync::Arc,
    time::{Duration, Instant},
};

use omnitether::{
    cam::Shot,
    link::{Activity, Session},
    system, update,
};

use super::{
    Act, CHECKING, Page, Slider, Switch, Ui,
    draw::{Align, Color, Fonts, Item, Rect, Style, color},
};

/// Функции в том порядке, в каком они на «Главной» и в полоске на телефоне: канал, модуль, название, пояснение, значок.
pub const FUNCS: [(&str, &str, &str, &str, &str); 4] = [
    ("spk", "sound", "Динамик", "Звук ПК → телефон", "\u{E767}"),
    ("mic", "sound", "Микрофон", "Телефон → микрофон ПК", "\u{E720}"),
    ("cam", "cam", "Камера", "Телефон → веб-камера", "\u{E714}"),
    ("input", "input", "Мышь и клавиатура", "Тачпад и ввод текста", "\u{E962}"),
];

/// Место, куда можно нажать.
pub struct Zone {
    pub r: Rect,
    pub act: Act,
    /// Лежит на прокручиваемой части.
    pub scrolls: bool,
}

/// Настоящее поле Windows поверх нарисованного окна.
#[derive(Clone, Copy, PartialEq)]
pub enum Edit {
    Port,
    Log,
}

#[derive(Default)]
pub struct Scene {
    /// true — рисовать только на прокручиваемой части.
    pub items: Vec<(Item, bool)>,
    pub zones: Vec<Zone>,
    /// Прокручиваемая часть окна.
    pub content: Rect,
    /// Высота страницы целиком.
    pub height: i32,
    pub edit: Option<(Edit, Rect)>,
    /// Место предпросмотра камеры.
    pub preview: Option<Rect>,
}

/// Адреса компьютера: перечислять адаптеры при каждой перерисовке долго.
#[derive(Default)]
pub struct Net {
    pub addresses: Vec<Ipv4Addr>,
    pub tether: Option<Ipv4Addr>,
}

impl Net {
    pub fn read() -> Self {
        let all = system::adapters();
        Self { addresses: system::local_addresses(&all), tether: system::usb_tether(&all) }
    }
}

#[derive(Clone, Copy, PartialEq)]
enum Look {
    Primary,
    Plain,
    /// Пункт меню; true — выбран.
    Ghost(bool),
}

struct Builder<'a> {
    ui: &'a Ui,
    fonts: &'a Fonts,
    scale: f32,
    s: Scene,
    scrolls: bool,
}

pub fn build(ui: &Ui, fonts: &Fonts, (w, h): (i32, i32), scale: f32) -> Scene {
    let mut b = Builder { ui, fonts, scale, s: Scene::default(), scrolls: false };
    let side = b.d(248.0);
    b.sidebar(side, h);
    b.scrolls = true;
    let area = Rect { l: side, t: 0, r: w, b: h };
    b.s.content = area;
    let (x, wide) = (side + b.d(32.0), (w - side - b.d(64.0)).max(b.d(200.0)));
    let top = b.d(26.0) - ui.scroll.get();
    let end = match ui.page.get() {
        Page::Home => b.home(x, top, wide),
        Page::Sound => b.sound(x, top, wide),
        Page::Cam => b.cam(x, top, wide),
        Page::Input => b.input(x, top, wide),
        Page::Settings => b.settings(x, top, wide.min(b.d(760.0))),
        Page::Log => b.log(x, top, wide, h),
        Page::Qr => b.qr(x, top, wide.min(b.d(520.0))),
        Page::Usb => b.usb(x, top, wide.min(b.d(620.0))),
    };
    b.s.height = end + ui.scroll.get() + b.d(32.0);
    b.scrollbar(area);
    b.s
}

impl Builder<'_> {
    fn d(&self, n: f32) -> i32 {
        (n * self.scale).round() as i32
    }

    fn is_over(&self, act: &Act) -> bool {
        self.ui.hover.borrow().as_ref() == Some(act)
    }

    fn is_focused(&self, act: &Act) -> bool {
        self.ui.focus.borrow().as_ref() == Some(act)
    }

    // ───────── простые фигуры ─────────

    fn put(&mut self, item: Item) {
        self.s.items.push((item, self.scrolls));
    }

    fn block(&mut self, r: Rect, radius: f32, fill: Color, border: Option<Color>) {
        let radius = self.d(radius);
        self.put(Item::Box { r, radius, fill, border });
    }

    /// Круг: левый край и середина по высоте.
    fn dot(&mut self, x: i32, middle: i32, size: f32, fill: Color) {
        let n = self.d(size);
        self.block(Rect::new(x, middle - n / 2, n, n), size, fill, None);
    }

    fn text(&mut self, r: Rect, text: impl Into<String>, style: Style, color: Color, align: Align) {
        self.put(Item::Text { r, text: text.into(), style, color, align });
    }

    /// Одна строка, начиная с точки. Возвращает ширину.
    fn label(&mut self, x: i32, y: i32, text: &str, style: Style, color: Color) -> i32 {
        let (w, h) = self.fonts.measure(text, style, None);
        self.text(Rect::new(x, y, w + 1, h), text, style, color, Align::Left);
        w
    }

    /// Абзац с переносом строк. Возвращает его низ.
    fn para(&mut self, x: i32, y: i32, w: i32, text: impl Into<String>, style: Style, color: Color) -> i32 {
        let text = text.into();
        let h = self.fonts.measure(&text, style, Some(w)).1;
        self.text(Rect::new(x, y, w, h), text, style, color, Align::Wrap);
        y + h
    }

    fn icon(&mut self, r: Rect, glyph: &str, size: u8, color: Color) {
        self.text(r, glyph, Style::Icon(size), color, Align::Center);
    }

    /// Значок на цветной плитке. Возвращает её размер.
    fn tile(&mut self, x: i32, y: i32, glyph: &str, bright: bool) -> i32 {
        let n = self.d(42.0);
        let (fill, ink) = if bright { (color::ACCENT_BG, color::ACCENT_HOVER) } else { (0x24252B, color::TEXT) };
        self.block(Rect::new(x, y, n, n), 11.0, fill, None);
        self.icon(Rect::new(x, y, n, n), glyph, 19, ink);
        n
    }

    /// Начать карточку: высота станет известна в `close`.
    fn open(&mut self, x: i32, y: i32, w: i32) -> usize {
        self.block(Rect::new(x, y, w, 0), 14.0, color::CARD, Some(color::LINE));
        self.s.items.len() - 1
    }

    fn close(&mut self, card: usize, bottom: i32) -> i32 {
        if let Item::Box { r, .. } = &mut self.s.items[card].0 {
            r.b = bottom;
        }
        bottom
    }

    // ───────── то, на что нажимают ─────────

    fn zone(&mut self, r: Rect, act: Act) {
        self.s.zones.push(Zone { r, act, scrolls: self.scrolls });
    }

    /// Рамка вокруг того, что выбрано с клавиатуры.
    fn focus(&mut self, r: Rect, radius: f32, fill: Color, act: &Act) {
        if self.is_focused(act) {
            self.block(r, radius, color::TEXT, None);
            self.block(r.inset(self.d(2.0)), radius - 2.0, fill, None);
        }
    }

    fn button_width(&self, text: &str, icon: bool) -> i32 {
        self.fonts.measure(text, Style::Body, None).0 + self.d(if icon { 54.0 } else { 30.0 })
    }

    fn button(&mut self, r: Rect, text: &str, icon: Option<&str>, look: Look, enabled: bool, act: Act) {
        let over = enabled && self.is_over(&act);
        let down = over && self.ui.pressed.borrow().as_ref() == Some(&act);
        let pick = |normal, hover, press| match (over, down) {
            (_, true) => press,
            (true, _) => hover,
            _ => normal,
        };
        let (fill, border, ink) = match look {
            _ if !enabled => (color::CARD, Some(color::LINE), color::OFF),
            Look::Primary => (pick(color::ACCENT, color::ACCENT_HOVER, color::ACCENT_PRESS), None, color::WHITE),
            Look::Plain => (pick(color::BUTTON, color::HOVER, color::PRESS), Some(pick(color::LINE, color::EDGE, color::EDGE)), color::TEXT),
            Look::Ghost(true) => (color::BUTTON, None, color::TEXT),
            Look::Ghost(false) => (pick(color::SIDEBAR, color::CARD, color::BUTTON), None, pick(color::DIM, color::TEXT, color::TEXT)),
        };
        self.block(r, 9.0, fill, border);
        self.focus(r, 9.0, fill, &act);
        match (look, icon) {
            (Look::Ghost(on), Some(glyph)) => {
                let (size, gap) = (self.d(20.0), self.d(12.0));
                self.icon(Rect { l: r.l + gap, r: r.l + gap + size, ..r }, glyph, 16, if on { color::ACCENT_HOVER } else { ink });
                self.text(Rect { l: r.l + gap * 2 + size, ..r }, text, Style::Nav, ink, Align::Left);
            }
            (_, Some(glyph)) => {
                let (w, n) = (self.fonts.measure(text, Style::Body, None).0, self.d(24.0));
                let l = r.l + (r.w() - w - n) / 2;
                self.icon(Rect { l, r: l + self.d(16.0), ..r }, glyph, 14, ink);
                self.text(Rect { l: l + n, ..r }, text, Style::Body, ink, Align::Left);
            }
            (_, None) => self.text(r, text, Style::Body, ink, Align::Center),
        }
        if enabled {
            self.zone(r, act);
        }
    }

    /// Кнопка, прижатая к правому краю. Возвращает её левый край.
    fn button_right(&mut self, right: i32, y: i32, text: &str, look: Look, enabled: bool, act: Act) -> i32 {
        let w = self.button_width(text, false).max(self.d(96.0));
        self.button(Rect::new(right - w, y, w, self.d(34.0)), text, None, look, enabled, act);
        right - w
    }

    /// Строка с переключателем. Возвращает её низ.
    fn switch(&mut self, x: i32, y: i32, w: i32, text: &str, sub: &str, on: bool, act: Act) -> i32 {
        let (tw, th, pad) = (self.d(40.0), self.d(22.0), self.d(8.0));
        let room = w - tw - self.d(16.0);
        let mut bottom = self.para(x, y + pad, room, text, Style::Body, color::TEXT);
        if !sub.is_empty() {
            bottom = self.para(x, bottom + self.d(2.0), room, sub, Style::Small, color::DIM);
        }
        bottom = bottom.max(y + pad + self.d(18.0)) + pad;
        let r = Rect::new(x + w - tw, (y + bottom - th) / 2, tw, th);
        let fill = match (on, self.is_over(&act)) {
            (true, false) => color::ACCENT,
            (true, true) => color::ACCENT_HOVER,
            (false, false) => color::PRESS,
            (false, true) => color::EDGE,
        };
        let edge = self.d(3.0);
        if self.is_focused(&act) {
            self.block(r.inset(-edge), 14.0, color::TEXT, None);
            self.block(r.inset(self.d(1.0) - edge), 13.0, color::CARD, None);
        }
        self.block(r, 11.0, fill, None);
        let knob = self.d(16.0);
        self.dot(if on { r.r - edge - knob } else { r.l + edge }, r.t + th / 2, 16.0, color::WHITE);
        self.zone(Rect::new(x, y, w, bottom - y), act);
        bottom
    }

    /// Поле выбора из списка.
    fn choice(&mut self, x: i32, y: i32, w: i32, text: &str, act: Act) -> i32 {
        let r = Rect::new(x, y, w, self.d(38.0));
        self.block(r, 9.0, color::INPUT, Some(if self.is_over(&act) { color::EDGE } else { color::LINE }));
        self.focus(r, 9.0, color::INPUT, &act);
        let arrow = self.d(34.0);
        self.text(Rect { l: r.l + self.d(12.0), r: r.r - arrow, ..r }, text, Style::Body, color::TEXT, Align::Left);
        self.icon(Rect { l: r.r - arrow, ..r }, "\u{E70D}", 11, color::DIM);
        self.zone(r, act);
        r.b
    }

    fn slider(&mut self, x: i32, y: i32, w: i32, which: Slider) -> i32 {
        let act = Act::Slide(which);
        let (value, (min, max)) = (self.ui.slider_value(which), which.range());
        self.label(x, y, which.name(), Style::Small, color::DIM);
        self.text(Rect::new(x, y, w, self.d(16.0)), which.show(value), Style::Small, color::TEXT, Align::Right);
        let r = Rect::new(x, y + self.d(18.0), w, self.d(26.0));
        let (middle, knob, thick) = ((r.t + r.b) / 2, self.d(16.0), self.d(4.0));
        let at = (w - knob) * (value - min) / (max - min);
        self.block(Rect::new(x, middle - thick / 2, w, thick), 2.0, color::PRESS, None);
        self.block(Rect::new(x, middle - thick / 2, at + knob / 2, thick), 2.0, color::ACCENT, None);
        if self.is_focused(&act) {
            self.dot(x + at - self.d(3.0), middle, 22.0, color::TEXT);
        }
        self.dot(x + at, middle, 16.0, color::ACCENT_HOVER);
        self.zone(r, act);
        r.b
    }

    fn scrollbar(&mut self, area: Rect) {
        let (view, all) = (area.h(), self.s.height);
        if all <= view {
            return;
        }
        let long = self.ui.thumb(view, all, self.scale);
        let y = area.t + (view - long) * self.ui.scroll.get().min(all - view) / (all - view);
        let r = Rect::new(area.r - self.d(10.0), y, self.d(6.0), long);
        let active = self.is_over(&Act::Thumb) || self.ui.pressed.borrow().as_ref() == Some(&Act::Thumb);
        self.block(r, 3.0, if active { color::OFF } else { color::PRESS }, None);
        self.zone(Rect { l: r.l - self.d(4.0), r: area.r, ..r }, Act::Thumb);
    }

    // ───────── боковая панель ─────────

    fn sidebar(&mut self, w: i32, h: i32) {
        let line = self.d(1.0).max(1);
        self.block(Rect::new(0, 0, w, h), 0.0, color::SIDEBAR, None);
        self.block(Rect::new(w - line, 0, line, h), 0.0, color::LINE, None);
        let tight = h < self.d(690.0); // в невысоком окне прячем украшения и сжимаем пункты
        let (x, inner) = (self.d(18.0), w - self.d(36.0));
        let mut y = self.d(if tight { 12.0 } else { 20.0 });
        if !tight {
            let n = self.label(x + self.d(4.0), y, "Omni", Style::Logo, color::TEXT);
            self.label(x + self.d(4.0) + n, y, "Tether", Style::Logo, color::ACCENT_HOVER);
            self.label(x + self.d(5.0), y + self.d(32.0), "телефон ⇄ компьютер", Style::Small, color::DIM);
            y += self.d(66.0);
        }
        y = self.status(x, y, inner) + self.d(if tight { 8.0 } else { 14.0 });

        let step = self.d(if tight { 31.0 } else { 38.0 });
        let gap = self.d(2.0);
        let busy = self.ui.activity();
        let pages = [
            (Page::Home, "", "\u{E80F}", "Главная"),
            (Page::Sound, "sound", "\u{E767}", "Звук"),
            (Page::Cam, "cam", "\u{E714}", "Камера"),
            (Page::Input, "input", "\u{E962}", "Мышь и клавиатура"),
            (Page::Settings, "", "\u{E713}", "Настройки"),
            (Page::Log, "", "\u{E9D9}", "Журнал"),
        ];
        for (page, module, glyph, name) in pages {
            if !self.ui.server.settings.is_enabled(module) {
                continue;
            }
            if page == Page::Settings && !tight {
                y += self.d(10.0);
            }
            let r = Rect::new(x, y, inner, step - gap);
            self.button(r, name, Some(glyph), Look::Ghost(self.ui.page.get() == page), true, Act::Go(page));
            if FUNCS.iter().any(|f| f.1 == module && busy.iter().any(|a| a.on && a.func == f.0)) {
                self.dot(r.r - self.d(19.0), r.t + r.h() / 2, 7.0, color::GREEN);
            }
            y += step;
        }

        let mut y = h - step * 3 - self.d(if tight { 10.0 } else { 42.0 });
        if !tight {
            self.label(x + self.d(12.0), y - self.d(22.0), "БЫСТРЫЕ ДЕЙСТВИЯ", Style::Small, color::DIM);
        }
        for (glyph, name, page) in [("\u{ED14}", "QR-код для телефона", Page::Qr), ("\u{E88E}", "Подключить по USB", Page::Usb)] {
            self.button(Rect::new(x, y, inner, step - gap), name, Some(glyph), Look::Ghost(self.ui.page.get() == page), true, Act::Go(page));
            y += step;
        }
        self.button(Rect::new(x, y, inner, step - gap), "Брандмауэр", Some("\u{EA18}"), Look::Ghost(false), true, Act::Firewall);
        if !tight {
            let version = format!("v{}", update::show(update::current()));
            self.label(x + self.d(12.0), y + step + self.d(6.0), &version, Style::Small, color::DIM);
        }
    }

    fn status(&mut self, x: i32, y: i32, w: i32) -> i32 {
        let running = self.ui.server.is_running();
        let card = self.open(x, y, w);
        let (l, inner) = (x + self.d(14.0), w - self.d(28.0));
        let mut y = y + self.d(14.0);
        let (glow, ink) = if running { (0x1F4734, color::GREEN) } else { (0x4D2325, color::ACCENT) };
        let middle = y + self.d(9.0);
        self.dot(l, middle, 12.0, glow);
        self.dot(l + (self.d(12.0) - self.d(6.0)) / 2, middle, 6.0, ink);
        self.label(l + self.d(21.0), y, if running { "Сервер работает" } else { "Сервер остановлен" }, Style::Name, color::TEXT);
        y += self.d(26.0);
        if running {
            let port = self.ui.server.settings.port();
            for ip in self.ui.net.borrow().addresses.iter().take(2) {
                self.label(l, y, &format!("{ip}:{port}"), Style::Mono, color::DIM);
                y += self.d(17.0);
            }
            let on = self.ui.activity().iter().filter(|a| a.on).count();
            let count = format!("Телефонов: {} · включено: {on}", self.ui.phones().len());
            self.label(l, y + self.d(2.0), &count, Style::Small, color::DIM);
            y += self.d(19.0);
        } else {
            y = self.para(l, y, inner, "Телефоны не смогут подключиться", Style::Small, color::DIM);
        }
        let r = Rect::new(l, y + self.d(10.0), inner, self.d(36.0));
        if running {
            self.button(r, "Остановить", Some("\u{E71A}"), Look::Plain, true, Act::StartStop);
        } else {
            self.button(r, "Запустить", Some("\u{E768}"), Look::Primary, true, Act::StartStop);
        }
        self.close(card, r.b + self.d(14.0))
    }

    // ───────── общее для страниц ─────────

    fn title(&mut self, x: i32, y: i32, w: i32, text: &str, sub: &str) -> i32 {
        self.label(x, y, text, Style::Title, color::TEXT);
        let y = y + self.d(40.0);
        if sub.is_empty() { y + self.d(10.0) } else { self.para(x, y, w, sub, Style::Body, color::DIM) + self.d(20.0) }
    }

    /// Карточка «значок, заголовок, пояснение». Возвращает место для следующей.
    fn note(&mut self, x: i32, y: i32, w: i32, glyph: &str, bright: bool, title: &str, text: &str) -> i32 {
        let card = self.open(x, y, w);
        let pad = self.d(20.0);
        let n = self.tile(x + pad, y + pad, glyph, bright);
        let l = x + pad + n + self.d(14.0);
        self.label(l, y + pad, title, Style::Heading, color::TEXT);
        let bottom = self.para(l, y + pad + self.d(24.0), x + w - pad - l, text, Style::Small, color::DIM);
        self.close(card, bottom.max(y + pad + n) + pad) + self.d(16.0)
    }

    fn waiting(&mut self, x: i32, y: i32, w: i32, what: &str) -> i32 {
        let text = format!("{what} Самый быстрый способ подключиться — «QR-код для телефона» в левой панели.");
        self.note(x, y, w, "\u{E8EA}", false, "Ждём телефон", &text)
    }

    /// Значок с заголовком внутри карточки.
    fn head(&mut self, x: i32, y: i32, glyph: &str, title: &str, sub: &str) -> i32 {
        let n = self.tile(x, y, glyph, true);
        self.label(x + n + self.d(12.0), y + self.d(2.0), title, Style::Heading, color::TEXT);
        self.label(x + n + self.d(12.0), y + self.d(23.0), sub, Style::Small, color::DIM);
        y + n + self.d(16.0)
    }

    fn table(&mut self, x: i32, y: i32, w: i32, glyph: &str, title: &str, sub: &str, rows: &[(&str, &str)]) -> i32 {
        let card = self.open(x, y, w);
        let (pad, columns) = (self.d(20.0), if w > self.d(560.0) { 2 } else { 1 });
        let top = self.head(x + pad, y + pad, glyph, title, sub);
        let (cw, step) = ((w - pad * 2) / columns, self.d(44.0));
        for (i, (name, what)) in (0..).zip(rows) {
            let r = Rect::new(x + pad + i % columns * cw, top + i / columns * step, cw - self.d(10.0), self.d(19.0));
            self.text(r, *name, Style::Name, color::TEXT, Align::Left);
            self.text(Rect { t: r.b, b: r.b + self.d(18.0), ..r }, *what, Style::Small, color::DIM, Align::Left);
        }
        let lines = (rows.len() as i32 + columns - 1) / columns;
        self.close(card, top + lines * step + self.d(12.0))
    }

    // ───────── страницы ─────────

    fn home(&mut self, x: i32, y: i32, w: i32) -> i32 {
        let phones = self.ui.phones();
        let sub = if phones.is_empty() {
            "Телефоны пока не подключены"
        } else {
            "Функции включаются и на телефоне, и здесь — в любых сочетаниях."
        };
        let mut y = self.title(x, y, w, "Главная", sub);
        let busy = self.ui.activity();
        for p in &phones {
            y = self.phone(x, y, w, p, &busy) + self.d(16.0);
        }
        if phones.is_empty() {
            y = self.waiting(x, y, w, "Откройте OmniTether на телефоне в той же сети Wi-Fi — компьютер появится в списке сам.");
        }
        if self.ui.server.settings.is_enabled("cam") {
            let text = "Включите «Камера» здесь или на телефоне. Снимать она начнёт, когда Zoom, Discord, OBS или браузер откроют камеру «CamTether», \
                        и остановится, когда её закроют. Остальные функции работают, пока включены.";
            y = self.note(x, y, w, "\u{E945}", true, "Камеру включите один раз", text);
        }
        y - self.d(16.0)
    }

    /// Карточка телефона: строка на каждую функцию.
    fn phone(&mut self, x: i32, y: i32, w: i32, s: &Arc<Session>, busy: &[Activity]) -> i32 {
        let card = self.open(x, y, w);
        let (l, inner) = (x + self.d(20.0), w - self.d(40.0));
        let mut y = y + self.d(16.0);
        let p = s.phone();
        let n = self.tile(l, y, "\u{E8EA}", false);
        let tx = l + n + self.d(14.0);
        self.text(Rect { l: tx, t: y, r: l + inner, b: y + self.d(22.0) }, s.device(), Style::Heading, color::TEXT, Align::Left);
        let mut address = s.remote.ip().to_string();
        if let Some(ms) = p.rtt_ms {
            address += &format!("  ·  {ms} мс");
        }
        if let Some(b) = p.battery {
            address += &format!("  ·  заряд {b}%");
        }
        self.label(tx, y + self.d(24.0), &address, Style::Mono, color::DIM);
        y += n + self.d(10.0);
        let hint = if !p.allow_remote {
            "На телефоне запрещено включать функции с компьютера (Настройки → «Компьютер может включать функции»)."
        } else if !p.foreground {
            "Чтобы включить что-то отсюда, откройте OmniTether на телефоне: в фоне Android не даёт включать камеру и микрофон."
        } else {
            ""
        };
        if !hint.is_empty() {
            y = self.para(l, y, inner, hint, Style::Small, color::DIM) + self.d(10.0);
        }

        for (func, module, name, sub, glyph) in FUNCS {
            if !self.ui.server.settings.is_enabled(module) {
                continue;
            }
            let line = self.d(1.0).max(1);
            self.block(Rect::new(l, y, inner, line), 0.0, color::LINE, None);
            let row = Rect::new(l, y, inner, self.d(55.0));
            let link = busy.iter().find(|a| a.device_id == s.device_id() && a.func == func);
            let works = link.is_some_and(|a| a.on);
            let on = works || p.is_on(func);
            let stuck = self.ui.is_stuck(s.device_id(), func, on && link.is_none());
            let state = match (s.ask_text(func), link) {
                (Some(t), _) => t,
                (None, Some(a)) => &a.state,
                (None, None) if stuck => "не подключилась — посмотрите на экран телефона",
                (None, None) if on => "подключается…",
                (None, None) if p.is_hidden(func) => "скрыта в настройках телефона",
                _ => "выключено",
            };
            self.icon(Rect { r: row.l + self.d(20.0), ..row }, glyph, 17, if on { color::ACCENT_HOVER } else { color::DIM });
            self.label(row.l + self.d(34.0), row.t + self.d(9.0), name, Style::Name, color::TEXT);
            self.label(row.l + self.d(34.0), row.t + self.d(28.0), sub, Style::Small, color::DIM);
            let bw = self.d(104.0);
            let button = Rect::new(row.r - bw, row.t + self.d(12.0), bw, self.d(32.0));
            let area = Rect { l: row.l + self.d(224.0), r: button.l - self.d(12.0), ..row };
            let th = self.fonts.measure(state, Style::Small, Some(area.w().max(1))).1.min(area.h());
            let ink = if works { color::GREEN } else { color::DIM };
            self.text(Rect::new(area.l, area.t + (area.h() - th) / 2, area.w(), th), state, Style::Small, ink, Align::Wrap);
            if on || !p.is_hidden(func) {
                let act = Act::Func { id: s.device_id().into(), func };
                let (text, look) = if on { ("Выключить", Look::Plain) } else { ("Включить", Look::Primary) };
                self.button(button, text, None, look, on || (p.allow_remote && p.foreground), act);
            }
            y = row.b;
        }
        self.close(card, y + self.d(8.0))
    }

    fn meter(&mut self, x: i32, y: i32, w: i32, level: f32) -> i32 {
        let db = 20.0 * level.max(1e-6).log10();
        self.label(x, y, "Громкость", Style::Small, color::DIM);
        let text = if db > -60.0 { format!("{db:.0} дБ") } else { "—".into() };
        self.text(Rect::new(x, y, w, self.d(16.0)), text, Style::Small, color::DIM, Align::Right);
        let r = Rect::new(x, y + self.d(22.0), w, self.d(8.0));
        self.block(r, 4.0, color::INPUT, None);
        let part = (db / 60.0 + 1.0).clamp(0.0, 1.0);
        if part > 0.0 {
            let ink = match db {
                d if d > -3.0 => color::ACCENT,
                d if d > -12.0 => color::YELLOW,
                _ => color::GREEN,
            };
            self.block(Rect { r: r.l + ((w as f32 * part) as i32).max(r.h()), ..r }, 4.0, ink, None);
        }
        r.b
    }

    fn sound(&mut self, x: i32, y: i32, w: i32) -> i32 {
        let ui = self.ui;
        let on = ui.sound.activity().iter().filter(|a| a.on).count();
        let sub = if on == 0 { "Динамик и микрофон сейчас выключены".into() } else { format!("Включено: {on}") };
        let mut y = self.title(x, y, w, "Звук", &sub);
        if ui.phones().is_empty() {
            y = self.waiting(x, y, w, "Откройте OmniTether на телефоне и включите «Динамик» или «Микрофон».");
        }
        let s = ui.sound_settings.get();
        let devices = ui.devices.borrow();
        let name = |id: &Option<String>| devices.iter().find(|d| Some(&d.id) == id.as_ref()).map(|d| d.name.as_str());
        let cable = devices.iter().find(|d| d.is_cable).map(|d| d.name.as_str());
        let [spk, mic] = ui.peaks.get();

        let two = w >= self.d(620.0);
        let (gap, pad) = (self.d(18.0), self.d(20.0));
        let cw = if two { (w - gap) / 2 } else { w };
        let inner = cw - pad * 2;

        let left = self.open(x, y, cw);
        let l = x + pad;
        let mut a = self.head(l, y + pad, "\u{E767}", "Динамик", "Звук ПК → телефон");
        self.label(l, a, "Источник звука", Style::Small, color::DIM);
        let source = name(&s.loopback_device_id).unwrap_or("Устройство по умолчанию");
        a = self.choice(l, a + self.d(20.0), inner, source, Act::PickSource) + self.d(8.0);
        if s.loopback_device_id.is_some() {
            let text = "На время трансляции делать его выводом Windows по умолчанию";
            a = self.switch(l, a, inner, text, "", s.switch_default_while_streaming, Act::Switch(Switch::Default));
        }
        a = self.switch(l, a, inner, "Приглушать звук на ПК во время трансляции", "", s.mute_pc_while_streaming, Act::Switch(Switch::Mute));
        a = self.meter(l, a + self.d(10.0), inner, spk) + pad;

        let (x2, y2) = if two { (x + cw + gap, y) } else { (x, self.close(left, a) + gap) };
        let right = self.open(x2, y2, cw);
        let l = x2 + pad;
        let mut b = self.head(l, y2 + pad, "\u{E720}", "Микрофон", "Телефон → микрофон ПК");
        self.label(l, b, "Вывод микрофона", Style::Small, color::DIM);
        let auto = format!("Автоматически — {}", cable.unwrap_or("устройство по умолчанию"));
        b = self.choice(l, b + self.d(20.0), inner, name(&s.mic_output_device_id).unwrap_or(&auto), Act::PickMic) + self.d(12.0);
        if cable.is_none() {
            let text = "VB-Cable не установлен. Без него Discord, OBS и Zoom не увидят микрофон телефона — звук пока идёт на устройство по умолчанию.";
            b = self.para(l, b, inner, text, Style::Small, color::YELLOW) + self.d(8.0);
            let bw = self.button_width("Скачать VB-Cable", false);
            self.button(Rect::new(l, b, bw, self.d(34.0)), "Скачать VB-Cable", None, Look::Plain, true, Act::Cable);
            b += self.d(48.0);
        }
        b = self.slider(l, b, inner, Slider::Buffer) + self.d(6.0);
        b = self.slider(l, b, inner, Slider::Gain) + self.d(10.0);
        b = self.meter(l, b, inner, mic) + pad;
        if two {
            b = self.close(left, a.max(b));
        }
        self.close(right, b)
    }

    fn cam(&mut self, x: i32, y: i32, w: i32) -> i32 {
        let ui = self.ui;
        let Some(cam) = &ui.cam else {
            let y = self.title(x, y, w, "Камера", "");
            return self.note(x, y, w, "\u{E7BA}", true, "Камера на этом компьютере не работает", &ui.cam_problem);
        };
        let shots = cam.shots();
        let active = shots.iter().find(|s| s.active);
        let sub = match active {
            Some(a) => format!("Камера «CamTether» показывает {}", a.device),
            None if shots.is_empty() => "Камера сейчас выключена".into(),
            None => format!("Подключено телефонов: {}", shots.len()),
        };
        let mut y = self.title(x, y, w, "Камера", &sub);
        if !ui.cam_installed.get() && !ui.cam_busy.get() {
            let text = "Без неё Zoom, Discord и другие программы не увидят камеру телефона. Установить её можно в настройках, права администратора не нужны.";
            y = self.note(x, y, w, "\u{E7BA}", true, "Виртуальная камера не установлена", text);
        }

        let card = self.open(x, y, w);
        let area = Rect { b: y + self.d(360.0), ..Rect::new(x, y, w, 0).inset(self.d(1.0).max(1)) };
        self.block(area, 13.0, color::SCREEN, None);
        self.block(Rect { t: area.b - self.d(14.0), ..area }, 0.0, color::SCREEN, None);
        self.s.preview = Some(area);
        match cam.preview().filter(|_| active.is_some_and(|a| a.live)) {
            Some(p) => {
                let (pw, ph) = (p.width as i32, p.height as i32);
                self.put(Item::Picture { r: Rect::new(area.l + (area.w() - pw) / 2, area.t + (area.h() - ph) / 2, pw, ph), picture: p });
                let m = self.d(14.0);
                self.badge(area.l + m, area.t + m, "В ЭФИРЕ", color::ACCENT, false);
                if let Some(a) = active {
                    let text = format!("{}×{}  {:.0} к/с  {:.1} Мбит/с", a.size.0, a.size.1, a.fps, a.mbit);
                    self.badge(area.r - m, area.t + m, &text, color::BG, true);
                }
            }
            None => {
                let text = match active.or(shots.first()) {
                    None => "Здесь будет видео с телефона".into(),
                    Some(Shot { on: true, standby: true, .. }) => "Включаем камеру телефона…".into(),
                    Some(Shot { on: true, .. }) => "Ждём первый кадр…".into(),
                    Some(Shot { error: Some(e), device, .. }) => format!("{device}: {e}"),
                    Some(s) => format!("{}: камера на паузе (приложение свёрнуто или экран погас)", s.device),
                };
                let half = area.t + area.h() / 2;
                self.icon(Rect { t: half - self.d(56.0), b: half, ..area }, "\u{E714}", 40, color::EDGE);
                self.text(Rect { t: half + self.d(6.0), b: half + self.d(28.0), ..area }, text, Style::Small, color::DIM, Align::Center);
            }
        }
        y = area.b + self.d(14.0);
        let s = cam.settings.get();
        let can = active.filter(|a| a.on);
        let turn = if s.rotation == 0 { "Повернуть".into() } else { format!("Повернуть ({}°)", s.rotation) };
        let torch = if can.is_some_and(|a| a.torch) { "Фонарик: вкл" } else { "Фонарик" };
        let tools = [
            (turn.as_str(), "\u{E7AD}", true, Act::Rotate),
            (if s.mirror { "Зеркало: вкл" } else { "Зеркало" }, "\u{E8AB}", true, Act::Mirror),
            ("Сменить камеру", "\u{E89E}", can.is_some_and(|a| a.has_front), Act::OtherCamera),
            (torch, "\u{E754}", can.is_some_and(|a| a.has_torch && !a.front), Act::Torch),
        ];
        let (h, first) = (self.d(34.0), x + self.d(16.0));
        let mut l = first;
        for (text, glyph, enabled, act) in tools {
            let bw = self.button_width(text, true);
            if l > first && l + bw > x + w - self.d(16.0) {
                (l, y) = (first, y + h + self.d(8.0));
            }
            self.button(Rect::new(l, y, bw, h), text, Some(glyph), Look::Plain, enabled, act);
            l += bw + self.d(8.0);
        }
        y = self.close(card, y + h + self.d(14.0)) + self.d(16.0);

        if shots.len() > 1 {
            let card = self.open(x, y, w);
            let (l, r) = (x + self.d(20.0), x + w - self.d(20.0));
            y += self.d(10.0);
            for s in &shots {
                self.label(l, y + self.d(8.0), &s.device, Style::Name, color::TEXT);
                let (state, ink) = match (s.active, s.on) {
                    (true, _) => ("показывает камера", color::GREEN),
                    (_, true) => ("готов снимать", color::DIM),
                    _ => ("на паузе", color::DIM),
                };
                self.label(l, y + self.d(27.0), state, Style::Small, ink);
                if !s.active && s.on {
                    self.button_right(r, y + self.d(9.0), "Сделать камерой", Look::Primary, true, Act::UseCam(s.device_id.clone()));
                }
                y += self.d(52.0);
            }
            y = self.close(card, y + self.d(10.0)) + self.d(16.0);
        }
        if ui.phones().is_empty() {
            y = self.waiting(x, y, w, "Откройте OmniTether на телефоне и включите «Камера» в полоске функций.");
        }
        let rows = [
            ("Zoom", "Настройки → Видео → Камера"),
            ("Discord", "Настройки → Голос и видео → Камера"),
            ("OBS Studio", "Источники → + → Устройство захвата видео"),
            ("Браузер (Meet, Телемост)", "Значок камеры в адресной строке"),
            ("Telegram", "Настройки → Продвинутые → Звонки"),
            ("Программа уже открыта?", "Перезапустите её, чтобы она увидела новую камеру"),
        ];
        self.table(x, y, w, "\u{E8B8}", "Как включить в программах", "В списке камер выберите «CamTether»", &rows)
    }

    /// Плашка поверх видео; `right` — `x` это правый край.
    fn badge(&mut self, x: i32, y: i32, text: &str, fill: Color, right: bool) {
        let w = self.fonts.measure(text, Style::Small, None).0 + self.d(16.0);
        let r = Rect::new(if right { x - w } else { x }, y, w, self.d(22.0));
        self.block(r, 6.0, fill, None);
        self.text(r, text, Style::Small, color::WHITE, Align::Center);
    }

    fn input(&mut self, x: i32, y: i32, w: i32) -> i32 {
        let busy = self.ui.input.activity();
        let sub = if busy.is_empty() {
            "Мышь и клавиатура сейчас выключены".into()
        } else {
            format!("Подключено телефонов: {}", busy.len())
        };
        let mut y = self.title(x, y, w, "Мышь и клавиатура", &sub);
        let phones = self.ui.phones();
        for a in &busy {
            let Some(s) = phones.iter().find(|p| p.device_id() == a.device_id) else { continue };
            let card = self.open(x, y, w);
            let (l, t, r) = (x + self.d(20.0), y + self.d(16.0), x + w - self.d(20.0));
            let n = self.tile(l, t, "\u{E962}", true);
            self.label(l + n + self.d(14.0), t + self.d(1.0), s.device(), Style::Heading, color::TEXT);
            self.label(l + n + self.d(14.0), t + self.d(23.0), &a.state, Style::Small, color::GREEN);
            self.button_right(r, t + self.d(4.0), "Выключить", Look::Plain, true, Act::Func { id: a.device_id.clone(), func: "input" });
            y = self.close(card, t + n + self.d(16.0)) + self.d(16.0);
        }
        if phones.is_empty() {
            y = self.waiting(x, y, w, "Откройте OmniTether на телефоне и включите «Мышь и клавиатура».");
        }
        let rows = [
            ("Один палец", "двигать курсор, касание — клик"),
            ("Касание двумя пальцами", "правый клик"),
            ("Два пальца", "прокрутка, с инерцией"),
            ("Касание тремя пальцами", "средний клик"),
            ("Удержать и вести", "перетаскивание, выделение"),
            ("Три пальца влево или вправо", "переключение окон (Alt+Tab)"),
            ("Три пальца вверх или вниз", "все окна или рабочий стол"),
            ("Кнопки громкости телефона", "громкость компьютера"),
        ];
        self.table(x, y, w, "\u{EFA5}", "Жесты", "Экран телефона работает как тачпад ноутбука", &rows)
    }

    /// Карточка настроек с заголовком: она сама, левый край, верх и ширина содержимого.
    fn section(&mut self, x: i32, y: i32, w: i32, title: &str, sub: &str) -> (usize, i32, i32, i32) {
        let card = self.open(x, y, w);
        let pad = self.d(20.0);
        self.label(x + pad, y + pad, title, Style::Heading, color::TEXT);
        let mut top = y + pad + self.d(26.0);
        if !sub.is_empty() {
            top = self.para(x + pad, top, w - pad * 2, sub, Style::Small, color::DIM) + self.d(6.0);
        }
        (card, x + pad, top, w - pad * 2)
    }

    /// Название и пояснение слева от кнопки.
    fn field(&mut self, x: i32, y: i32, w: i32, name: &str, sub: &str) -> i32 {
        self.label(x, y + self.d(8.0), name, Style::Body, color::TEXT);
        self.para(x, y + self.d(27.0), w, sub, Style::Small, color::DIM) + self.d(8.0)
    }

    fn settings(&mut self, x: i32, y: i32, w: i32) -> i32 {
        let ui = self.ui;
        let (s, gap, pad) = (&ui.server.settings, self.d(16.0), self.d(14.0));
        let o = s.options();
        let mut y = self.title(x, y, w, "Настройки", "");

        let sub = "Выключенная функция пропадает из меню, подключиться к ней нельзя. Оставьте только то, чем пользуетесь.";
        let (card, l, mut t, inner) = self.section(x, y, w, "Функции", sub);
        for (module, name) in [("sound", "Звук — динамик и микрофон"), ("cam", "Камера"), ("input", "Мышь и клавиатура")]
        {
            t = self.switch(l, t, inner, name, "", s.is_enabled(module), Act::Module(module));
        }
        y = self.close(card, t + pad) + gap;

        let (card, l, mut t, inner) = self.section(x, y, w, "Общие", "");
        t = self.switch(l, t, inner, "Запускать вместе с Windows (свёрнуто в трей)", "", o.start_with_windows, Act::Switch(Switch::Autostart));
        t = self.switch(l, t, inner, "Сворачивать и закрывать в трей", "", o.minimize_to_tray, Act::Switch(Switch::Tray));
        let update = ui.update.borrow();
        let left = self.button_right(l + inner, t + self.d(8.0), "Проверить", Look::Plain, *update != CHECKING, Act::Update);
        t = self.field(l, t, left - l - pad, "Обновления", &update);
        y = self.close(card, t + pad) + gap;

        let sub = "Один порт и одно сопряжение на все функции. Звук, видео и нажатия зашифрованы.";
        let (card, l, mut t, inner) = self.section(x, y, w, "Подключение", sub);
        t = self.switch(l, t, inner, "Спрашивать разрешение для новых телефонов", "", o.require_approval, Act::Switch(Switch::Approval));
        let text = "Сам подключать телефон по кабелю (нужна отладка по USB)";
        t = self.switch(l, t, inner, text, "", o.auto_adb, Act::Switch(Switch::AutoAdb));
        let left = self.button_right(l + inner, t + self.d(8.0), "Применить", Look::Plain, true, Act::Port);
        let edit = Rect::new(left - self.d(108.0), t + self.d(7.0), self.d(100.0), self.d(36.0));
        self.block(edit, 9.0, color::INPUT, Some(color::LINE));
        let (side, up) = (self.d(12.0), self.d(9.0));
        self.s.edit = Some((Edit::Port, Rect { l: edit.l + side, t: edit.t + up, r: edit.r - side, b: edit.b - up }));
        t = self.field(l, t, edit.l - l, "Порт", "TCP и UDP") + self.d(8.0);

        self.label(l, t, "ДОВЕРЕННЫЕ ТЕЛЕФОНЫ", Style::Small, color::DIM);
        t += self.d(24.0);
        let trusted = s.trusted();
        if trusted.is_empty() {
            self.label(l, t, "Пока ни одного.", Style::Small, color::DIM);
            t += self.d(20.0);
        }
        for (id, name, seen) in trusted {
            let left = self.button_right(l + inner, t + self.d(3.0), "Забыть", Look::Plain, true, Act::Forget(id, name.clone()));
            self.text(Rect { l, t, r: left - pad, b: t + self.d(20.0) }, name, Style::Name, color::TEXT, Align::Left);
            self.label(l, t + self.d(20.0), &format!("последнее подключение: {}", date(&seen)), Style::Small, color::DIM);
            t += self.d(46.0);
        }
        y = self.close(card, t + pad) + gap;

        if let Some(cam) = ui.cam.as_ref().filter(|_| s.is_enabled("cam")) {
            let sub = "Камера «CamTether» для Zoom, Discord, OBS, Telegram и браузеров. Ставится только для вашей учётной записи, без прав администратора.";
            let (card, l, mut t, inner) = self.section(x, y, w, "Виртуальная камера", sub);
            let (installed, busy) = (ui.cam_installed.get(), ui.cam_busy.get());
            let mut right = l + inner;
            if installed {
                right = self.button_right(right, t + self.d(4.0), "Удалить", Look::Plain, !busy, Act::RemoveCam) - self.d(8.0);
            }
            self.button_right(right, t + self.d(4.0), if installed { "Переустановить" } else { "Установить" }, Look::Plain, !busy, Act::InstallCam);
            let (state, ink) = match (busy, installed) {
                (true, _) => ("Подождите…", color::YELLOW),
                (_, true) => ("Установлена", color::GREEN),
                _ => ("Не установлена", color::YELLOW),
            };
            self.label(l, t + self.d(12.0), state, Style::Name, ink);
            t += self.d(46.0);
            let sub = "Камера телефона включается, только когда её открыла программа на ПК или открыта страница «Камера».";
            t = self.switch(l, t, inner, "Беречь батарею телефона", sub, cam.settings.get().phone_standby, Act::Switch(Switch::Standby));
            y = self.close(card, t + pad) + gap;
        }
        y - gap
    }

    fn log(&mut self, x: i32, y: i32, w: i32, h: i32) -> i32 {
        self.title(x, y, w, "Журнал", "");
        self.button_right(x + w, y + self.d(2.0), "Очистить", Look::Plain, true, Act::ClearLog);
        let r = Rect { l: x, t: y + self.d(52.0), r: x + w, b: h - self.d(32.0) };
        self.block(r, 14.0, color::CARD, Some(color::LINE));
        self.s.edit = Some((Edit::Log, r.inset(self.d(14.0))));
        r.b
    }

    fn qr(&mut self, x: i32, y: i32, w: i32) -> i32 {
        let sub = "Откройте OmniTether на телефоне и отсканируйте код: телефон подключится сразу, на ПК ничего нажимать не нужно. \
                   Код одноразовый и действует 10 минут. Не показывайте его посторонним.";
        let mut y = self.title(x, y, w, "QR-код для телефона", sub);
        let qr = self.ui.qr.borrow();
        // ключ сгорает после сопряжения и по времени
        let Some(q) = qr.as_ref().filter(|q| self.ui.server.settings.pairing_key().as_ref() == Some(&q.key)) else {
            let text = if !self.ui.server.is_running() {
                "Сервер остановлен. Нажмите «Запустить» в левой панели."
            } else if self.ui.net.borrow().addresses.is_empty() {
                "Не найдено ни одного сетевого адреса. Подключите компьютер к Wi-Fi или кабелем к роутеру."
            } else {
                "Код уже использован или устарел."
            };
            y = self.para(x, y, w, text, Style::Body, color::TEXT) + self.d(16.0);
            let r = Rect::new(x, y, self.button_width("Показать новый код", false), self.d(36.0));
            self.button(r, "Показать новый код", None, Look::Primary, true, Act::NewQr);
            return r.b;
        };
        let address = q.addresses[q.chosen].to_string();
        if q.addresses.len() > 1 {
            self.label(x, y, "Адрес компьютера в сети телефона", Style::Small, color::DIM);
            y = self.choice(x, y + self.d(20.0), self.d(300.0), &address, Act::QrAddress) + self.d(16.0);
        }
        let pad = self.d(16.0);
        let n = (self.d(268.0) / q.code.size()).max(2) * q.code.size();
        self.block(Rect::new(x, y, n + pad * 2, n + pad * 2), 14.0, color::WHITE, None);
        self.put(Item::Qr { r: Rect::new(x + pad, y + pad, n, n), code: q.code.clone() });
        y += n + pad * 2 + self.d(12.0);
        self.label(x, y, &address, Style::Mono, color::DIM);
        y + self.d(18.0)
    }

    fn usb(&mut self, x: i32, y: i32, w: i32) -> i32 {
        let mut y = self.title(x, y, w, "Подключение по кабелю", "Через USB-модем телефона. Режим разработчика не нужен.");
        let steps = [
            "Соедините телефон с компьютером кабелем.",
            "В OmniTether на телефоне откройте список компьютеров, нажмите «Включить USB-модем» и включите его в открывшихся настройках.",
            "Вернитесь в OmniTether на телефоне: компьютер найдётся сам. Если телефон новый, сверьте код.",
        ];
        for (i, text) in (1..).zip(steps) {
            self.label(x, y, &format!("{i}"), Style::Name, color::ACCENT_HOVER);
            y = self.para(x + self.d(22.0), y, w - self.d(22.0), text, Style::Body, color::TEXT) + self.d(12.0);
        }
        let tether = self.ui.net.borrow().tether;
        let text = match tether {
            Some(ip) => format!("Найдена сеть USB-модема, адрес компьютера в ней — {ip}. Если это ваш телефон, откройте на нём OmniTether."),
            None => "Ждём USB-модем телефона…".into(),
        };
        let card = self.open(x, y + self.d(4.0), w);
        let top = y + self.d(18.0);
        self.dot(x + self.d(14.0), top + self.d(9.0), 9.0, if tether.is_some() { color::GREEN } else { color::DIM });
        let bottom = self.para(x + self.d(36.0), top, w - self.d(50.0), text, Style::Body, color::TEXT);
        y = self.close(card, bottom + self.d(14.0)) + self.d(12.0);
        if self.ui.firewall_closed.get() {
            self.button(Rect::new(x, y, w, self.d(36.0)), "Открыть доступ в брандмауэре", None, Look::Primary, true, Act::Firewall);
            y += self.d(48.0);
        }
        let text = "Пока модем включён, компьютер может выходить в интернет через телефон. Если телефон не в Wi-Fi, это мобильный трафик.";
        y = self.para(x, y, w, text, Style::Small, color::DIM) + self.d(20.0);
        let r = Rect::new(x, y, self.button_width("Через отладку по USB", false), self.d(34.0));
        self.button(r, "Через отладку по USB", None, Look::Plain, !self.ui.adb_busy.get(), Act::Adb);
        let l = r.r + self.d(14.0);
        let text = "Запасной способ: на телефоне включена отладка по USB, а на компьютере есть adb.";
        self.para(l, y, x + w - l, text, Style::Small, color::DIM).max(r.b)
    }
}

impl Ui {
    /// Функция давно включена на телефоне, а канала всё нет.
    fn is_stuck(&self, id: &str, func: &'static str, waiting: bool) -> bool {
        let mut all = self.waiting.borrow_mut();
        let key = (id.to_owned(), func);
        if !waiting {
            all.remove(&key);
            return false;
        }
        all.entry(key).or_insert_with(Instant::now).elapsed() > Duration::from_secs(8)
    }

    /// Высота ползунка прокрутки.
    pub fn thumb(&self, view: i32, all: i32, scale: f32) -> i32 {
        (view * view / all.max(1)).max((40.0 * scale) as i32).min(view)
    }
}

/// «2026-12-22T10:05:00» → «22 декабря, 10:05».
fn date(iso: &str) -> String {
    const MONTHS: [&str; 12] = ["января", "февраля", "марта", "апреля", "мая", "июня", "июля", "августа", "сентября", "октября", "ноября", "декабря"];
    let month = iso.get(5..7).and_then(|m| MONTHS.get(m.parse::<usize>().ok()?.checked_sub(1)?));
    match (iso.get(8..10), month, iso.get(11..16)) {
        (Some(d), Some(m), Some(t)) => format!("{} {m}, {t}", d.trim_start_matches('0')),
        _ => "неизвестно".into(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn dates() {
        assert_eq!(date("2026-12-02T10:05:59"), "2 декабря, 10:05");
        assert_eq!(date("2026-01-31T23:00:00.123+03:00"), "31 января, 23:00");
        assert!(["", "2026-13-01T00:00:00", "вчера"].iter().all(|d| date(d) == "неизвестно"));
    }
}
