// CamTetherCodec.dll — для программы на ПК:
//  • декодер H.264 (Media Foundation, встроен в Windows) → NV12;
//  • запись кадра в общую память, откуда его берёт виртуальная камера;
//  • NV12 → BGRA для предпросмотра в окне.
#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mferror.h>
#include <codecapi.h>
#include <wmcodecdsp.h>
#include <sddl.h>
#include <new>
#include <stdio.h>
#include "../common/ctshared.h"

#pragma comment(lib, "mfplat.lib")
#pragma comment(lib, "mfuuid.lib")
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "oleaut32.lib")
#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "strmiids.lib")
#pragma comment(lib, "wmcodecdspuuid.lib")

#define CT_API extern "C" __declspec(dllexport)

template <class T> static void SafeRelease(T*& p) { if (p) { p->Release(); p = nullptr; } }

// ───────────────────────── декодер ─────────────────────────

struct Decoder {
    IMFTransform* t = nullptr;
    int frameW = 0, frameH = 0;   // размер буфера декодера (может быть выровнен, 1088)
    int visW = 0, visH = 0;       // видимая часть
    int stride = 0;
    bool startedStreaming = false;
    bool comInit = false;
};

static HRESULT SetNv12Output(Decoder* d) {
    HRESULT hr = E_FAIL;
    for (DWORD i = 0;; i++) {
        IMFMediaType* mt = nullptr;
        hr = d->t->GetOutputAvailableType(0, i, &mt);
        if (FAILED(hr)) break;
        GUID sub{};
        mt->GetGUID(MF_MT_SUBTYPE, &sub);
        if (sub == MFVideoFormat_NV12) {
            hr = d->t->SetOutputType(0, mt, 0);
            if (SUCCEEDED(hr)) {
                UINT32 w = 0, h = 0;
                MFGetAttributeSize(mt, MF_MT_FRAME_SIZE, &w, &h);
                d->frameW = (int)w; d->frameH = (int)h;
                UINT32 stride = 0;
                if (FAILED(mt->GetUINT32(MF_MT_DEFAULT_STRIDE, &stride)) || (INT32)stride <= 0) stride = w;
                d->stride = (int)stride;
                MFVideoArea area{};
                UINT32 cb = 0;
                if (SUCCEEDED(mt->GetBlob(MF_MT_MINIMUM_DISPLAY_APERTURE, (UINT8*)&area, sizeof(area), &cb)) && cb == sizeof(area)
                    && area.Area.cx > 0 && area.Area.cy > 0) {
                    d->visW = area.Area.cx; d->visH = area.Area.cy;
                }
                else { d->visW = (int)w; d->visH = (int)h; }
                if (d->visW > d->frameW) d->visW = d->frameW;
                if (d->visH > d->frameH) d->visH = d->frameH;
                d->visW &= ~1; d->visH &= ~1;
            }
            mt->Release();
            return hr;
        }
        mt->Release();
    }
    return hr;
}

static int g_mfRefs = 0;
static CRITICAL_SECTION g_mfLock;
static INIT_ONCE g_once = INIT_ONCE_STATIC_INIT;
static BOOL CALLBACK InitLock(PINIT_ONCE, PVOID, PVOID*) { InitializeCriticalSection(&g_mfLock); return TRUE; }

