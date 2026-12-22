// CamTetherCam.dll — виртуальная камера Windows (фильтр-источник DirectShow).
// Берёт последний кадр из общей памяти, которую заполняет программа CamTether, и отдаёт его
// приложениям (Zoom, Discord, OBS, Telegram, браузеры) в нужном им формате и размере.
// Нет кадра — показывает заставку «Подключите телефон».
#include <windows.h>
#include <dshow.h>
#include <dvdmedia.h>
#include <new>
#include "../common/ctshared.h"

#pragma comment(lib, "strmiids.lib")
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "oleaut32.lib")
#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "gdi32.lib")
#pragma comment(lib, "user32.lib")
#pragma comment(lib, "winmm.lib")

// {5BF40252-FC5E-41A3-BE5F-83684746EB7C}
static const GUID CLSID_CamTether = { 0x5bf40252, 0xfc5e, 0x41a3, { 0xbe, 0x5f, 0x83, 0x68, 0x47, 0x46, 0xeb, 0x7c } };
static const wchar_t* kClsidStr = L"{5BF40252-FC5E-41A3-BE5F-83684746EB7C}";
static const wchar_t* kName = L"CamTether";
static const wchar_t* kPinName = L"Capture";

static HMODULE g_module;
static volatile LONG g_objects, g_locks;

// ───────────────────────── форматы ─────────────────────────

#define FOURCC_GUID(fcc) { (DWORD)(fcc), 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71 } }
struct FormatInfo { GUID sub; WORD bpp; DWORD compression; CtFormat fmt; };
static const FormatInfo kFormats[] = {
    { FOURCC_GUID(MAKEFOURCC('N','V','1','2')), 12, MAKEFOURCC('N','V','1','2'), CT_NV12 },
    { FOURCC_GUID(MAKEFOURCC('Y','U','Y','2')), 16, MAKEFOURCC('Y','U','Y','2'), CT_YUY2 },
    { FOURCC_GUID(MAKEFOURCC('I','4','2','0')), 12, MAKEFOURCC('I','4','2','0'), CT_I420 },
    { { 0xe436eb7d, 0x524f, 0x11ce, { 0x9f, 0x53, 0x00, 0x20, 0xaf, 0x0b, 0xa7, 0x70 } }, 24, BI_RGB, CT_RGB24 }, // MEDIASUBTYPE_RGB24
    { { 0xe436eb7e, 0x524f, 0x11ce, { 0x9f, 0x53, 0x00, 0x20, 0xaf, 0x0b, 0xa7, 0x70 } }, 32, BI_RGB, CT_RGB32 }, // MEDIASUBTYPE_RGB32
};
static const int kNumFormats = sizeof(kFormats) / sizeof(kFormats[0]);
static const SIZE kSizes[] = { { 1280, 720 }, { 1920, 1080 }, { 960, 540 }, { 640, 480 }, { 640, 360 }, { 320, 240 } };
static const int kNumSizes = sizeof(kSizes) / sizeof(kSizes[0]);
static const int kNumTypes = kNumFormats * kNumSizes;
static const REFERENCE_TIME kDefaultFrameTime = 333333; // 30 к/с

/// Байт в строке: для RGB — с выравниванием до 4, для планарных 4:2:0 — строка яркости, для YUY2 — 2 байта на точку.
static int RowBytes(const FormatInfo& f, int w) {
    switch (f.fmt) {
    case CT_RGB24: case CT_RGB32: return ((w * f.bpp / 8) + 3) & ~3;
    case CT_NV12: case CT_I420: return w;
    default: return w * f.bpp / 8;
    }
}
static DWORD ImageSize(const FormatInfo& f, int w, int h) {
    if (f.fmt == CT_RGB24 || f.fmt == CT_RGB32) return (DWORD)RowBytes(f, w) * h;
    return (DWORD)w * h * f.bpp / 8;
}

static void FreeMT(AM_MEDIA_TYPE& mt) {
    if (mt.cbFormat && mt.pbFormat) CoTaskMemFree(mt.pbFormat);
    mt.cbFormat = 0; mt.pbFormat = nullptr;
    if (mt.pUnk) { mt.pUnk->Release(); mt.pUnk = nullptr; }
}
static void DeleteMT(AM_MEDIA_TYPE* p) { if (p) { FreeMT(*p); CoTaskMemFree(p); } }
static HRESULT CopyMT(AM_MEDIA_TYPE* dst, const AM_MEDIA_TYPE* src) {
    *dst = *src;
    if (src->cbFormat) {
        dst->pbFormat = (BYTE*)CoTaskMemAlloc(src->cbFormat);
        if (!dst->pbFormat) { dst->cbFormat = 0; return E_OUTOFMEMORY; }
        memcpy(dst->pbFormat, src->pbFormat, src->cbFormat);
    }
    if (dst->pUnk) dst->pUnk->AddRef();
    return S_OK;
}
static AM_MEDIA_TYPE* CreateMT(const AM_MEDIA_TYPE* src) {
    auto p = (AM_MEDIA_TYPE*)CoTaskMemAlloc(sizeof(AM_MEDIA_TYPE));
    if (p && FAILED(CopyMT(p, src))) { CoTaskMemFree(p); return nullptr; }
    return p;
}

static HRESULT MakeMT(AM_MEDIA_TYPE* mt, int index, REFERENCE_TIME frameTime = kDefaultFrameTime) {
    const FormatInfo& f = kFormats[index % kNumFormats];
    SIZE s = kSizes[index / kNumFormats];
    ZeroMemory(mt, sizeof(*mt));
    auto vih = (VIDEOINFOHEADER*)CoTaskMemAlloc(sizeof(VIDEOINFOHEADER));
    if (!vih) return E_OUTOFMEMORY;
    ZeroMemory(vih, sizeof(*vih));
    vih->AvgTimePerFrame = frameTime;
    vih->bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    vih->bmiHeader.biWidth = s.cx;
    vih->bmiHeader.biHeight = s.cy;
    vih->bmiHeader.biPlanes = 1;
    vih->bmiHeader.biBitCount = f.bpp;
    vih->bmiHeader.biCompression = f.compression;
    vih->bmiHeader.biSizeImage = ImageSize(f, s.cx, s.cy);
    vih->dwBitRate = (DWORD)((ULONGLONG)vih->bmiHeader.biSizeImage * 8 * 10000000 / frameTime);
    mt->majortype = MEDIATYPE_Video;
    mt->subtype = f.sub;
    mt->bFixedSizeSamples = TRUE;
    mt->bTemporalCompression = FALSE;
    mt->lSampleSize = vih->bmiHeader.biSizeImage;
    mt->formattype = FORMAT_VideoInfo;
    mt->cbFormat = sizeof(VIDEOINFOHEADER);
    mt->pbFormat = (BYTE*)vih;
    return S_OK;
}

