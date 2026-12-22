// Общее для CamTetherCam.dll (виртуальная камера) и CamTetherCodec.dll (программа на ПК):
// разметка общей памяти с последним кадром и перевод NV12 в форматы камеры с поворотом и масштабом.
#pragma once
#include <windows.h>
#include <stdint.h>
#include <string.h>

// Имя без префикса Global\ — объект в пространстве сеанса пользователя: камеру открывают программы того же сеанса.
#define CT_SHM_NAME L"CamTetherFrame_v1"
#define CT_SHM_MAGIC 0x31465443u  // "CTF1"
#define CT_MAX_W 3840
#define CT_MAX_H 2160
#define CT_SHM_DATA_OFFSET 256
#define CT_SHM_SIZE (CT_SHM_DATA_OFFSET + CT_MAX_W * CT_MAX_H * 3 / 2)
// кадр старше этого — телефон отключился или поставил трансляцию на паузу: показываем заставку
#define CT_STALE_MS 1500
// Отметка «камеру сейчас кто-то смотрит»: фильтр раз в ~0,5 с пишет сюда время. Программа на ПК по ней
// будит телефон, а когда камеру никто не открыл — ставит его на паузу (батарея, нагрев).
// Писать могут процессы этого входа пользователя: подделка отметки лишь не даёт телефону уснуть.
#define CT_READERS_NAME L"CamTetherReaders_v1"
#define CT_READERS_MAGIC 0x31524443u  // "CDR1"

#pragma pack(push, 4)
struct CtShmHeader {
    uint32_t magic;
    uint32_t dataOffset;
    volatile LONG seq;              // нечётное — кадр пишется (seqlock)
    uint32_t width, height;         // NV12 без выравнивания строк: stride == width
    int32_t rot;                    // на сколько градусов по часовой повернуть кадр, чтобы он стал прямым
    int32_t mirror;                 // отразить по горизонтали (после поворота)
    uint32_t fps;
    volatile LONGLONG writeTick;    // GetTickCount64() записи; 0 — трансляции нет
    uint32_t writerPid;
    uint32_t state;                 // CT_STATE_*: что показывать на заставке, пока кадров нет
    uint32_t reserved[15];
};

enum { CT_STATE_NONE = 0, CT_STATE_STARTING = 1 };

struct CtReaders {
    uint32_t magic;
    uint32_t pad;
    volatile LONGLONG readTick;     // GetTickCount64() последнего чтения кадра каким-либо фильтром
    uint32_t reserved[12];
};
#pragma pack(pop)

enum CtFormat { CT_NV12 = 0, CT_I420 = 1, CT_YUY2 = 2, CT_RGB24 = 3, CT_RGB32 = 4 };

struct CtDst {
    uint8_t* p;
    int w, h;         // видимая область
    int stride;       // байт в строке (для YUV — строка яркости)
    int bottomUp;     // только RGB
    CtFormat fmt;
};