/// Создать декодер. w, h — размер из сообщения stream (подсказка; настоящий берётся из SPS).
CT_API void* ctd_create(int w, int h) {
    InitOnceExecuteOnce(&g_once, InitLock, nullptr, nullptr);
    auto d = new (std::nothrow) Decoder();
    if (!d) return nullptr;
    HRESULT co = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    d->comInit = SUCCEEDED(co);
    EnterCriticalSection(&g_mfLock);
    if (g_mfRefs++ == 0) MFStartup(MF_VERSION, MFSTARTUP_LITE);
    LeaveCriticalSection(&g_mfLock);

    HRESULT hr = CoCreateInstance(CLSID_CMSH264DecoderMFT, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&d->t));
    if (SUCCEEDED(hr)) {
        IMFAttributes* a = nullptr;
        if (SUCCEEDED(d->t->GetAttributes(&a)) && a) { a->SetUINT32(MF_LOW_LATENCY, TRUE); a->Release(); }
        ICodecAPI* api = nullptr;
        if (SUCCEEDED(d->t->QueryInterface(IID_PPV_ARGS(&api)))) {
            VARIANT v; VariantInit(&v);
            v.vt = VT_UI4; v.ulVal = 1;
            if (FAILED(api->SetValue(&CODECAPI_AVLowLatencyMode, &v))) { v.vt = VT_BOOL; v.boolVal = VARIANT_TRUE; api->SetValue(&CODECAPI_AVLowLatencyMode, &v); }
            api->Release();
        }
        IMFMediaType* in = nullptr;
        hr = MFCreateMediaType(&in);
        if (SUCCEEDED(hr)) {
            in->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
            in->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
            in->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
            if (w > 0 && h > 0) MFSetAttributeSize(in, MF_MT_FRAME_SIZE, (UINT32)w, (UINT32)h);
            MFSetAttributeRatio(in, MF_MT_FRAME_RATE, 30, 1);
            hr = d->t->SetInputType(0, in, 0);
            in->Release();
        }
        if (SUCCEEDED(hr)) hr = SetNv12Output(d);
        if (SUCCEEDED(hr)) {
            d->t->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
            d->t->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
            d->startedStreaming = true;
        }
    }
    if (FAILED(hr)) {
        SafeRelease(d->t);
        EnterCriticalSection(&g_mfLock);
        if (--g_mfRefs == 0) MFShutdown();
        LeaveCriticalSection(&g_mfLock);
        if (d->comInit) CoUninitialize();
        delete d;
        return nullptr;
    }
    return d;
}

CT_API void ctd_destroy(void* h) {
    auto d = (Decoder*)h;
    if (!d) return;
    SafeRelease(d->t);
    EnterCriticalSection(&g_mfLock);
    if (--g_mfRefs == 0) MFShutdown();
    LeaveCriticalSection(&g_mfLock);
    if (d->comInit) CoUninitialize();
    delete d;
}

/// Забрать готовые кадры; последний копируется в out (NV12 без выравнивания). 1 — кадр есть, 0 — нет, &lt;0 — ошибка.
static int Drain(Decoder* d, uint8_t* out, int cap, int* ow, int* oh) {
    int got = 0;
    for (int guard = 0; guard < 16; guard++) {
        MFT_OUTPUT_STREAM_INFO si{};
        if (FAILED(d->t->GetOutputStreamInfo(0, &si))) return -1;
        IMFSample* sample = nullptr;
        bool own = !(si.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES));
        if (own) {
            IMFMediaBuffer* b = nullptr;
            DWORD size = si.cbSize ? si.cbSize : (DWORD)(d->frameW * d->frameH * 3 / 2);
            if (FAILED(MFCreateSample(&sample)) || FAILED(MFCreateMemoryBuffer(size, &b))) { SafeRelease(sample); return -1; }
            sample->AddBuffer(b);
            b->Release();
        }
        MFT_OUTPUT_DATA_BUFFER ob{};
        ob.dwStreamID = 0;
        ob.pSample = sample;
        DWORD status = 0;
        HRESULT hr = d->t->ProcessOutput(0, 1, &ob, &status);
        if (ob.pEvents) ob.pEvents->Release();
        if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) { SafeRelease(sample); break; }
        if (hr == MF_E_TRANSFORM_STREAM_CHANGE) {
            SafeRelease(sample);
            if (FAILED(SetNv12Output(d))) return -1;
            continue;
        }
        if (FAILED(hr)) { SafeRelease(sample); return -1; }
        IMFSample* res = ob.pSample;
        IMFMediaBuffer* buf = nullptr;
        if (res && SUCCEEDED(res->ConvertToContiguousBuffer(&buf))) {
            BYTE* p = nullptr;
            DWORD max = 0, len = 0;
            if (SUCCEEDED(buf->Lock(&p, &max, &len))) {
                int w = d->visW, hh = d->visH, st = d->stride;
                size_t need = (size_t)w * hh * 3 / 2;
                if (ow) *ow = w;
                if (oh) *oh = hh;
                if (w > 0 && hh > 0 && (size_t)st * d->frameH * 3 / 2 <= len) {
                    if ((size_t)cap >= need && out) {
                        for (int y = 0; y < hh; y++) memcpy(out + (size_t)y * w, p + (size_t)y * st, w);
                        const BYTE* uv = p + (size_t)st * d->frameH;
                        uint8_t* ouv = out + (size_t)w * hh;
                        for (int y = 0; y < hh / 2; y++) memcpy(ouv + (size_t)y * w, uv + (size_t)y * st, w);
                        got = 1;
                    }
                    else got = -2;
                }
                buf->Unlock();
            }
            buf->Release();
        }
        if (res != sample) SafeRelease(res);
        SafeRelease(sample);
    }
    return got;
}