/// Разобранный тип: формат, видимый размер, шаг строки. false — такой тип не поддерживаем.
struct Parsed { const FormatInfo* f; int w, h, stride; bool bottomUp; DWORD size; REFERENCE_TIME frameTime; };
static bool ParseMT(const AM_MEDIA_TYPE* mt, Parsed* out) {
    if (!mt || mt->majortype != MEDIATYPE_Video || mt->formattype != FORMAT_VideoInfo) return false;
    if (mt->cbFormat < sizeof(VIDEOINFOHEADER) || !mt->pbFormat) return false;
    auto vih = (const VIDEOINFOHEADER*)mt->pbFormat;
    const FormatInfo* f = nullptr;
    for (auto& x : kFormats) if (x.sub == mt->subtype) { f = &x; break; }
    if (!f) return false;
    if (vih->bmiHeader.biBitCount != f->bpp) return false;
    int bw = vih->bmiHeader.biWidth, bh = vih->bmiHeader.biHeight;
    bool rgb = f->fmt == CT_RGB24 || f->fmt == CT_RGB32;
    bool bottomUp = rgb && bh > 0;
    if (!rgb && bh < 0) return false;
    if (bh < 0) bh = -bh;
    int w = bw, h = bh;
    const RECT& t = vih->rcTarget;
    if (t.right > t.left && t.bottom > t.top) { w = t.right - t.left; h = t.bottom - t.top; }
    if (w < 32 || h < 32 || w > 4096 || h > 4096 || bw < w || bw > 8192 || bh != h) return false;
    if (!rgb && ((w | h | bw) & 1)) return false;
    Parsed p{ f, w, h, RowBytes(*f, bw), bottomUp, 0, vih->AvgTimePerFrame };
    p.size = rgb ? (DWORD)p.stride * h : (DWORD)bw * h * f->bpp / 8;
    if (p.frameTime < 100000 || p.frameTime > 10000000) p.frameTime = kDefaultFrameTime; // 1…100 к/с
    if (out) *out = p;
    return true;
}

/// Подходит ли наш тип под частично заданный тип из Connect (пустые поля — «любое»).
static bool MatchesPartial(const AM_MEDIA_TYPE* want, const AM_MEDIA_TYPE* ours) {
    if (!want) return true;
    if (want->majortype != GUID_NULL && want->majortype != ours->majortype) return false;
    if (want->subtype != GUID_NULL && want->subtype != ours->subtype) return false;
    if (want->formattype != GUID_NULL && want->formattype != ours->formattype) return false;
    return true;
}
static bool FullySpecified(const AM_MEDIA_TYPE* mt) {
    return mt && mt->majortype != GUID_NULL && mt->subtype != GUID_NULL && mt->formattype != GUID_NULL && mt->cbFormat;
}

// ───────────────────────── источник кадров ─────────────────────────

/// Последний кадр из общей памяти (копия под seqlock) или заставка.
class FrameSource {
    HANDLE map_ = nullptr;
    const uint8_t* view_ = nullptr;
    size_t viewSize_ = 0;
    HANDLE rmap_ = nullptr;
    CtReaders* readers_ = nullptr;
    ULONGLONG nextOpen_ = 0, lastMark_ = 0;
    uint8_t* buf_ = nullptr;
    int bw_ = 0, bh_ = 0, rot_ = 0, mirror_ = 0;
    LONG lastSeq_ = -1;
    uint8_t* splash_ = nullptr;      // «Откройте CamTether на телефоне»
    uint8_t* splashWait_ = nullptr;  // «Включаем камеру телефона…»
    int spW_ = 1280, spH_ = 720;
    ct::Mapping map2_;

    void Open() {
        ULONGLONG now = GetTickCount64();
        if (view_ || now < nextOpen_) return;
        nextOpen_ = now + 1000;
        map_ = OpenFileMappingW(FILE_MAP_READ, FALSE, CT_SHM_NAME);
        if (!map_) return;
        view_ = (const uint8_t*)MapViewOfFile(map_, FILE_MAP_READ, 0, 0, 0);
        MEMORY_BASIC_INFORMATION mbi{};
        // размер области: заголовку из общей памяти не доверяем — её мог создать кто угодно
        if (view_ && VirtualQuery(view_, &mbi, sizeof(mbi)) && mbi.RegionSize >= sizeof(CtShmHeader)) viewSize_ = mbi.RegionSize;
        else { if (view_) UnmapViewOfFile(view_); view_ = nullptr; }
        if (!view_) { CloseHandle(map_); map_ = nullptr; return; }
        lastSeq_ = -1;
        if (!readers_) {
            rmap_ = OpenFileMappingW(FILE_MAP_WRITE | FILE_MAP_READ, FALSE, CT_READERS_NAME);
            if (rmap_) {
                readers_ = (CtReaders*)MapViewOfFile(rmap_, FILE_MAP_WRITE | FILE_MAP_READ, 0, 0, sizeof(CtReaders));
                if (!readers_) { CloseHandle(rmap_); rmap_ = nullptr; }
            }
        }
    }

    void Close() {
        if (view_) UnmapViewOfFile(view_);
        if (map_) CloseHandle(map_);
        if (readers_) UnmapViewOfFile(readers_);
        if (rmap_) CloseHandle(rmap_);
        view_ = nullptr; map_ = nullptr; viewSize_ = 0; readers_ = nullptr; rmap_ = nullptr;
    }

    /// Отметить, что камеру смотрят: программа на ПК разбудит телефон.
    void Mark() {
        ULONGLONG now = GetTickCount64();
        if (!readers_ || now - lastMark_ < 400) return;
        lastMark_ = now;
        __try {
            if (readers_->magic == CT_READERS_MAGIC) InterlockedExchange64(&readers_->readTick, (LONGLONG)now);
        } __except (EXCEPTION_EXECUTE_HANDLER) {}
    }

    /// 1 — свежий кадр в buf_, 0 — кадра нет, 2 — кадра нет, но телефон включает камеру.
    int GrabSafe() {
        __try { return Grab(); }
        __except (EXCEPTION_EXECUTE_HANDLER) { return 0; } // общая память повреждена — лучше заставка, чем падение чужой программы
    }

    int Grab() {
        Open();
        if (!view_) return 0;
        Mark();
        auto h = (const CtShmHeader*)view_;
        if (h->magic != CT_SHM_MAGIC) return 0;
        for (int attempt = 0; attempt < 3; attempt++) {
            LONG s1 = h->seq;
            if (s1 & 1) { Sleep(1); continue; }
            MemoryBarrier();
            LONGLONG tick = h->writeTick;
            if (tick == 0 || GetTickCount64() - (ULONGLONG)tick > CT_STALE_MS) {
                // программа закрылась — отпускаем общую память, чтобы она могла создать её заново
                if (tick == 0 && h->writerPid != 0) {
                    HANDLE p = OpenProcess(SYNCHRONIZE, FALSE, h->writerPid);
                    bool alive = p && WaitForSingleObject(p, 0) == WAIT_TIMEOUT;
                    if (p) CloseHandle(p);
                    if (!alive) { Close(); return 0; }
                }
                return h->state == CT_STATE_STARTING ? 2 : 0;
            }
            // кадр не менялся с прошлого раза — копировать заново незачем
            if (s1 == lastSeq_ && bw_ > 0) return 1;
            int w = (int)h->width, hh = (int)h->height;
            if (w < 16 || hh < 16 || w > CT_MAX_W || hh > CT_MAX_H || (w & 1) || (hh & 1)) return 0;
            size_t n = (size_t)w * hh * 3 / 2;
            size_t off = h->dataOffset;
            if (off < sizeof(CtShmHeader) || off > viewSize_ || n > viewSize_ - off) return 0;
            if (w != bw_ || hh != bh_) {
                delete[] buf_;
                buf_ = new (std::nothrow) uint8_t[n];
                if (!buf_) { bw_ = bh_ = 0; return 0; }
                bw_ = w; bh_ = hh;
            }
            memcpy(buf_, view_ + off, n);
            int r = h->rot;
            rot_ = r == 90 || r == 180 || r == 270 ? r : 0;
            mirror_ = h->mirror ? 1 : 0;
            MemoryBarrier();
            if (h->seq == s1) { lastSeq_ = s1; return 1; }
        }
        lastSeq_ = -1;
        return bw_ > 0 ? 1 : 0; // кадр пишется слишком часто — отдаём то, что успели (возможен разрыв в одном кадре)
    }

