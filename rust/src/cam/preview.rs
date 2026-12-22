//! Уменьшенный прямой кадр для окна программы.

use super::{Frame, View};

/// Точки 0x00RRGGBB строками сверху вниз.
#[derive(Debug, PartialEq)]
pub struct Picture {
    pub width: usize,
    pub height: usize,
    pub pixels: Vec<u32>,
}

impl Picture {
    /// Вписать кадр в `room`, повернув и отразив его так же, как это делает фильтр камеры.
    pub fn draw(f: &Frame, view: View, room: (usize, usize)) -> Self {
        let turned = view.rotation % 180 != 0;
        let (uw, uh) = if turned { (f.height, f.width) } else { (f.width, f.height) };
        let scale = (room.0 as f64 / uw as f64).min(room.1 as f64 / uh as f64).min(1.0);
        let fit = |n: usize| ((n as f64 * scale) as usize).max(1);
        let (width, height) = (fit(uw), fit(uh));
        let mut pixels = Vec::with_capacity(width * height);
        for y in 0..height {
            let v = (2 * y + 1) * uh / (2 * height);
            for x in 0..width {
                let mut u = (2 * x + 1) * uw / (2 * width);
                if view.mirror {
                    u = uw - 1 - u;
                }
                let (sx, sy) = match view.rotation {
                    90 => (v, f.height - 1 - u),
                    180 => (f.width - 1 - u, f.height - 1 - v),
                    270 => (f.width - 1 - v, u),
                    _ => (u, v),
                };
                pixels.push(rgb(f, sx, sy));
            }
        }
        Self { width, height, pixels }
    }
}

/// BT.601, ограниченный диапазон — как в native/common/ctshared.h.
fn rgb(f: &Frame, x: usize, y: usize) -> u32 {
    // среднее четырёх соседей: при уменьшении вдвое кадр не рябит
    let (x2, y2) = ((x + 1).min(f.width - 1), (y + 1).min(f.height - 1));
    let luma = |x: usize, y: usize| i32::from(f.y[y * f.stride + x]);
    let sum = luma(x, y) + luma(x2, y) + luma(x, y2) + luma(x2, y2);
    let uv = y / 2 * f.stride + x / 2 * 2;
    let (c, d, e) = ((sum - 64) * 298 / 4, i32::from(f.uv[uv]) - 128, i32::from(f.uv[uv + 1]) - 128);
    let byte = |v: i32| ((v + 128) >> 8).clamp(0, 255) as u32;
    byte(c + 409 * e) << 16 | byte(c - 100 * d - 208 * e) << 8 | byte(c + 516 * d)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn turns_like_the_filter() {
        // 8×4: левая половина белая, правая чёрная; строки длиннее кадра
        let y: Vec<u8> = (0..4).flat_map(|_| [[235u8; 4], [16; 4], [99; 4]].concat()).collect();
        let f = Frame { y: &y, uv: &[128; 24], stride: 12, width: 8, height: 4 };
        let draw = |rotation, mirror, room| Picture::draw(&f, View { rotation, mirror, fps: 30 }, room);
        let corners = |p: &Picture| [p.pixels[0], p.pixels[p.width - 1], p.pixels[p.width * (p.height - 1)], *p.pixels.last().unwrap()].map(|c| c & 0xFF > 128);
        let (white, black) = (true, false);
        let p = draw(0, false, (100, 100));
        assert_eq!((p.width, p.height, corners(&p)), (8, 4, [white, black, white, black]), "маленький кадр не увеличивается");
        assert_eq!(corners(&draw(0, true, (8, 8))), [black, white, black, white]);
        // по часовой на 90°: левый край становится верхним
        let p = draw(90, false, (100, 4));
        assert_eq!((p.width, p.height, corners(&p)), (2, 4, [white, white, black, black]));
        assert_eq!(corners(&draw(180, false, (8, 8))), [black, white, black, white]);
        assert_eq!(corners(&draw(270, false, (8, 8))), [black, black, white, white]);
        assert_eq!(p.pixels[0], 0xFF_FF_FF);
    }
}