/// Подать один кадр (Annex-B, с SPS/PPS перед ключевым). Возвращает как Drain.
CT_API int ctd_decode(void* h, const uint8_t* data, int len, long long pts100ns, uint8_t* out, int cap, int* ow, int* oh) {
    auto d = (Decoder*)h;
    if (!d || !d->t || !data || len <= 0) return -1;
    IMFSample* s = nullptr;
    IMFMediaBuffer* b = nullptr;
    if (FAILED(MFCreateSample(&s))) return -1;
    if (FAILED(MFCreateMemoryBuffer((DWORD)len, &b))) { s->Release(); return -1; }
    BYTE* p = nullptr;
    if (FAILED(b->Lock(&p, nullptr, nullptr))) { b->Release(); s->Release(); return -1; }
    memcpy(p, data, len);
    b->Unlock();
    b->SetCurrentLength((DWORD)len);
    s->AddBuffer(b);
    b->Release();
    s->SetSampleTime(pts100ns);
    s->SetSampleDuration(333333);
    int got = 0;
    HRESULT hr = d->t->ProcessInput(0, s, 0);
    if (hr == MF_E_NOTACCEPTING) {
        got = Drain(d, out, cap, ow, oh);
        hr = d->t->ProcessInput(0, s, 0);
    }
    s->Release();
    if (FAILED(hr)) return got > 0 ? got : -1;
    int r = Drain(d, out, cap, ow, oh);
    return r != 0 ? r : got;
}

/// Сбросить внутреннее состояние (после потери кадров), ждать следующего ключевого.
CT_API void ctd_flush(void* h) {
    auto d = (Decoder*)h;
    if (d && d->t) d->t->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
}

// ───────────────────────── общая память ─────────────────────────

struct Shm { HANDLE map; uint8_t* view; HANDLE rmap; CtReaders* readers; };

/// SID пользователя и SID входа (S-1-5-5-…) текущего процесса строками. SID входа есть у всех программ этого входа,
/// включая песочницы браузеров с ограниченным токеном, но не у других пользователей компьютера (быстрое переключение, RDP).
static bool SessionSids(wchar_t* user, wchar_t* logon, size_t cap) {
    HANDLE tok = nullptr;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &tok)) return false;
    bool okUser = false, okLogon = false;
    BYTE ubuf[256]; DWORD n = 0;
    if (GetTokenInformation(tok, TokenUser, ubuf, sizeof(ubuf), &n)) {
        LPWSTR s = nullptr;
        if (ConvertSidToStringSidW(((TOKEN_USER*)ubuf)->User.Sid, &s)) { okUser = wcscpy_s(user, cap, s) == 0; LocalFree(s); }
    }
    n = 0;
    GetTokenInformation(tok, TokenGroups, nullptr, 0, &n);
    if (n) {
        auto g = (TOKEN_GROUPS*)LocalAlloc(LPTR, n);
        if (g && GetTokenInformation(tok, TokenGroups, g, n, &n)) {
            for (DWORD i = 0; i < g->GroupCount && !okLogon; i++) {
                if ((g->Groups[i].Attributes & SE_GROUP_LOGON_ID) != SE_GROUP_LOGON_ID) continue;
                LPWSTR s = nullptr;
                if (ConvertSidToStringSidW(g->Groups[i].Sid, &s)) { okLogon = wcscpy_s(logon, cap, s) == 0; LocalFree(s); }
            }
        }
        if (g) LocalFree(g);
    }
    CloseHandle(tok);
    return okUser && okLogon;
}