    static uint8_t* MakeSplash(int spW_, int spH_, const wchar_t* line) {
        uint8_t* splash_ = nullptr;
        BITMAPINFO bi{};
        bi.bmiHeader.biSize = sizeof(bi.bmiHeader);
        bi.bmiHeader.biWidth = spW_;
        bi.bmiHeader.biHeight = -spH_;
        bi.bmiHeader.biPlanes = 1;
        bi.bmiHeader.biBitCount = 32;
        void* bits = nullptr;
        HDC dc = CreateCompatibleDC(nullptr);
        HBITMAP bmp = CreateDIBSection(dc, &bi, DIB_RGB_COLORS, &bits, nullptr, 0);
        splash_ = new (std::nothrow) uint8_t[(size_t)spW_ * spH_ * 3 / 2];
        if (!bmp || !bits || !splash_) {
            if (splash_) memset(splash_, 16, (size_t)spW_ * spH_), memset(splash_ + (size_t)spW_ * spH_, 128, (size_t)spW_ * spH_ / 2);
            if (bmp) DeleteObject(bmp);
            DeleteDC(dc);
            return splash_;
        }
        HGDIOBJ old = SelectObject(dc, bmp);
        RECT r{ 0, 0, spW_, spH_ };
        HBRUSH bg = CreateSolidBrush(RGB(0x0E, 0x0F, 0x11));
        FillRect(dc, &r, bg);
        DeleteObject(bg);
        // значок: красный скруглённый квадрат с объективом
        HBRUSH red = CreateSolidBrush(RGB(0xE5, 0x39, 0x35));
        HGDIOBJ ob = SelectObject(dc, red);
        HGDIOBJ op = SelectObject(dc, GetStockObject(NULL_PEN));
        int cx = spW_ / 2, top = spH_ / 2 - 150;
        RoundRect(dc, cx - 60, top, cx + 60, top + 120, 36, 36);
        HBRUSH white = CreateSolidBrush(RGB(255, 255, 255));
        SelectObject(dc, white);
        Ellipse(dc, cx - 32, top + 28, cx + 32, top + 92);
        SelectObject(dc, red);
        Ellipse(dc, cx - 20, top + 40, cx + 20, top + 80);
        SelectObject(dc, ob); SelectObject(dc, op);
        DeleteObject(red); DeleteObject(white);

        SetBkMode(dc, TRANSPARENT);
        HFONT big = CreateFontW(64, 0, 0, 0, FW_BOLD, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Segoe UI");
        HFONT fsmall = CreateFontW(30, 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Segoe UI");
        HGDIOBJ of = SelectObject(dc, big);
        RECT t1{ 0, top + 150, spW_, top + 230 };
        SetTextColor(dc, RGB(0xEC, 0xEC, 0xEF));
        DrawTextW(dc, L"CamTether", -1, &t1, DT_CENTER | DT_SINGLELINE | DT_VCENTER);
        SelectObject(dc, fsmall);
        RECT t2{ 0, top + 235, spW_, top + 285 };
        SetTextColor(dc, RGB(0x8E, 0x8F, 0x98));
        DrawTextW(dc, line, -1, &t2, DT_CENTER | DT_SINGLELINE | DT_VCENTER);
        SelectObject(dc, of);
        DeleteObject(big); DeleteObject(fsmall);
        GdiFlush();
        ct::BgraToNv12((const uint8_t*)bits, spW_, spH_, splash_);
        SelectObject(dc, old);
        DeleteObject(bmp);
        DeleteDC(dc);
        return splash_;
    }

public:
    ~FrameSource() { Close(); delete[] buf_; delete[] splash_; delete[] splashWait_; }

    void Fill(const CtDst& d) {
        int g = GrabSafe();
        if (g == 1) { ct::Render(buf_, bw_, bh_, rot_, mirror_, d, map2_); return; }
        uint8_t*& sp = g == 2 ? splashWait_ : splash_;
        // «Откройте CamTether на телефоне» / «Включаем камеру телефона…»
        if (!sp) sp = MakeSplash(spW_, spH_, g == 2
            ? L"\x0412\x043A\x043B\x044E\x0447\x0430\x0435\x043C \x043A\x0430\x043C\x0435\x0440\x0443 \x0442\x0435\x043B\x0435\x0444\x043E\x043D\x0430\x2026"
            : L"\x041E\x0442\x043A\x0440\x043E\x0439\x0442\x0435 CamTether \x043D\x0430 \x0442\x0435\x043B\x0435\x0444\x043E\x043D\x0435");
        if (sp) ct::Render(sp, spW_, spH_, 0, 0, d, map2_);
    }
};

// ───────────────────────── перечислители ─────────────────────────

class EnumMediaTypes : public IEnumMediaTypes {
    LONG ref_ = 1;
    int pos_ = 0;
    AM_MEDIA_TYPE* first_ = nullptr; // тип из SetFormat — первым
public:
    EnumMediaTypes(const AM_MEDIA_TYPE* first, int pos = 0) : pos_(pos) { if (first) first_ = CreateMT(first); InterlockedIncrement(&g_objects); }
    ~EnumMediaTypes() { DeleteMT(first_); InterlockedDecrement(&g_objects); }
    int Count() const { return kNumTypes + (first_ ? 1 : 0); }

    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IEnumMediaTypes) { *ppv = this; AddRef(); return S_OK; }
        *ppv = nullptr; return E_NOINTERFACE;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&ref_); }
    STDMETHODIMP_(ULONG) Release() override { LONG r = InterlockedDecrement(&ref_); if (!r) delete this; return r; }

    STDMETHODIMP Next(ULONG n, AM_MEDIA_TYPE** out, ULONG* fetched) override {
        if (!out) return E_POINTER;
        if (n > 1 && !fetched) return E_INVALIDARG;
        ULONG got = 0;
        while (got < n && pos_ < Count()) {
            AM_MEDIA_TYPE mt;
            HRESULT hr;
            if (first_ && pos_ == 0) hr = CopyMT(&mt, first_);
            else hr = MakeMT(&mt, pos_ - (first_ ? 1 : 0));
            if (FAILED(hr)) break;
            auto p = (AM_MEDIA_TYPE*)CoTaskMemAlloc(sizeof(AM_MEDIA_TYPE));
            if (!p) { FreeMT(mt); break; }
            *p = mt;
            out[got++] = p;
            pos_++;
        }
        if (fetched) *fetched = got;
        return got == n ? S_OK : S_FALSE;
    }
    STDMETHODIMP Skip(ULONG n) override { pos_ += n; if (pos_ > Count()) { pos_ = Count(); return S_FALSE; } return S_OK; }
    STDMETHODIMP Reset() override { pos_ = 0; return S_OK; }
    STDMETHODIMP Clone(IEnumMediaTypes** pp) override {
        if (!pp) return E_POINTER;
        *pp = new (std::nothrow) EnumMediaTypes(first_, pos_);
        return *pp ? S_OK : E_OUTOFMEMORY;
    }
};