namespace ct {

inline int clamp255(int v) { return v < 0 ? 0 : v > 255 ? 255 : v; }

/// Перевод координат «прямого» кадра (u, v) в координаты исходного кадра (sx, sy).
inline void MapRot(int rot, int u, int v, int sw, int sh, int& sx, int& sy) {
    switch (rot) {
    case 90:  sx = v;          sy = sh - 1 - u; break;
    case 180: sx = sw - 1 - u; sy = sh - 1 - v; break;
    case 270: sx = sw - 1 - v; sy = u;          break;
    default:  sx = u;          sy = v;          break;
    }
}

/// Таблицы ближайшего соседа: для каждого столбца/строки назначения — координата в прямом кадре или -1 (поле).
struct Mapping {
    int* ux = nullptr; int* uy = nullptr;
    int capX = 0, capY = 0;
    ~Mapping() { delete[] ux; delete[] uy; }
    void Build(int uw, int uh, int dw, int dh, bool mirror) {
        if (capX < dw) { delete[] ux; ux = new int[dw]; capX = dw; }
        if (capY < dh) { delete[] uy; uy = new int[dh]; capY = dh; }
        // вписать с сохранением пропорций, по центру; размеры и отступы — чётные (для 4:2:0)
        double s = (double)dw / uw < (double)dh / uh ? (double)dw / uw : (double)dh / uh;
        int cw = (int)(uw * s + 0.5) & ~1, ch = (int)(uh * s + 0.5) & ~1;
        if (cw > dw) cw = dw & ~1;
        if (ch > dh) ch = dh & ~1;
        if (cw < 2) cw = 2;
        if (ch < 2) ch = 2;
        int ox = ((dw - cw) / 2) & ~1, oy = ((dh - ch) / 2) & ~1;
        for (int x = 0; x < dw; x++) {
            int c = x - ox;
            if (c < 0 || c >= cw) { ux[x] = -1; continue; }
            int u = (int)(((int64_t)c * uw + uw / 2) / cw);
            if (u >= uw) u = uw - 1;
            ux[x] = mirror ? uw - 1 - u : u;
        }
        for (int y = 0; y < dh; y++) {
            int c = y - oy;
            if (c < 0 || c >= ch) { uy[y] = -1; continue; }
            int v = (int)(((int64_t)c * uh + uh / 2) / ch);
            uy[y] = v >= uh ? uh - 1 : v;
        }
    }
};

inline void YuvToRgb(int Y, int U, int V, uint8_t* bgr) {
    // BT.601, ограниченный диапазон
    int c = (Y - 16) * 298, d = U - 128, e = V - 128;
    bgr[0] = (uint8_t)clamp255((c + 516 * d + 128) >> 8);
    bgr[1] = (uint8_t)clamp255((c - 100 * d - 208 * e + 128) >> 8);
    bgr[2] = (uint8_t)clamp255((c + 409 * e + 128) >> 8);
}

/// Нарисовать кадр NV12 (sw×sh, stride = sw) в буфер назначения: поворот, отражение, вписывание с полями.
inline void Render(const uint8_t* nv12, int sw, int sh, int rot, int mirror, const CtDst& d, Mapping& m) {
    rot = ((rot % 360) + 360) % 360;
    if (rot % 90) rot = 0;
    const uint8_t* Y = nv12;
    const uint8_t* UV = nv12 + (size_t)sw * sh;
    int uw = (rot % 180) ? sh : sw, uh = (rot % 180) ? sw : sh;

    // быстрый путь: тот же размер, без поворота — просто копия
    if (d.fmt == CT_NV12 && rot == 0 && !mirror && d.w == sw && d.h == sh) {
        for (int y = 0; y < sh; y++) memcpy(d.p + (size_t)y * d.stride, Y + (size_t)y * sw, sw);
        uint8_t* duv = d.p + (size_t)d.stride * d.h;
        for (int y = 0; y < sh / 2; y++) memcpy(duv + (size_t)y * d.stride, UV + (size_t)y * sw, sw);
        return;
    }

    m.Build(uw, uh, d.w, d.h, mirror != 0);
    int sx, sy;
    auto Ys = [&](int x, int y) -> int {
        if (m.ux[x] < 0 || m.uy[y] < 0) return 16;
        MapRot(rot, m.ux[x], m.uy[y], sw, sh, sx, sy);
        return Y[(size_t)sy * sw + sx];
    };
    // U, V в точке назначения (x, y); false — поле
    auto UVs = [&](int x, int y, int& u, int& v) {
        if (m.ux[x] < 0 || m.uy[y] < 0) { u = v = 128; return; }
        MapRot(rot, m.ux[x], m.uy[y], sw, sh, sx, sy);
        const uint8_t* p = UV + (size_t)(sy >> 1) * sw + (sx & ~1);
        u = p[0]; v = p[1];
    };

    switch (d.fmt) {
    case CT_NV12:
    case CT_I420: {
        for (int y = 0; y < d.h; y++) {
            uint8_t* row = d.p + (size_t)y * d.stride;
            for (int x = 0; x < d.w; x++) row[x] = (uint8_t)Ys(x, y);
        }
        uint8_t* plane = d.p + (size_t)d.stride * d.h;
        int cs = d.fmt == CT_NV12 ? d.stride : d.stride / 2;
        uint8_t* vplane = plane + (size_t)cs * (d.h / 2);
        for (int y = 0; y < d.h / 2; y++) {
            for (int x = 0; x < d.w / 2; x++) {
                int u, v;
                UVs(x * 2, y * 2, u, v);
                if (d.fmt == CT_NV12) { plane[(size_t)y * cs + x * 2] = (uint8_t)u; plane[(size_t)y * cs + x * 2 + 1] = (uint8_t)v; }
                else { plane[(size_t)y * cs + x] = (uint8_t)u; vplane[(size_t)y * cs + x] = (uint8_t)v; }
            }
        }
        break;
    }
    case CT_YUY2:
        for (int y = 0; y < d.h; y++) {
            uint8_t* row = d.p + (size_t)y * d.stride;
            for (int x = 0; x + 1 < d.w; x += 2) {
                int u, v;
                UVs(x, y, u, v);
                row[x * 2] = (uint8_t)Ys(x, y); row[x * 2 + 1] = (uint8_t)u;
                row[x * 2 + 2] = (uint8_t)Ys(x + 1, y); row[x * 2 + 3] = (uint8_t)v;
            }
        }
        break;
    case CT_RGB24:
    case CT_RGB32: {
        int bpp = d.fmt == CT_RGB24 ? 3 : 4;
        for (int y = 0; y < d.h; y++) {
            uint8_t* row = d.p + (size_t)(d.bottomUp ? d.h - 1 - y : y) * d.stride;
            for (int x = 0; x < d.w; x++) {
                int u, v;
                UVs(x, y, u, v);
                YuvToRgb(Ys(x, y), u, v, row + x * bpp);
                if (bpp == 4) row[x * 4 + 3] = 255;
            }
        }
        break;
    }
    }
}

/// BGRA (верх-вниз) → NV12, для заставки.
inline void BgraToNv12(const uint8_t* bgra, int w, int h, uint8_t* nv12) {
    uint8_t* uv = nv12 + (size_t)w * h;
    for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++) {
            const uint8_t* p = bgra + ((size_t)y * w + x) * 4;
            nv12[(size_t)y * w + x] = (uint8_t)clamp255(((66 * p[2] + 129 * p[1] + 25 * p[0] + 128) >> 8) + 16);
        }
    for (int y = 0; y < h / 2; y++)
        for (int x = 0; x < w / 2; x++) {
            int r = 0, g = 0, b = 0;
            for (int k = 0; k < 4; k++) {
                const uint8_t* p = bgra + ((size_t)(y * 2 + k / 2) * w + x * 2 + k % 2) * 4;
                b += p[0]; g += p[1]; r += p[2];
            }
            r /= 4; g /= 4; b /= 4;
            uv[(size_t)y * w + x * 2] = (uint8_t)clamp255(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128);
            uv[(size_t)y * w + x * 2 + 1] = (uint8_t)clamp255(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128);
        }
}

} // namespace ct