/// Права на общую память: система, владелец, администраторы и этот пользователь — полный доступ; программы этого
/// входа (SID входа) и приложения из Store (AC) — rights; метка целостности label. Другие пользователи компьютера —
/// никакого доступа. Не удалось узнать SID — как раньше, «все» (WD), чтобы камера не пропала.
static bool MakeSd(DWORD rights, const wchar_t* label, PSECURITY_DESCRIPTOR* sd) {
    wchar_t user[192] = L"", logon[192] = L"", sddl[1024];
    if (SessionSids(user, logon, 192))
        swprintf_s(sddl, L"D:(A;;GA;;;SY)(A;;GA;;;OW)(A;;GA;;;BA)(A;;GA;;;%s)(A;;0x%x;;;%s)(A;;0x%x;;;AC)S:%s",
            user, rights, logon, rights, label);
    else
        swprintf_s(sddl, L"D:(A;;GA;;;SY)(A;;GA;;;OW)(A;;GA;;;BA)(A;;0x%x;;;WD)(A;;0x%x;;;AC)S:%s", rights, rights, label);
    return ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SDDL_REVISION_1, sd, nullptr) != FALSE;
}

/// Создать (или открыть) общую память для виртуальной камеры. Читать могут все процессы этого входа, включая низкий уровень целостности.
CT_API void* cts_create() {
    SECURITY_ATTRIBUTES sa{ sizeof(sa), nullptr, FALSE };
    PSECURITY_DESCRIPTOR sd = nullptr;
    // программы этого входа (и приложения из Store) — только чтение (FILE_MAP_READ); метка «низкий уровень», без записи
    if (MakeSd(FILE_MAP_READ, L"(ML;;NW;;;LW)", &sd))
        sa.lpSecurityDescriptor = sd;
    HANDLE m = CreateFileMappingW(INVALID_HANDLE_VALUE, sd ? &sa : nullptr, PAGE_READWRITE, 0, CT_SHM_SIZE, CT_SHM_NAME);
    DWORD err = GetLastError();
    if (sd) LocalFree(sd);
    if (!m) return nullptr;
    // объект уже есть (камеру держит открытой Zoom и т. п. после перезапуска программы): берём его, только если
    // он нужного размера. Создать объект с этим именем в сеансе может лишь процесс того же пользователя
    // со средним уровнем целостности — у него и так полный доступ; низкий уровень (браузеры) создать не может.
    if (err == ERROR_ALREADY_EXISTS) {
        MEMORY_BASIC_INFORMATION mbi{};
        auto full = (uint8_t*)MapViewOfFile(m, FILE_MAP_ALL_ACCESS, 0, 0, 0);
        bool ok = full && VirtualQuery(full, &mbi, sizeof(mbi)) && mbi.RegionSize >= CT_SHM_SIZE;
        if (full) UnmapViewOfFile(full);
        if (!ok) { CloseHandle(m); return nullptr; }
    }
    auto v = (uint8_t*)MapViewOfFile(m, FILE_MAP_ALL_ACCESS, 0, 0, CT_SHM_SIZE);
    if (!v) { CloseHandle(m); return nullptr; }
    auto hdr = (CtShmHeader*)v;
    // прошлый запуск убили посреди записи кадра: счётчик остался нечётным, и камера вечно ждала бы конца записи
    if (hdr->seq & 1) InterlockedIncrement(&hdr->seq);
    hdr->magic = CT_SHM_MAGIC;
    hdr->dataOffset = CT_SHM_DATA_OFFSET;
    hdr->writeTick = 0;
    hdr->state = CT_STATE_NONE;
    hdr->writerPid = GetCurrentProcessId();

    // отметки читателей: писать могут все процессы этого входа, включая низкий уровень целостности (браузеры)
    HANDLE rm = nullptr; CtReaders* rd = nullptr;
    PSECURITY_DESCRIPTOR rsd = nullptr;
    SECURITY_ATTRIBUTES rsa{ sizeof(rsa), nullptr, FALSE };
    if (MakeSd(FILE_MAP_READ | FILE_MAP_WRITE, L"(ML;;;;;LW)", &rsd))
        rsa.lpSecurityDescriptor = rsd;
    rm = CreateFileMappingW(INVALID_HANDLE_VALUE, rsd ? &rsa : nullptr, PAGE_READWRITE, 0, sizeof(CtReaders), CT_READERS_NAME);
    if (rsd) LocalFree(rsd);
    if (rm) {
        rd = (CtReaders*)MapViewOfFile(rm, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(CtReaders));
        if (rd) rd->magic = CT_READERS_MAGIC;
        else { CloseHandle(rm); rm = nullptr; }
    }

    auto s = new (std::nothrow) Shm{ m, v, rm, rd };
    if (!s) { UnmapViewOfFile(v); CloseHandle(m); if (rd) UnmapViewOfFile(rd); if (rm) CloseHandle(rm); }
    return s;
}