class EnumPins : public IEnumPins {
    LONG ref_ = 1;
    IPin* pin_;
    int pos_;
public:
    EnumPins(IPin* pin, int pos = 0) : pin_(pin), pos_(pos) { pin_->AddRef(); InterlockedIncrement(&g_objects); }
    ~EnumPins() { pin_->Release(); InterlockedDecrement(&g_objects); }
    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IEnumPins) { *ppv = this; AddRef(); return S_OK; }
        *ppv = nullptr; return E_NOINTERFACE;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&ref_); }
    STDMETHODIMP_(ULONG) Release() override { LONG r = InterlockedDecrement(&ref_); if (!r) delete this; return r; }
    STDMETHODIMP Next(ULONG n, IPin** out, ULONG* fetched) override {
        if (!out) return E_POINTER;
        if (n > 1 && !fetched) return E_INVALIDARG;
        ULONG got = 0;
        if (n > 0 && pos_ == 0) { out[0] = pin_; pin_->AddRef(); got = 1; pos_ = 1; }
        if (fetched) *fetched = got;
        return got == n ? S_OK : S_FALSE;
    }
    STDMETHODIMP Skip(ULONG n) override { pos_ += n; if (pos_ > 1) { pos_ = 1; return S_FALSE; } return S_OK; }
    STDMETHODIMP Reset() override { pos_ = 0; return S_OK; }
    STDMETHODIMP Clone(IEnumPins** pp) override {
        if (!pp) return E_POINTER;
        *pp = new (std::nothrow) EnumPins(pin_, pos_);
        return *pp ? S_OK : E_OUTOFMEMORY;
    }
};

// ───────────────────────── фильтр и вывод ─────────────────────────

class CamFilter;

class CamPin : public IPin, public IAMStreamConfig, public IKsPropertySet {
    friend class CamFilter;
    CamFilter* f_;
    IPin* peer_ = nullptr;
    IMemInputPin* input_ = nullptr;
    IMemAllocator* alloc_ = nullptr;
    AM_MEDIA_TYPE mt_{};
    bool connected_ = false;
    AM_MEDIA_TYPE pref_{};
    bool hasPref_ = false;
    HANDLE thread_ = nullptr;
    // поколение потока вывода: поток работает, пока runGen_ равно его номеру (Inactive и Active его меняют)
    volatile LONG runGen_ = 0;

    HRESULT TryConnect(IPin* recv, const AM_MEDIA_TYPE* mt);
    HRESULT DecideAllocator(DWORD size);
    void ReleaseConnection();
    DWORD threadId_ = 0;
    static DWORD WINAPI ThreadProc(void* p);
    void Loop(LONG gen);
    bool Stopped(LONG gen) const { return runGen_ != gen; }

public:
    explicit CamPin(CamFilter* f) : f_(f) {}
    ~CamPin() { ReleaseConnection(); if (hasPref_) FreeMT(pref_); }
    HRESULT Active();
    void Inactive();

    // IUnknown — время жизни у вывода общее с фильтром
    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override;
    STDMETHODIMP_(ULONG) AddRef() override;
    STDMETHODIMP_(ULONG) Release() override;

    // IPin
    STDMETHODIMP Connect(IPin* recv, const AM_MEDIA_TYPE* pmt) override;
    STDMETHODIMP ReceiveConnection(IPin*, const AM_MEDIA_TYPE*) override { return E_UNEXPECTED; }
    STDMETHODIMP Disconnect() override;
    STDMETHODIMP ConnectedTo(IPin** pp) override;
    STDMETHODIMP ConnectionMediaType(AM_MEDIA_TYPE* pmt) override;
    STDMETHODIMP QueryPinInfo(PIN_INFO* info) override;
    STDMETHODIMP QueryDirection(PIN_DIRECTION* dir) override { if (!dir) return E_POINTER; *dir = PINDIR_OUTPUT; return S_OK; }
    STDMETHODIMP QueryId(LPWSTR* id) override {
        if (!id) return E_POINTER;
        size_t n = (wcslen(kPinName) + 1) * sizeof(wchar_t);
        *id = (LPWSTR)CoTaskMemAlloc(n);
        if (!*id) return E_OUTOFMEMORY;
        memcpy(*id, kPinName, n);
        return S_OK;
    }
    STDMETHODIMP QueryAccept(const AM_MEDIA_TYPE* pmt) override { return ParseMT(pmt, nullptr) ? S_OK : S_FALSE; }
    STDMETHODIMP EnumMediaTypes(IEnumMediaTypes** pp) override;
    STDMETHODIMP QueryInternalConnections(IPin**, ULONG*) override { return E_NOTIMPL; }
    STDMETHODIMP EndOfStream() override { return E_UNEXPECTED; }
    STDMETHODIMP BeginFlush() override { return E_UNEXPECTED; }
    STDMETHODIMP EndFlush() override { return E_UNEXPECTED; }
    STDMETHODIMP NewSegment(REFERENCE_TIME, REFERENCE_TIME, double) override { return S_OK; }

    // IAMStreamConfig
    STDMETHODIMP SetFormat(AM_MEDIA_TYPE* pmt) override;
    STDMETHODIMP GetFormat(AM_MEDIA_TYPE** ppmt) override;
    STDMETHODIMP GetNumberOfCapabilities(int* count, int* size) override {
        if (!count || !size) return E_POINTER;
        *count = kNumTypes; *size = sizeof(VIDEO_STREAM_CONFIG_CAPS);
        return S_OK;
    }
    STDMETHODIMP GetStreamCaps(int i, AM_MEDIA_TYPE** ppmt, BYTE* caps) override;

    // IKsPropertySet: категория вывода — «захват», иначе многие программы камеру не берут
    STDMETHODIMP Set(REFGUID, DWORD, LPVOID, DWORD, LPVOID, DWORD) override { return E_NOTIMPL; }
    STDMETHODIMP Get(REFGUID set, DWORD id, LPVOID, DWORD, LPVOID data, DWORD cb, DWORD* returned) override {
        if (set != AMPROPSETID_Pin) return E_PROP_SET_UNSUPPORTED;
        if (id != AMPROPERTY_PIN_CATEGORY) return E_PROP_ID_UNSUPPORTED;
        if (!data && !returned) return E_POINTER;
        if (returned) *returned = sizeof(GUID);
        if (!data) return S_OK;
        if (cb < sizeof(GUID)) return E_UNEXPECTED;
        *(GUID*)data = PIN_CATEGORY_CAPTURE;
        return S_OK;
    }
    STDMETHODIMP QuerySupported(REFGUID set, DWORD id, DWORD* support) override {
        if (set != AMPROPSETID_Pin) return E_PROP_SET_UNSUPPORTED;
        if (id != AMPROPERTY_PIN_CATEGORY) return E_PROP_ID_UNSUPPORTED;
        if (support) *support = KSPROPERTY_SUPPORT_GET;
        return S_OK;
    }
};

class CamFilter : public IBaseFilter, public IAMFilterMiscFlags {
    friend class CamPin;
    LONG ref_ = 1;
    CRITICAL_SECTION cs_;
    volatile FILTER_STATE state_ = State_Stopped;
    REFERENCE_TIME start_ = 0;
    IReferenceClock* clock_ = nullptr;
    IFilterGraph* graph_ = nullptr; // слабая ссылка, как положено фильтру
    wchar_t name_[128] = {};
    CamPin pin_;

public:
    CamFilter() : pin_(this) { InitializeCriticalSection(&cs_); InterlockedIncrement(&g_objects); }
    ~CamFilter() {
        pin_.Inactive();
        if (clock_) clock_->Release();
        DeleteCriticalSection(&cs_);
        InterlockedDecrement(&g_objects);
    }
    void Lock() { EnterCriticalSection(&cs_); }
    void Unlock() { LeaveCriticalSection(&cs_); }

    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IPersist || riid == IID_IMediaFilter || riid == IID_IBaseFilter) *ppv = static_cast<IBaseFilter*>(this);
        else if (riid == IID_IAMFilterMiscFlags) *ppv = static_cast<IAMFilterMiscFlags*>(this);
        else { *ppv = nullptr; return E_NOINTERFACE; }
        AddRef();
        return S_OK;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&ref_); }
    STDMETHODIMP_(ULONG) Release() override { LONG r = InterlockedDecrement(&ref_); if (!r) delete this; return r; }

    STDMETHODIMP GetClassID(CLSID* id) override { if (!id) return E_POINTER; *id = CLSID_CamTether; return S_OK; }

    STDMETHODIMP Stop() override {
        Lock();
        FILTER_STATE was = state_;
        state_ = State_Stopped;
        Unlock();
        if (was != State_Stopped) pin_.Inactive(); // поток вывода берёт блокировку — ждём его вне её
        return S_OK;
    }
    STDMETHODIMP Pause() override {
        Lock();
        HRESULT hr = S_OK;
        if (state_ == State_Stopped && pin_.connected_) hr = pin_.Active();
        if (SUCCEEDED(hr)) state_ = State_Paused;
        Unlock();
        return hr;
    }
    STDMETHODIMP Run(REFERENCE_TIME tStart) override {
        Lock();
        HRESULT hr = S_OK;
        if (state_ == State_Stopped && pin_.connected_) hr = pin_.Active();
        if (SUCCEEDED(hr)) { start_ = tStart; state_ = State_Running; }
        Unlock();
        return hr;
    }
    STDMETHODIMP GetState(DWORD, FILTER_STATE* st) override {
        if (!st) return E_POINTER;
        *st = state_;
        return state_ == State_Paused ? VFW_S_CANT_CUE : S_OK; // живой источник в паузе кадров не даёт
    }
    STDMETHODIMP SetSyncSource(IReferenceClock* c) override {
        Lock();
        if (c) c->AddRef();
        if (clock_) clock_->Release();
        clock_ = c;
        Unlock();
        return S_OK;
    }
    STDMETHODIMP GetSyncSource(IReferenceClock** c) override {
        if (!c) return E_POINTER;
        Lock();
        *c = clock_;
        if (clock_) clock_->AddRef();
        Unlock();
        return S_OK;
    }
    STDMETHODIMP EnumPins(IEnumPins** pp) override {
        if (!pp) return E_POINTER;
        *pp = new (std::nothrow) ::EnumPins(&pin_);
        return *pp ? S_OK : E_OUTOFMEMORY;
    }
    STDMETHODIMP FindPin(LPCWSTR id, IPin** pp) override {
        if (!id || !pp) return E_POINTER;
        if (wcscmp(id, kPinName) != 0) { *pp = nullptr; return VFW_E_NOT_FOUND; }
        *pp = &pin_;
        pin_.AddRef();
        return S_OK;
    }
    STDMETHODIMP QueryFilterInfo(FILTER_INFO* info) override {
        if (!info) return E_POINTER;
        wcscpy_s(info->achName, name_);
        info->pGraph = graph_;
        if (graph_) graph_->AddRef();
        return S_OK;
    }
    STDMETHODIMP JoinFilterGraph(IFilterGraph* g, LPCWSTR name) override {
        // фильтр убирают из графа: поток вывода держит ссылку на фильтр, поэтому останавливаем его явно
        if (!g) Stop();
        Lock();
        graph_ = g;
        if (name) wcsncpy_s(name_, name, _TRUNCATE); else name_[0] = 0;
        Unlock();
        return S_OK;
    }
    STDMETHODIMP QueryVendorInfo(LPWSTR*) override { return E_NOTIMPL; }
    STDMETHODIMP_(ULONG) GetMiscFlags() override { return AM_FILTER_MISC_FLAGS_IS_SOURCE; }
};

STDMETHODIMP CamPin::QueryInterface(REFIID riid, void** ppv) {
    if (!ppv) return E_POINTER;
    if (riid == IID_IUnknown || riid == IID_IPin) *ppv = static_cast<IPin*>(this);
    else if (riid == IID_IAMStreamConfig) *ppv = static_cast<IAMStreamConfig*>(this);
    else if (riid == IID_IKsPropertySet) *ppv = static_cast<IKsPropertySet*>(this);
    else { *ppv = nullptr; return E_NOINTERFACE; }
    AddRef();
    return S_OK;
}
STDMETHODIMP_(ULONG) CamPin::AddRef() { return f_->AddRef(); }
STDMETHODIMP_(ULONG) CamPin::Release() { return f_->Release(); }

void CamPin::ReleaseConnection() {
    if (alloc_) { alloc_->Release(); alloc_ = nullptr; }
    if (input_) { input_->Release(); input_ = nullptr; }
    if (peer_) { peer_->Release(); peer_ = nullptr; }
    if (connected_) { FreeMT(mt_); connected_ = false; }
}

HRESULT CamPin::DecideAllocator(DWORD size) {
    HRESULT hr = peer_->QueryInterface(IID_IMemInputPin, (void**)&input_);
    if (FAILED(hr)) return VFW_E_NO_TRANSPORT;
    ALLOCATOR_PROPERTIES req{};
    input_->GetAllocatorRequirements(&req);
    for (int attempt = 0; attempt < 2; attempt++) {
        IMemAllocator* a = nullptr;
        if (attempt == 0) hr = input_->GetAllocator(&a);
        else hr = CoCreateInstance(CLSID_MemoryAllocator, nullptr, CLSCTX_INPROC_SERVER, IID_IMemAllocator, (void**)&a);
        if (FAILED(hr) || !a) continue;
        ALLOCATOR_PROPERTIES p{}, actual{};
        p.cBuffers = req.cBuffers > 2 ? req.cBuffers : 2;
        p.cbBuffer = (long)size;
        p.cbAlign = req.cbAlign > 0 ? req.cbAlign : 1;
        p.cbPrefix = req.cbPrefix;
        hr = a->SetProperties(&p, &actual);
        if (SUCCEEDED(hr) && actual.cbBuffer >= (long)size) {
            hr = input_->NotifyAllocator(a, FALSE);
            if (SUCCEEDED(hr)) { alloc_ = a; return S_OK; }
        }
        a->Release();
    }
    return VFW_E_NO_ALLOCATOR;
}