/// Сколько миллисекунд назад камеру читал хоть один фильтр; -1 — ни разу (или отметок нет).
CT_API long long cts_reader_age(void* h) {
    auto s = (Shm*)h;
    if (!s || !s->readers) return -1;
    LONGLONG t = s->readers->readTick;
    ULONGLONG now = GetTickCount64();
    if (t <= 0 || (ULONGLONG)t > now + 1000) return -1; // мусор — считаем, что не читали
    return (long long)(now - (ULONGLONG)t);
}

/// Что показывать на заставке, пока кадров нет (CT_STATE_*).
CT_API void cts_set_state(void* h, int state) {
    auto s = (Shm*)h;
    if (s) ((CtShmHeader*)s->view)->state = (uint32_t)state;
}

/// Записать кадр NV12 (w×h, без выравнивания строк).
CT_API int cts_write(void* h, const uint8_t* nv12, int w, int hh, int rot, int mirror, int fps) {
    auto s = (Shm*)h;
    if (!s || !nv12 || w <= 0 || hh <= 0 || w > CT_MAX_W || hh > CT_MAX_H) return 0;
    auto hdr = (CtShmHeader*)s->view;
    InterlockedIncrement(&hdr->seq); // нечётное — пишем
    MemoryBarrier();
    hdr->width = (uint32_t)w; hdr->height = (uint32_t)hh;
    hdr->rot = rot; hdr->mirror = mirror; hdr->fps = (uint32_t)fps;
    memcpy(s->view + CT_SHM_DATA_OFFSET, nv12, (size_t)w * hh * 3 / 2);
    hdr->writeTick = (LONGLONG)GetTickCount64();
    MemoryBarrier();
    InterlockedIncrement(&hdr->seq);
    return 1;
}

/// Трансляции нет — камера покажет заставку.
CT_API void cts_idle(void* h) {
    auto s = (Shm*)h;
    if (s) ((CtShmHeader*)s->view)->writeTick = 0;
}

CT_API void cts_close(void* h) {
    auto s = (Shm*)h;
    if (!s) return;
    ((CtShmHeader*)s->view)->writeTick = 0;
    ((CtShmHeader*)s->view)->state = CT_STATE_NONE;
    UnmapViewOfFile(s->view);
    CloseHandle(s->map);
    if (s->readers) UnmapViewOfFile(s->readers);
    if (s->rmap) CloseHandle(s->rmap);
    delete s;
}

// ───────────────────────── предпросмотр ─────────────────────────

/// NV12 → BGRA dw×dh (вписать с полями, повернуть, отразить). stride — байт в строке назначения.
CT_API void ct_render_bgra(const uint8_t* nv12, int sw, int sh, int rot, int mirror, uint8_t* dst, int dw, int dh, int stride) {
    static thread_local ct::Mapping m;
    CtDst d{ dst, dw, dh, stride, 0, CT_RGB32 };
    ct::Render(nv12, sw, sh, rot, mirror, d, m);
}

/// Для самопроверки: нарисовать кадр в формате камеры (CtFormat).
CT_API void ct_render(const uint8_t* nv12, int sw, int sh, int rot, int mirror, uint8_t* dst, int dw, int dh, int stride, int fmt, int bottomUp) {
    static thread_local ct::Mapping m;
    CtDst d{ dst, dw, dh, stride, bottomUp, (CtFormat)fmt };
    ct::Render(nv12, sw, sh, rot, mirror, d, m);
}