HRESULT CamPin::TryConnect(IPin* recv, const AM_MEDIA_TYPE* mt) {
    Parsed p;
    if (!ParseMT(mt, &p)) return VFW_E_TYPE_NOT_ACCEPTED;
    HRESULT hr = recv->ReceiveConnection(this, mt);
    if (FAILED(hr)) return hr;
    peer_ = recv;
    peer_->AddRef();
    CopyMT(&mt_, mt);
    connected_ = true;
    hr = DecideAllocator(p.size);
    if (FAILED(hr)) {
        recv->Disconnect();
        ReleaseConnection();
        return hr;
    }
    return S_OK;
}

STDMETHODIMP CamPin::Connect(IPin* recv, const AM_MEDIA_TYPE* pmt) {
    if (!recv) return E_POINTER;
    f_->Lock();
    HRESULT hr = VFW_E_NO_ACCEPTABLE_TYPES;
    if (peer_) hr = VFW_E_ALREADY_CONNECTED;
    else if (f_->state_ != State_Stopped) hr = VFW_E_NOT_STOPPED;
    else if (FullySpecified(pmt)) hr = TryConnect(recv, pmt);
    else {
        if (hasPref_ && MatchesPartial(pmt, &pref_)) hr = TryConnect(recv, &pref_);
        for (int i = 0; FAILED(hr) && i < kNumTypes; i++) {
            AM_MEDIA_TYPE mt;
            if (FAILED(MakeMT(&mt, i))) break;
            if (MatchesPartial(pmt, &mt)) {
                HRESULT r = TryConnect(recv, &mt);
                if (SUCCEEDED(r)) hr = r;
            }
            FreeMT(mt);
        }
        if (FAILED(hr)) hr = VFW_E_NO_ACCEPTABLE_TYPES;
    }
    f_->Unlock();
    return hr;
}

STDMETHODIMP CamPin::Disconnect() {
    f_->Lock();
    HRESULT hr;
    if (f_->state_ != State_Stopped) hr = VFW_E_NOT_STOPPED;
    else if (!peer_) hr = S_FALSE;
    else { ReleaseConnection(); hr = S_OK; }
    f_->Unlock();
    return hr;
}

STDMETHODIMP CamPin::ConnectedTo(IPin** pp) {
    if (!pp) return E_POINTER;
    f_->Lock();
    *pp = peer_;
    if (peer_) peer_->AddRef();
    f_->Unlock();
    return *pp ? S_OK : VFW_E_NOT_CONNECTED;
}

STDMETHODIMP CamPin::ConnectionMediaType(AM_MEDIA_TYPE* pmt) {
    if (!pmt) return E_POINTER;
    f_->Lock();
    HRESULT hr = connected_ ? CopyMT(pmt, &mt_) : VFW_E_NOT_CONNECTED;
    if (!connected_) ZeroMemory(pmt, sizeof(*pmt));
    f_->Unlock();
    return hr;
}

STDMETHODIMP CamPin::QueryPinInfo(PIN_INFO* info) {
    if (!info) return E_POINTER;
    info->pFilter = f_;
    f_->AddRef();
    info->dir = PINDIR_OUTPUT;
    wcscpy_s(info->achName, kPinName);
    return S_OK;
}

STDMETHODIMP CamPin::EnumMediaTypes(IEnumMediaTypes** pp) {
    if (!pp) return E_POINTER;
    f_->Lock();
    *pp = new (std::nothrow) ::EnumMediaTypes(hasPref_ ? &pref_ : nullptr);
    f_->Unlock();
    return *pp ? S_OK : E_OUTOFMEMORY;
}

STDMETHODIMP CamPin::SetFormat(AM_MEDIA_TYPE* pmt) {
    f_->Lock();
    if (!pmt) {
        if (hasPref_) { FreeMT(pref_); hasPref_ = false; }
        f_->Unlock();
        return S_OK;
    }
    if (!ParseMT(pmt, nullptr)) { f_->Unlock(); return VFW_E_INVALIDMEDIATYPE; }
    if (f_->state_ != State_Stopped) { f_->Unlock(); return VFW_E_NOT_STOPPED; }
    IPin* peer = peer_;
    if (peer && peer->QueryAccept(pmt) != S_OK) { f_->Unlock(); return VFW_E_INVALIDMEDIATYPE; }
    if (hasPref_) FreeMT(pref_);
    hasPref_ = SUCCEEDED(CopyMT(&pref_, pmt));
    IFilterGraph* g = f_->graph_;
    if (g) g->AddRef();
    if (peer) peer->AddRef();
    f_->Unlock();
    HRESULT hr = S_OK;
    if (peer && g) {
        // уже подключены — пересоединяемся с новым форматом
        IFilterGraph2* g2 = nullptr;
        if (SUCCEEDED(g->QueryInterface(IID_IFilterGraph2, (void**)&g2))) {
            hr = g2->ReconnectEx(this, pmt);
            g2->Release();
        }
        else hr = g->Reconnect(this);
    }
    if (peer) peer->Release();
    if (g) g->Release();
    return hr;
}

STDMETHODIMP CamPin::GetFormat(AM_MEDIA_TYPE** ppmt) {
    if (!ppmt) return E_POINTER;
    f_->Lock();
    AM_MEDIA_TYPE tmp;
    const AM_MEDIA_TYPE* src = connected_ ? &mt_ : hasPref_ ? &pref_ : nullptr;
    if (!src) { MakeMT(&tmp, 0); *ppmt = CreateMT(&tmp); FreeMT(tmp); }
    else *ppmt = CreateMT(src);
    f_->Unlock();
    return *ppmt ? S_OK : E_OUTOFMEMORY;
}

STDMETHODIMP CamPin::GetStreamCaps(int i, AM_MEDIA_TYPE** ppmt, BYTE* caps) {
    if (!ppmt || !caps) return E_POINTER;
    if (i < 0) return E_INVALIDARG;
    if (i >= kNumTypes) return S_FALSE;
    AM_MEDIA_TYPE mt;
    HRESULT hr = MakeMT(&mt, i);
    if (FAILED(hr)) return hr;
    *ppmt = CreateMT(&mt);
    FreeMT(mt);
    if (!*ppmt) return E_OUTOFMEMORY;
    SIZE s = kSizes[i / kNumFormats];
    auto c = (VIDEO_STREAM_CONFIG_CAPS*)caps;
    ZeroMemory(c, sizeof(*c));
    c->guid = FORMAT_VideoInfo;
    c->VideoStandard = 0;
    c->InputSize = s;
    c->MinCroppingSize = s; c->MaxCroppingSize = s;
    c->CropGranularityX = 1; c->CropGranularityY = 1;
    c->MinOutputSize = s; c->MaxOutputSize = s;
    c->OutputGranularityX = 1; c->OutputGranularityY = 1;
    c->MinFrameInterval = 166666;    // 60 к/с
    c->MaxFrameInterval = 10000000;  // 1 к/с
    DWORD bits = ImageSize(kFormats[i % kNumFormats], s.cx, s.cy) * 8;
    c->MinBitsPerSecond = bits;
    c->MaxBitsPerSecond = bits * 60;
    return S_OK;
}

/// Аргументы потока вывода. Поток держит ссылку на фильтр и на саму DLL: если приёмник завис в Receive дольше,
/// чем Inactive ждёт, поток доработает сам — фильтр и код не освободятся у него из-под ног.
struct PinThreadArgs { CamPin* pin; CamFilter* filter; HMODULE module; LONG gen; };

DWORD WINAPI CamPin::ThreadProc(void* p) {
    PinThreadArgs a = *(PinThreadArgs*)p;
    delete (PinThreadArgs*)p;
    a.pin->Loop(a.gen);
    a.filter->Release();                // может удалить фильтр вместе с выводом — дальше их не трогаем
    FreeLibraryAndExitThread(a.module, 0);
}

HRESULT CamPin::Active() {
    if (!alloc_) return VFW_E_NO_ALLOCATOR;
    HRESULT hr = alloc_->Commit();
    if (FAILED(hr)) return hr;
    LONG gen = InterlockedIncrement(&runGen_);
    HMODULE mod = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, (LPCWSTR)&g_module, &mod)) { alloc_->Decommit(); return E_FAIL; }
    auto args = new (std::nothrow) PinThreadArgs{ this, f_, mod, gen };
    if (!args) { FreeLibrary(mod); alloc_->Decommit(); return E_OUTOFMEMORY; }
    f_->AddRef();
    thread_ = CreateThread(nullptr, 0, ThreadProc, args, 0, &threadId_);
    if (!thread_) { delete args; f_->Release(); FreeLibrary(mod); alloc_->Decommit(); return E_FAIL; }
    return S_OK;
}

void CamPin::Inactive() {
    if (!thread_) return;
    InterlockedIncrement(&runGen_);     // поток видит смену поколения и выходит
    if (alloc_) alloc_->Decommit();     // будит GetBuffer
    // Из самого потока (последняя ссылка на фильтр ушла в нём) ждать себя нельзя. Не дождались за 5 с —
    // поток держит свои ссылки и закончит сам, как только приёмник вернётся из Receive.
    if (GetCurrentThreadId() != threadId_) WaitForSingleObject(thread_, 5000);
    CloseHandle(thread_);
    thread_ = nullptr;
    threadId_ = 0;
}

void CamPin::Loop(LONG gen) {
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    timeBeginPeriod(1);
    FrameSource src;
    Parsed p{};
    f_->Lock();
    bool ok = ParseMT(&mt_, &p);
    IMemInputPin* input = input_;
    IMemAllocator* alloc = alloc_;
    if (input) input->AddRef();
    if (alloc) alloc->AddRef();
    f_->Unlock();

    LARGE_INTEGER freq, t0, now;
    QueryPerformanceFrequency(&freq);
    QueryPerformanceCounter(&t0);
    LONGLONG frame = 0;
    bool first = true;
    while (ok && input && alloc && !Stopped(gen)) {
        // темп по счётчику производительности: кадр каждые AvgTimePerFrame
        LONGLONG due = t0.QuadPart + frame * p.frameTime * freq.QuadPart / 10000000;
        for (;;) {
            QueryPerformanceCounter(&now);
            if (now.QuadPart >= due || Stopped(gen)) break;
            LONGLONG ms = (due - now.QuadPart) * 1000 / freq.QuadPart;
            Sleep(ms > 1 ? (DWORD)(ms - 1) : 1);
        }
        if (Stopped(gen)) break;
        frame++;
        // отстали больше чем на 3 кадра (система «уснула») — не догоняем пачкой
        if ((now.QuadPart - due) * 10000000 / freq.QuadPart > p.frameTime * 3) {
            t0 = now; frame = 1;
        }
        if (f_->state_ != State_Running) continue;

        IMediaSample* s = nullptr;
        if (FAILED(alloc->GetBuffer(&s, nullptr, nullptr, 0)) || !s) { if (Stopped(gen)) break; Sleep(5); continue; }
        // приёмник попросил другой формат (например, видеорендерер — другой шаг строки)
        AM_MEDIA_TYPE* nmt = nullptr;
        if (s->GetMediaType(&nmt) == S_OK && nmt) {
            Parsed np;
            if (ParseMT(nmt, &np)) {
                p = np;
                f_->Lock();
                FreeMT(mt_);
                CopyMT(&mt_, nmt);
                f_->Unlock();
            }
            DeleteMT(nmt);
        }
        BYTE* buf = nullptr;
        if (SUCCEEDED(s->GetPointer(&buf)) && buf && s->GetSize() >= (long)p.size) {
            CtDst d{ buf, p.w, p.h, p.stride, p.bottomUp ? 1 : 0, p.f->fmt };
            src.Fill(d);
            s->SetActualDataLength(p.size);
            REFERENCE_TIME t = 0;
            IReferenceClock* clock = nullptr;
            f_->Lock();
            clock = f_->clock_;
            if (clock) clock->AddRef();
            REFERENCE_TIME start = f_->start_;
            f_->Unlock();
            if (clock && SUCCEEDED(clock->GetTime(&t))) t -= start;
            else t = frame * p.frameTime;
            if (clock) clock->Release();
            if (t < 0) t = 0;
            REFERENCE_TIME te = t + p.frameTime;
            s->SetTime(&t, &te);
            s->SetSyncPoint(TRUE);
            s->SetDiscontinuity(first ? TRUE : FALSE);
            first = false;
            input->Receive(s);
        }
        s->Release();
    }
    if (input) input->Release();
    if (alloc) alloc->Release();
    timeEndPeriod(1);
    CoUninitialize();
}

// ───────────────────────── фабрика и регистрация ─────────────────────────

class Factory : public IClassFactory {
public:
    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IClassFactory) { *ppv = this; return S_OK; }
        *ppv = nullptr; return E_NOINTERFACE;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return 2; }
    STDMETHODIMP_(ULONG) Release() override { return 1; }
    STDMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (outer) return CLASS_E_NOAGGREGATION;
        auto f = new (std::nothrow) CamFilter();
        if (!f) return E_OUTOFMEMORY;
        HRESULT hr = f->QueryInterface(riid, ppv);
        f->Release();
        return hr;
    }
    STDMETHODIMP LockServer(BOOL lock) override {
        if (lock) InterlockedIncrement(&g_locks); else InterlockedDecrement(&g_locks);
        return S_OK;
    }
};
static Factory g_factory;

extern "C" BOOL WINAPI DllMain(HINSTANCE h, DWORD reason, void*) {
    if (reason == DLL_PROCESS_ATTACH) { g_module = h; DisableThreadLibraryCalls(h); }
    return TRUE;
}

STDAPI DllGetClassObject(REFCLSID clsid, REFIID riid, void** ppv) {
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (clsid != CLSID_CamTether) return CLASS_E_CLASSNOTAVAILABLE;
    return g_factory.QueryInterface(riid, ppv);
}

STDAPI DllCanUnloadNow() { return g_objects == 0 && g_locks == 0 ? S_OK : S_FALSE; }

static HRESULT SetKey(HKEY root, const wchar_t* path, const wchar_t* name, const wchar_t* value) {
    HKEY k;
    LONG r = RegCreateKeyExW(root, path, 0, nullptr, 0, KEY_WRITE, nullptr, &k, nullptr);
    if (r != ERROR_SUCCESS) return HRESULT_FROM_WIN32(r);
    r = RegSetValueExW(k, name, 0, REG_SZ, (const BYTE*)value, (DWORD)((wcslen(value) + 1) * sizeof(wchar_t)));
    RegCloseKey(k);
    return HRESULT_FROM_WIN32(r);
}

STDAPI DllRegisterServer() {
    wchar_t path[MAX_PATH];
    if (!GetModuleFileNameW(g_module, path, MAX_PATH)) return E_FAIL;
    wchar_t key[128], key2[160];
    swprintf_s(key, L"CLSID\\%s", kClsidStr);
    swprintf_s(key2, L"CLSID\\%s\\InprocServer32", kClsidStr);
    HRESULT hr = SetKey(HKEY_CLASSES_ROOT, key, nullptr, kName);
    if (SUCCEEDED(hr)) hr = SetKey(HKEY_CLASSES_ROOT, key2, nullptr, path);
    if (SUCCEEDED(hr)) hr = SetKey(HKEY_CLASSES_ROOT, key2, L"ThreadingModel", L"Both");
    if (FAILED(hr)) return hr;

    HRESULT co = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    IFilterMapper2* fm = nullptr;
    hr = CoCreateInstance(CLSID_FilterMapper2, nullptr, CLSCTX_INPROC_SERVER, IID_IFilterMapper2, (void**)&fm);
    if (SUCCEEDED(hr)) {
        REGPINTYPES types = { &MEDIATYPE_Video, &MEDIASUBTYPE_NULL };
        REGFILTERPINS2 pin{};
        pin.dwFlags = REG_PINFLAG_B_OUTPUT;
        pin.cInstances = 1;
        pin.nMediaTypes = 1;
        pin.lpMediaType = &types;
        pin.clsPinCategory = &PIN_CATEGORY_CAPTURE;
        REGFILTER2 rf{};
        rf.dwVersion = 2;
        rf.dwMerit = MERIT_DO_NOT_USE;
        rf.cPins2 = 1;
        rf.rgPins2 = &pin;
        IMoniker* mon = nullptr;
        hr = fm->RegisterFilter(CLSID_CamTether, kName, &mon, &CLSID_VideoInputDeviceCategory, kName, &rf);
        if (mon) mon->Release();
        fm->Release();
    }
    if (SUCCEEDED(co)) CoUninitialize();
    return hr;
}

STDAPI DllUnregisterServer() {
    HRESULT co = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    IFilterMapper2* fm = nullptr;
    if (SUCCEEDED(CoCreateInstance(CLSID_FilterMapper2, nullptr, CLSCTX_INPROC_SERVER, IID_IFilterMapper2, (void**)&fm))) {
        fm->UnregisterFilter(&CLSID_VideoInputDeviceCategory, kName, CLSID_CamTether);
        fm->Release();
    }
    if (SUCCEEDED(co)) CoUninitialize();
    wchar_t key[128];
    swprintf_s(key, L"CLSID\\%s", kClsidStr);
    RegDeleteTreeW(HKEY_CLASSES_ROOT, key);
    return S_OK;
}

/// Регистрация только для текущего пользователя (без прав администратора):
///   regsvr32 /s /n /i:user CamTetherCam.dll      — установить
///   regsvr32 /s /u /n /i:user CamTetherCam.dll   — удалить
/// HKEY_CLASSES_ROOT на время вызова подменяется на HKCU\Software\Classes. Программы пользователя видят
/// камеру так же, как установленную для всех (кроме запущенных от администратора).
STDAPI DllInstall(BOOL install, LPCWSTR cmd) {
    if (!cmd || _wcsicmp(cmd, L"user") != 0) return install ? DllRegisterServer() : DllUnregisterServer();
    HRESULT co = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    // объект регистрации создаём до подмены: после неё COM не нашёл бы системные классы
    IFilterMapper2* fm = nullptr;
    HRESULT hr = CoCreateInstance(CLSID_FilterMapper2, nullptr, CLSCTX_INPROC_SERVER, IID_IFilterMapper2, (void**)&fm);
    HKEY classes = nullptr;
    if (SUCCEEDED(hr)) {
        LONG r = RegCreateKeyExW(HKEY_CURRENT_USER, L"Software\\Classes", 0, nullptr, 0, KEY_ALL_ACCESS, nullptr, &classes, nullptr);
        if (r == ERROR_SUCCESS) r = RegOverridePredefKey(HKEY_CLASSES_ROOT, classes);
        hr = HRESULT_FROM_WIN32(r);
    }
    if (SUCCEEDED(hr)) {
        wchar_t key[128], key2[160];
        swprintf_s(key, L"CLSID\\%s", kClsidStr);
        swprintf_s(key2, L"CLSID\\%s\\InprocServer32", kClsidStr);
        if (install) {
            wchar_t path[MAX_PATH];
            GetModuleFileNameW(g_module, path, MAX_PATH);
            hr = SetKey(HKEY_CLASSES_ROOT, key, nullptr, kName);
            if (SUCCEEDED(hr)) hr = SetKey(HKEY_CLASSES_ROOT, key2, nullptr, path);
            if (SUCCEEDED(hr)) hr = SetKey(HKEY_CLASSES_ROOT, key2, L"ThreadingModel", L"Both");
            if (SUCCEEDED(hr)) {
                REGPINTYPES types = { &MEDIATYPE_Video, &MEDIASUBTYPE_NULL };
                REGFILTERPINS2 pin{};
                pin.dwFlags = REG_PINFLAG_B_OUTPUT;
                pin.cInstances = 1;
                pin.nMediaTypes = 1;
                pin.lpMediaType = &types;
                pin.clsPinCategory = &PIN_CATEGORY_CAPTURE;
                REGFILTER2 rf{};
                rf.dwVersion = 2;
                rf.dwMerit = MERIT_DO_NOT_USE;
                rf.cPins2 = 1;
                rf.rgPins2 = &pin;
                IMoniker* mon = nullptr;
                hr = fm->RegisterFilter(CLSID_CamTether, kName, &mon, &CLSID_VideoInputDeviceCategory, kName, &rf);
                if (mon) mon->Release();
            }
        }
        else {
            fm->UnregisterFilter(&CLSID_VideoInputDeviceCategory, kName, CLSID_CamTether);
            RegDeleteTreeW(HKEY_CLASSES_ROOT, key);
            hr = S_OK;
        }
        RegOverridePredefKey(HKEY_CLASSES_ROOT, nullptr);
    }
    if (classes) RegCloseKey(classes);
    if (fm) fm->Release();
    if (SUCCEEDED(co)) CoUninitialize();
    return hr;
}
