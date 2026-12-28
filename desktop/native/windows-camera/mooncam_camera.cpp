// MoonCam's virtual camera for Windows: a DirectShow capture source called "MoonCam".
//
// Apps (OBS, Zoom, Discord, browsers) load this DLL and read pictures that the MoonCam desktop app puts in shared
// memory. The DLL never touches the network or the disk. The shared-memory layout is mirrored in
// desktop/src/MoonCam.Platform.Windows/Video/SharedVideo.cs: change both together, and the version with them.
//
// Registration is per user (HKCU) and done by the desktop app, so no administrator rights are needed.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <initguid.h>
#include <dshow.h>
#include <dvdmedia.h>
#include <ks.h>
#include <ksmedia.h>
#include <algorithm>
#include <atomic>
#include <cstdint>
#include <mutex>
#include <new>
#include <thread>
#include <vector>

// {6E0B7C52-3C0F-4B53-9C1E-4D6F6F6E4341}
DEFINE_GUID(CLSID_MoonCam, 0x6e0b7c52, 0x3c0f, 0x4b53, 0x9c, 0x1e, 0x4d, 0x6f, 0x6f, 0x6e, 0x43, 0x41);
// FOURCC subtype I420, not declared by the SDK.
DEFINE_GUID(SUBTYPE_I420, 0x30323449, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71);

namespace {

std::atomic<long> g_objects{0};

// ---------------------------------------------------------------- shared memory

constexpr uint32_t kMagic = 0x4D41434D; // "MCAM"
constexpr uint32_t kVersion = 1;
constexpr int kSlots = 3;
constexpr size_t kHeaderBytes = 4096;
constexpr size_t kSlotBytes = 3112960; // one 1920x1080 I420 picture, rounded up to a page
constexpr size_t kTotalBytes = kHeaderBytes + kSlots * kSlotBytes;
constexpr wchar_t kMappingName[] = L"Local\\MoonCamVideo.v1";
constexpr ULONGLONG kWriterTimeoutMs = 1000;

struct Slot {
    volatile LONG sequence; // odd while the desktop app is writing it
    int32_t width;
    int32_t height;
    int32_t reserved;
};

struct Header {
    uint32_t magic;
    uint32_t version;
    volatile LONG latest; // index of the newest complete slot, or -1
    int32_t reserved;
    volatile LONG64 readerBeat; // GetTickCount64 of the last read: tells MoonCam that someone is watching
    volatile LONG64 writerBeat; // GetTickCount64 of the last picture
    Slot slots[kSlots];
};

struct Picture {
    int width = 0, height = 0;
    std::vector<uint8_t> i420;
};

/// Reads the newest picture. The mapping is opened lazily, so apps may start before MoonCam.
class SharedVideo {
public:
    ~SharedVideo() { Close(); }

    void Beat() {
        if (Open()) InterlockedExchange64(&header_->readerBeat, static_cast<LONG64>(GetTickCount64()));
    }

    bool IsLive() {
        if (!Open()) return false;
        const auto beat = static_cast<ULONGLONG>(header_->writerBeat);
        return beat != 0 && GetTickCount64() - beat < kWriterTimeoutMs;
    }

    bool HasNewer() {
        if (!Open()) return false;
        const LONG slot = header_->latest;
        return slot >= 0 && slot < kSlots && (slot != lastSlot_ || header_->slots[slot].sequence != lastSequence_);
    }

    /// Size of the newest picture, to offer it first to apps.
    bool PeekSize(int& width, int& height) {
        if (!IsLive()) return false;
        const LONG slot = header_->latest;
        if (slot < 0 || slot >= kSlots) return false;
        width = header_->slots[slot].width;
        height = header_->slots[slot].height;
        return Valid(width, height);
    }

    bool Read(Picture& out) {
        if (!IsLive()) return false;
        for (int attempt = 0; attempt < 4; ++attempt) {
            const LONG index = header_->latest;
            if (index < 0 || index >= kSlots) return false;
            const Slot& slot = header_->slots[index];
            const LONG before = slot.sequence;
            MemoryBarrier();
            const int width = slot.width, height = slot.height;
            if ((before & 1) || !Valid(width, height)) continue;
            const size_t bytes = static_cast<size_t>(width) * height * 3 / 2;
            out.i420.resize(bytes);
            memcpy(out.i420.data(), reinterpret_cast<const uint8_t*>(header_) + kHeaderBytes + index * kSlotBytes, bytes);
            MemoryBarrier();
            if (slot.sequence != before) continue; // rewritten while copying: take the next one
            out.width = width;
            out.height = height;
            lastSlot_ = index;
            lastSequence_ = before;
            return true;
        }
        return false;
    }

private:
    static bool Valid(int w, int h) {
        return w >= 16 && h >= 16 && w <= 1920 && h <= 1920 && !(w & 1) && !(h & 1) &&
               static_cast<size_t>(w) * h * 3 / 2 <= kSlotBytes;
    }

    bool Open() {
        if (header_) return true;
        mapping_ = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, kMappingName);
        if (!mapping_) return false;
        auto* view = static_cast<Header*>(MapViewOfFile(mapping_, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, kTotalBytes));
        if (!view || view->magic != kMagic || view->version != kVersion) {
            if (view) UnmapViewOfFile(view);
            CloseHandle(mapping_);
            mapping_ = nullptr;
            return false;
        }
        header_ = view;
        return true;
    }

    void Close() {
        if (header_) UnmapViewOfFile(header_);
        if (mapping_) CloseHandle(mapping_);
        header_ = nullptr;
        mapping_ = nullptr;
    }

    HANDLE mapping_ = nullptr;
    Header* header_ = nullptr;
    LONG lastSlot_ = -1;
    LONG lastSequence_ = 0;
};

// ---------------------------------------------------------------- picture conversion

void ScalePlane(const uint8_t* src, int sw, int sh, uint8_t* dst, int stride, int dw, int dh) {
    if (sw == dw && sh == dh) {
        for (int y = 0; y < dh; ++y) memcpy(dst + static_cast<size_t>(y) * stride, src + static_cast<size_t>(y) * sw, dw);
        return;
    }
    // Bilinear with 8-bit weights; the column positions are the same on every row.
    static thread_local std::vector<int> columns;
    columns.resize(static_cast<size_t>(dw) * 2);
    for (int x = 0; x < dw; ++x) {
        const int64_t p = std::max<int64_t>(0, ((2LL * x + 1) * sw * 128) / dw - 128);
        const int x0 = std::min(static_cast<int>(p >> 8), sw - 1);
        columns[2 * x] = x0;
        columns[2 * x + 1] = x0 + 1 < sw ? static_cast<int>(p & 255) : 0;
    }
    for (int y = 0; y < dh; ++y) {
        const int64_t p = std::max<int64_t>(0, ((2LL * y + 1) * sh * 128) / dh - 128);
        const int y0 = std::min(static_cast<int>(p >> 8), sh - 1), y1 = std::min(y0 + 1, sh - 1), fy = static_cast<int>(p & 255);
        const uint8_t *a = src + static_cast<size_t>(y0) * sw, *b = src + static_cast<size_t>(y1) * sw;
        uint8_t* out = dst + static_cast<size_t>(y) * stride;
        for (int x = 0; x < dw; ++x) {
            const int x0 = columns[2 * x], fx = columns[2 * x + 1], x1 = fx ? x0 + 1 : x0;
            const int top = a[x0] * (256 - fx) + a[x1] * fx, bottom = b[x0] * (256 - fx) + b[x1] * fx;
            out[x] = static_cast<uint8_t>((top * (256 - fy) + bottom * fy + 32768) >> 16);
        }
    }
}

/// Fits the picture inside width x height, keeping its shape, on black (I420).
void Fit(const Picture& in, int width, int height, std::vector<uint8_t>& out) {
    const size_t luma = static_cast<size_t>(width) * height;
    out.resize(luma * 3 / 2);
    int w = width, h = height;
    if (static_cast<int64_t>(in.width) * height > static_cast<int64_t>(in.height) * width)
        h = static_cast<int>(static_cast<int64_t>(width) * in.height / in.width) & ~1;
    else
        w = static_cast<int>(static_cast<int64_t>(height) * in.width / in.height) & ~1;
    w = std::max(w, 2);
    h = std::max(h, 2);
    if (w != width || h != height) {
        memset(out.data(), 16, luma);
        memset(out.data() + luma, 128, luma / 2);
    }
    const int x = ((width - w) / 2) & ~1, y = ((height - h) / 2) & ~1;
    const uint8_t* src = in.i420.data();
    const size_t sourceLuma = static_cast<size_t>(in.width) * in.height;
    ScalePlane(src, in.width, in.height, out.data() + static_cast<size_t>(y) * width + x, width, w, h);
    for (int plane = 0; plane < 2; ++plane)
        ScalePlane(src + sourceLuma + plane * sourceLuma / 4, in.width / 2, in.height / 2,
                   out.data() + luma + plane * luma / 4 + static_cast<size_t>(y / 2) * (width / 2) + x / 2, width / 2, w / 2, h / 2);
}

/// MoonCam's night blue, shown while the phone is not sending video (the same colour as on Linux).
void Placeholder(int width, int height, std::vector<uint8_t>& out) {
    const size_t luma = static_cast<size_t>(width) * height;
    out.resize(luma * 3 / 2);
    memset(out.data(), 36, luma);
    memset(out.data() + luma, 142, luma / 4);
    memset(out.data() + luma * 5 / 4, 123, luma / 4);
}

enum class Format { Nv12, Yuy2, I420 };

void Pack(const std::vector<uint8_t>& i420, int width, int height, Format format, uint8_t* dst) {
    const size_t luma = static_cast<size_t>(width) * height;
    const uint8_t *y = i420.data(), *u = y + luma, *v = u + luma / 4;
    switch (format) {
    case Format::I420:
        memcpy(dst, y, luma * 3 / 2);
        break;
    case Format::Nv12:
        memcpy(dst, y, luma);
        dst += luma;
        for (size_t i = 0; i < luma / 4; ++i) {
            dst[2 * i] = u[i];
            dst[2 * i + 1] = v[i];
        }
        break;
    case Format::Yuy2:
        for (int row = 0; row < height; ++row) {
            const uint8_t* ly = y + static_cast<size_t>(row) * width;
            const uint8_t* lu = u + static_cast<size_t>(row / 2) * (width / 2);
            const uint8_t* lv = v + static_cast<size_t>(row / 2) * (width / 2);
            for (int x = 0; x < width / 2; ++x, dst += 4) {
                dst[0] = ly[2 * x];
                dst[1] = lu[x];
                dst[2] = ly[2 * x + 1];
                dst[3] = lv[x];
            }
        }
        break;
    }
}

// ---------------------------------------------------------------- media types

struct Mode {
    int width, height;
    Format format;
    REFERENCE_TIME interval;
};

constexpr REFERENCE_TIME kInterval30 = 333333, kInterval60 = 166667, kInterval5 = 2000000;
constexpr Format kFormats[] = {Format::Nv12, Format::Yuy2, Format::I420};

const GUID& Subtype(Format f) { return f == Format::Nv12 ? MEDIASUBTYPE_NV12 : f == Format::Yuy2 ? MEDIASUBTYPE_YUY2 : SUBTYPE_I420; }
DWORD FourCc(Format f) { return f == Format::Nv12 ? MAKEFOURCC('N', 'V', '1', '2') : f == Format::Yuy2 ? MAKEFOURCC('Y', 'U', 'Y', '2') : MAKEFOURCC('I', '4', '2', '0'); }
WORD Bits(Format f) { return f == Format::Yuy2 ? 16 : 12; }
DWORD ImageBytes(const Mode& m) { return static_cast<DWORD>(m.width) * m.height * Bits(m.format) / 8; }

void FreeType(AM_MEDIA_TYPE& mt) {
    if (mt.pbFormat) CoTaskMemFree(mt.pbFormat);
    if (mt.pUnk) mt.pUnk->Release();
    mt = {};
}

HRESULT FillType(const Mode& m, AM_MEDIA_TYPE* mt) {
    *mt = {};
    auto* info = static_cast<VIDEOINFOHEADER*>(CoTaskMemAlloc(sizeof(VIDEOINFOHEADER)));
    if (!info) return E_OUTOFMEMORY;
    *info = {};
    info->rcSource = info->rcTarget = {0, 0, m.width, m.height};
    info->AvgTimePerFrame = m.interval;
    info->dwBitRate = static_cast<DWORD>(std::min<int64_t>(int64_t(ImageBytes(m)) * 8 * 10000000 / m.interval, 0x7fffffff));
    info->bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    info->bmiHeader.biWidth = m.width;
    info->bmiHeader.biHeight = m.height;
    info->bmiHeader.biPlanes = 1;
    info->bmiHeader.biBitCount = Bits(m.format);
    info->bmiHeader.biCompression = FourCc(m.format);
    info->bmiHeader.biSizeImage = ImageBytes(m);
    mt->majortype = MEDIATYPE_Video;
    mt->subtype = Subtype(m.format);
    mt->bFixedSizeSamples = TRUE;
    mt->lSampleSize = ImageBytes(m);
    mt->formattype = FORMAT_VideoInfo;
    mt->cbFormat = sizeof(VIDEOINFOHEADER);
    mt->pbFormat = reinterpret_cast<BYTE*>(info);
    return S_OK;
}

HRESULT NewType(const Mode& m, AM_MEDIA_TYPE** out) {
    *out = static_cast<AM_MEDIA_TYPE*>(CoTaskMemAlloc(sizeof(AM_MEDIA_TYPE)));
    if (!*out) return E_OUTOFMEMORY;
    const HRESULT hr = FillType(m, *out);
    if (FAILED(hr)) {
        CoTaskMemFree(*out);
        *out = nullptr;
    }
    return hr;
}

/// The sizes offered, the phone's current one first: apps that take the default get the sharpest picture.
std::vector<Mode> Modes() {
    std::vector<std::pair<int, int>> sizes{{1280, 720}, {1920, 1080}, {960, 540}, {640, 480}, {640, 360}};
    SharedVideo video;
    int width = 0, height = 0;
    if (video.PeekSize(width, height)) {
        const auto it = std::find(sizes.begin(), sizes.end(), std::make_pair(width, height));
        if (it != sizes.end()) std::rotate(sizes.begin(), it, it + 1);
    }
    std::vector<Mode> modes;
    for (const auto& [w, h] : sizes)
        for (const Format f : kFormats) modes.push_back({w, h, f, kInterval30});
    return modes;
}

bool ParseType(const AM_MEDIA_TYPE* mt, Mode& out) {
    if (!mt || mt->majortype != MEDIATYPE_Video || mt->formattype != FORMAT_VideoInfo || !mt->pbFormat ||
        mt->cbFormat < sizeof(VIDEOINFOHEADER))
        return false;
    const auto* info = reinterpret_cast<const VIDEOINFOHEADER*>(mt->pbFormat);
    const int width = info->bmiHeader.biWidth, height = std::abs(info->bmiHeader.biHeight);
    for (const Format f : kFormats) {
        if (mt->subtype != Subtype(f)) continue;
        if (width < 16 || height < 16 || width > 1920 || height > 1080 || (width & 1) || (height & 1)) return false;
        out = {width, height, f, info->AvgTimePerFrame > 0 ? std::clamp(info->AvgTimePerFrame, kInterval60, kInterval5) : kInterval30};
        return true;
    }
    return false;
}

// ---------------------------------------------------------------- COM objects

template <class Interface>
class EnumBase : public Interface {
public:
    EnumBase() { ++g_objects; }
    virtual ~EnumBase() { --g_objects; }
    STDMETHODIMP QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        if (iid == IID_IUnknown || iid == __uuidof(Interface)) {
            *out = static_cast<Interface*>(this);
            AddRef();
            return S_OK;
        }
        *out = nullptr;
        return E_NOINTERFACE;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return ++refs_; }
    STDMETHODIMP_(ULONG) Release() override {
        const long left = --refs_;
        if (!left) delete this;
        return left;
    }

private:
    std::atomic<long> refs_{1};
};

class EnumTypes final : public EnumBase<IEnumMediaTypes> {
public:
    explicit EnumTypes(std::vector<Mode> modes, size_t at = 0) : modes_(std::move(modes)), at_(at) {}
    STDMETHODIMP Next(ULONG count, AM_MEDIA_TYPE** out, ULONG* fetched) override {
        if (!out || (count > 1 && !fetched)) return E_POINTER;
        ULONG done = 0;
        for (; done < count && at_ < modes_.size(); ++done, ++at_)
            if (FAILED(NewType(modes_[at_], &out[done]))) break;
        if (fetched) *fetched = done;
        return done == count ? S_OK : S_FALSE;
    }
    STDMETHODIMP Skip(ULONG count) override {
        at_ = std::min(modes_.size(), at_ + count);
        return at_ < modes_.size() ? S_OK : S_FALSE;
    }
    STDMETHODIMP Reset() override {
        at_ = 0;
        return S_OK;
    }
    STDMETHODIMP Clone(IEnumMediaTypes** out) override {
        if (!out) return E_POINTER;
        *out = new (std::nothrow) EnumTypes(modes_, at_);
        return *out ? S_OK : E_OUTOFMEMORY;
    }

private:
    std::vector<Mode> modes_;
    size_t at_;
};

class EnumOnePin final : public EnumBase<IEnumPins> {
public:
    explicit EnumOnePin(IPin* pin, bool done = false) : pin_(pin), done_(done) { pin_->AddRef(); }
    ~EnumOnePin() override { pin_->Release(); }
    STDMETHODIMP Next(ULONG count, IPin** out, ULONG* fetched) override {
        if (!out || (count > 1 && !fetched)) return E_POINTER;
        const ULONG n = !done_ && count > 0 ? 1 : 0;
        if (n) {
            *out = pin_;
            pin_->AddRef();
            done_ = true;
        }
        if (fetched) *fetched = n;
        return n == count ? S_OK : S_FALSE;
    }
    STDMETHODIMP Skip(ULONG count) override {
        const bool enough = count == 0 || (count == 1 && !done_);
        if (count) done_ = true;
        return enough ? S_OK : S_FALSE;
    }
    STDMETHODIMP Reset() override {
        done_ = false;
        return S_OK;
    }
    STDMETHODIMP Clone(IEnumPins** out) override {
        if (!out) return E_POINTER;
        *out = new (std::nothrow) EnumOnePin(pin_, done_);
        return *out ? S_OK : E_OUTOFMEMORY;
    }

private:
    IPin* pin_;
    bool done_;
};

/// The whole camera: the filter and its single capture pin share one lifetime and one lock.
class Camera final : public IBaseFilter {
    class Pin final : public IPin, public IAMStreamConfig, public IKsPropertySet {
    public:
        explicit Pin(Camera& owner) : owner_(owner) {}

        STDMETHODIMP QueryInterface(REFIID iid, void** out) override {
            if (!out) return E_POINTER;
            if (iid == IID_IUnknown || iid == IID_IPin) *out = static_cast<IPin*>(this);
            else if (iid == IID_IAMStreamConfig) *out = static_cast<IAMStreamConfig*>(this);
            else if (iid == __uuidof(IKsPropertySet)) *out = static_cast<IKsPropertySet*>(this);
            else {
                *out = nullptr;
                return E_NOINTERFACE;
            }
            AddRef();
            return S_OK;
        }
        STDMETHODIMP_(ULONG) AddRef() override { return owner_.AddRef(); }
        STDMETHODIMP_(ULONG) Release() override { return owner_.Release(); }

        // IPin
        STDMETHODIMP Connect(IPin* receiver, const AM_MEDIA_TYPE* wanted) override { return owner_.Connect(receiver, wanted); }
        STDMETHODIMP ReceiveConnection(IPin*, const AM_MEDIA_TYPE*) override { return E_UNEXPECTED; }
        STDMETHODIMP Disconnect() override { return owner_.Disconnect(); }
        STDMETHODIMP ConnectedTo(IPin** out) override {
            if (!out) return E_POINTER;
            std::lock_guard lock(owner_.lock_);
            *out = owner_.peer_;
            if (!*out) return VFW_E_NOT_CONNECTED;
            (*out)->AddRef();
            return S_OK;
        }
        STDMETHODIMP ConnectionMediaType(AM_MEDIA_TYPE* out) override {
            if (!out) return E_POINTER;
            std::lock_guard lock(owner_.lock_);
            if (!owner_.peer_) {
                *out = {};
                return VFW_E_NOT_CONNECTED;
            }
            return FillType(owner_.mode_, out);
        }
        STDMETHODIMP QueryPinInfo(PIN_INFO* out) override {
            if (!out) return E_POINTER;
            out->pFilter = &owner_;
            owner_.AddRef();
            out->dir = PINDIR_OUTPUT;
            wcscpy_s(out->achName, L"Capture");
            return S_OK;
        }
        STDMETHODIMP QueryDirection(PIN_DIRECTION* out) override {
            if (!out) return E_POINTER;
            *out = PINDIR_OUTPUT;
            return S_OK;
        }
        STDMETHODIMP QueryId(LPWSTR* out) override {
            if (!out) return E_POINTER;
            *out = static_cast<LPWSTR>(CoTaskMemAlloc(sizeof(L"Capture")));
            if (!*out) return E_OUTOFMEMORY;
            memcpy(*out, L"Capture", sizeof(L"Capture"));
            return S_OK;
        }
        STDMETHODIMP QueryAccept(const AM_MEDIA_TYPE* mt) override {
            Mode ignored;
            return ParseType(mt, ignored) ? S_OK : S_FALSE;
        }
        STDMETHODIMP EnumMediaTypes(IEnumMediaTypes** out) override {
            if (!out) return E_POINTER;
            *out = new (std::nothrow) EnumTypes(owner_.Offered());
            return *out ? S_OK : E_OUTOFMEMORY;
        }
        STDMETHODIMP QueryInternalConnections(IPin**, ULONG*) override { return E_NOTIMPL; }
        STDMETHODIMP EndOfStream() override { return E_UNEXPECTED; }
        STDMETHODIMP BeginFlush() override { return E_UNEXPECTED; }
        STDMETHODIMP EndFlush() override { return E_UNEXPECTED; }
        STDMETHODIMP NewSegment(REFERENCE_TIME, REFERENCE_TIME, double) override { return S_OK; }

        // IAMStreamConfig
        STDMETHODIMP SetFormat(AM_MEDIA_TYPE* mt) override {
            std::lock_guard lock(owner_.lock_);
            if (owner_.state_ != State_Stopped) return VFW_E_NOT_STOPPED;
            if (!mt) {
                owner_.fixed_ = false;
                return S_OK;
            }
            Mode mode;
            if (!ParseType(mt, mode)) return VFW_E_INVALIDMEDIATYPE;
            if (owner_.peer_ && !(mode.width == owner_.mode_.width && mode.height == owner_.mode_.height && mode.format == owner_.mode_.format))
                return VFW_E_ALREADY_CONNECTED;
            owner_.mode_ = mode;
            owner_.fixed_ = true;
            return S_OK;
        }
        STDMETHODIMP GetFormat(AM_MEDIA_TYPE** out) override {
            if (!out) return E_POINTER;
            std::lock_guard lock(owner_.lock_);
            return NewType(owner_.peer_ || owner_.fixed_ ? owner_.mode_ : Modes().front(), out);
        }
        STDMETHODIMP GetNumberOfCapabilities(int* count, int* size) override {
            if (!count || !size) return E_POINTER;
            *count = static_cast<int>(Modes().size());
            *size = sizeof(VIDEO_STREAM_CONFIG_CAPS);
            return S_OK;
        }
        STDMETHODIMP GetStreamCaps(int index, AM_MEDIA_TYPE** out, BYTE* capsOut) override {
            if (!out || !capsOut) return E_POINTER;
            const auto modes = Modes();
            if (index < 0) return E_INVALIDARG;
            if (index >= static_cast<int>(modes.size())) return S_FALSE;
            const Mode& m = modes[index];
            VIDEO_STREAM_CONFIG_CAPS caps{};
            caps.guid = FORMAT_VideoInfo;
            caps.VideoStandard = AnalogVideo_None;
            caps.InputSize = caps.MinCroppingSize = caps.MaxCroppingSize = caps.MinOutputSize = caps.MaxOutputSize = {m.width, m.height};
            caps.CropGranularityX = caps.CropGranularityY = caps.CropAlignX = caps.CropAlignY = 2;
            caps.MinFrameInterval = kInterval60;
            caps.MaxFrameInterval = kInterval5;
            caps.MinBitsPerSecond = static_cast<LONG>(ImageBytes(m) * 8 * 5);
            caps.MaxBitsPerSecond = static_cast<LONG>(std::min<int64_t>(int64_t(ImageBytes(m)) * 8 * 60, 0x7fffffff));
            memcpy(capsOut, &caps, sizeof(caps));
            return NewType(m, out);
        }

        // IKsPropertySet: tells apps this is a capture pin.
        STDMETHODIMP Set(REFGUID, DWORD, LPVOID, DWORD, LPVOID, DWORD) override { return E_NOTIMPL; }
        STDMETHODIMP Get(REFGUID set, DWORD id, LPVOID, DWORD, LPVOID data, DWORD size, DWORD* returned) override {
            if (set != AMPROPSETID_Pin) return E_PROP_SET_UNSUPPORTED;
            if (id != AMPROPERTY_PIN_CATEGORY) return E_PROP_ID_UNSUPPORTED;
            if (!data && !returned) return E_POINTER;
            if (returned) *returned = sizeof(GUID);
            if (!data) return S_OK;
            if (size < sizeof(GUID)) return E_UNEXPECTED;
            *static_cast<GUID*>(data) = PIN_CATEGORY_CAPTURE;
            return S_OK;
        }
        STDMETHODIMP QuerySupported(REFGUID set, DWORD id, DWORD* support) override {
            if (set != AMPROPSETID_Pin) return E_PROP_SET_UNSUPPORTED;
            if (id != AMPROPERTY_PIN_CATEGORY) return E_PROP_ID_UNSUPPORTED;
            if (support) *support = KSPROPERTY_SUPPORT_GET;
            return S_OK;
        }

    private:
        Camera& owner_;
    };

public:
    Camera() : pin_(*this) { ++g_objects; }

    STDMETHODIMP QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        if (iid == IID_IUnknown || iid == IID_IPersist || iid == IID_IMediaFilter || iid == IID_IBaseFilter) {
            *out = static_cast<IBaseFilter*>(this);
            AddRef();
            return S_OK;
        }
        *out = nullptr;
        return E_NOINTERFACE;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return ++refs_; }
    STDMETHODIMP_(ULONG) Release() override {
        const long left = --refs_;
        if (!left) delete this;
        return left;
    }

    STDMETHODIMP GetClassID(CLSID* out) override {
        if (!out) return E_POINTER;
        *out = CLSID_MoonCam;
        return S_OK;
    }

    // IMediaFilter
    STDMETHODIMP Stop() override {
        std::lock_guard transition(transition_);
        IMemAllocator* allocator = nullptr;
        {
            std::lock_guard lock(lock_);
            state_ = State_Stopped;
            allocator = allocator_;
            if (allocator) allocator->AddRef();
        }
        stopping_ = true;
        if (allocator) {
            allocator->Decommit(); // wakes the thread if it waits for a free sample
            allocator->Release();
        }
        if (thread_.joinable()) thread_.join();
        return S_OK;
    }
    STDMETHODIMP Pause() override {
        std::lock_guard transition(transition_);
        std::lock_guard lock(lock_);
        if (state_ == State_Stopped && input_) {
            const HRESULT hr = StartThread();
            if (FAILED(hr)) return hr;
        }
        state_ = State_Paused;
        return S_OK;
    }
    STDMETHODIMP Run(REFERENCE_TIME start) override {
        std::lock_guard transition(transition_);
        std::lock_guard lock(lock_);
        if (state_ == State_Stopped && input_) {
            const HRESULT hr = StartThread();
            if (FAILED(hr)) return hr;
        }
        start_ = start;
        state_ = State_Running;
        return S_OK;
    }
    STDMETHODIMP GetState(DWORD, FILTER_STATE* out) override {
        if (!out) return E_POINTER;
        std::lock_guard lock(lock_);
        *out = state_;
        return state_ == State_Paused ? VFW_S_CANT_CUE : S_OK; // live sources send nothing while paused
    }
    STDMETHODIMP SetSyncSource(IReferenceClock* clock) override {
        std::lock_guard lock(lock_);
        if (clock) clock->AddRef();
        if (clock_) clock_->Release();
        clock_ = clock;
        return S_OK;
    }
    STDMETHODIMP GetSyncSource(IReferenceClock** out) override {
        if (!out) return E_POINTER;
        std::lock_guard lock(lock_);
        *out = clock_;
        if (clock_) clock_->AddRef();
        return S_OK;
    }

    // IBaseFilter
    STDMETHODIMP EnumPins(IEnumPins** out) override {
        if (!out) return E_POINTER;
        *out = new (std::nothrow) EnumOnePin(&pin_);
        return *out ? S_OK : E_OUTOFMEMORY;
    }
    STDMETHODIMP FindPin(LPCWSTR id, IPin** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (!id || wcscmp(id, L"Capture") != 0) return VFW_E_NOT_FOUND;
        *out = &pin_;
        AddRef();
        return S_OK;
    }
    STDMETHODIMP QueryFilterInfo(FILTER_INFO* out) override {
        if (!out) return E_POINTER;
        std::lock_guard lock(lock_);
        wcscpy_s(out->achName, name_);
        out->pGraph = graph_;
        if (graph_) graph_->AddRef();
        return S_OK;
    }
    STDMETHODIMP JoinFilterGraph(IFilterGraph* graph, LPCWSTR name) override {
        std::lock_guard lock(lock_);
        graph_ = graph; // not counted: the graph owns the filter
        wcsncpy_s(name_, name ? name : L"MoonCam", _TRUNCATE);
        return S_OK;
    }
    STDMETHODIMP QueryVendorInfo(LPWSTR*) override { return E_NOTIMPL; }

private:
    ~Camera() {
        Stop();
        Disconnect();
        if (clock_) clock_->Release();
        --g_objects;
    }

    std::vector<Mode> Offered() {
        std::lock_guard lock(lock_);
        return fixed_ ? std::vector<Mode>{mode_} : Modes();
    }

    HRESULT Connect(IPin* receiver, const AM_MEDIA_TYPE* wanted) {
        if (!receiver) return E_POINTER;
        {
            std::lock_guard lock(lock_);
            if (peer_) return VFW_E_ALREADY_CONNECTED;
            if (state_ != State_Stopped) return VFW_E_NOT_STOPPED;
        }
        std::vector<Mode> candidates;
        Mode asked;
        if (ParseType(wanted, asked)) candidates.push_back(asked);
        else {
            for (const Mode& m : Offered())
                if (!wanted || ((wanted->majortype == GUID_NULL || wanted->majortype == MEDIATYPE_Video) &&
                                (wanted->subtype == GUID_NULL || wanted->subtype == Subtype(m.format)) &&
                                (wanted->formattype == GUID_NULL || wanted->formattype == FORMAT_VideoInfo)))
                    candidates.push_back(m);
        }
        for (const Mode& m : candidates) {
            AM_MEDIA_TYPE mt;
            HRESULT hr = FillType(m, &mt);
            if (FAILED(hr)) return hr;
            {
                // The receiver may ask about this connection from inside ReceiveConnection.
                std::lock_guard lock(lock_);
                mode_ = m;
                peer_ = receiver;
                peer_->AddRef();
            }
            hr = receiver->ReceiveConnection(&pin_, &mt);
            FreeType(mt);
            if (SUCCEEDED(hr)) {
                hr = NegotiateAllocator(receiver, m);
                if (SUCCEEDED(hr)) return S_OK;
                receiver->Disconnect();
            }
            Disconnect();
        }
        return VFW_E_NO_ACCEPTABLE_TYPES;
    }

    HRESULT NegotiateAllocator(IPin* receiver, const Mode& m) {
        IMemInputPin* input = nullptr;
        HRESULT hr = receiver->QueryInterface(IID_PPV_ARGS(&input));
        if (FAILED(hr)) return hr;
        ALLOCATOR_PROPERTIES wanted{}, actual{};
        input->GetAllocatorRequirements(&wanted);
        wanted.cBuffers = std::max(wanted.cBuffers, 3L);
        wanted.cbBuffer = std::max(wanted.cbBuffer, static_cast<long>(ImageBytes(m)));
        wanted.cbAlign = std::max(wanted.cbAlign, 1L);
        IMemAllocator* allocator = nullptr;
        for (int attempt = 0; attempt < 2; ++attempt) {
            hr = attempt == 0 ? input->GetAllocator(&allocator)
                              : CoCreateInstance(CLSID_MemoryAllocator, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&allocator));
            if (FAILED(hr)) continue;
            hr = allocator->SetProperties(&wanted, &actual);
            if (SUCCEEDED(hr) && actual.cbBuffer < static_cast<long>(ImageBytes(m))) hr = E_FAIL;
            if (SUCCEEDED(hr)) hr = input->NotifyAllocator(allocator, FALSE);
            if (SUCCEEDED(hr)) break;
            allocator->Release();
            allocator = nullptr;
        }
        if (FAILED(hr)) {
            input->Release();
            return hr;
        }
        std::lock_guard lock(lock_);
        input_ = input;
        allocator_ = allocator;
        return S_OK;
    }

    HRESULT Disconnect() {
        std::lock_guard lock(lock_);
        if (state_ != State_Stopped) return VFW_E_NOT_STOPPED;
        if (!peer_) return S_FALSE;
        if (input_) input_->Release();
        if (allocator_) allocator_->Release();
        peer_->Release();
        input_ = nullptr;
        allocator_ = nullptr;
        peer_ = nullptr;
        return S_OK;
    }

    /// Called with lock_ held.
    HRESULT StartThread() {
        const HRESULT hr = allocator_->Commit();
        if (FAILED(hr)) return hr;
        stopping_ = false;
        input_->AddRef();
        allocator_->AddRef();
        try {
            thread_ = std::thread(&Camera::Deliver, this, input_, allocator_, mode_);
        } catch (...) {
            input_->Release();
            allocator_->Release();
            allocator_->Decommit();
            return E_OUTOFMEMORY;
        }
        return S_OK;
    }

    /// Sends the newest picture as soon as it arrives, never faster than the app asked, and repeats the last one
    /// when none comes, so the app never sees the camera stall.
    void Deliver(IMemInputPin* input, IMemAllocator* allocator, Mode mode) {
        CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);
        {
            SharedVideo video;
            Picture picture;
            std::vector<uint8_t> fitted;
            bool showingPlaceholder = false, first = true;
            LARGE_INTEGER frequency, last{};
            QueryPerformanceFrequency(&frequency);
            const double intervalMs = mode.interval / 10000.0;
            REFERENCE_TIME previousEnd = 0;

            while (!stopping_) {
                REFERENCE_TIME start = 0;
                IReferenceClock* clock = nullptr;
                bool running;
                {
                    std::lock_guard lock(lock_);
                    running = state_ == State_Running;
                    start = start_;
                    if (running && clock_) (clock = clock_)->AddRef();
                }
                LARGE_INTEGER now;
                QueryPerformanceCounter(&now);
                const double elapsed = (now.QuadPart - last.QuadPart) * 1000.0 / frequency.QuadPart;
                const bool fresh = video.HasNewer() && video.IsLive();
                if (!running || !(first || (fresh && elapsed >= intervalMs * 0.7) || elapsed >= intervalMs * 1.6)) {
                    if (clock) clock->Release();
                    Sleep(running ? 2 : 10);
                    continue;
                }
                last = now;
                video.Beat();

                if (video.Read(picture)) {
                    Fit(picture, mode.width, mode.height, fitted);
                    showingPlaceholder = false;
                } else if (!video.IsLive() && !showingPlaceholder) {
                    Placeholder(mode.width, mode.height, fitted);
                    showingPlaceholder = true;
                }
                if (fitted.empty()) Placeholder(mode.width, mode.height, fitted);

                IMediaSample* sample = nullptr;
                if (FAILED(allocator->GetBuffer(&sample, nullptr, nullptr, 0))) {
                    if (clock) clock->Release();
                    if (!stopping_) Sleep(5);
                    continue;
                }
                BYTE* data = nullptr;
                if (SUCCEEDED(sample->GetPointer(&data)) && sample->GetSize() >= static_cast<long>(ImageBytes(mode))) {
                    Pack(fitted, mode.width, mode.height, mode.format, data);
                    sample->SetActualDataLength(ImageBytes(mode));
                    REFERENCE_TIME time = previousEnd;
                    if (clock && SUCCEEDED(clock->GetTime(&time))) time -= start;
                    time = std::max<REFERENCE_TIME>(time, previousEnd);
                    REFERENCE_TIME end = time + 1; // the next picture may arrive at any moment
                    previousEnd = end;
                    end = time + mode.interval;
                    sample->SetTime(&time, &end);
                    sample->SetSyncPoint(TRUE);
                    sample->SetDiscontinuity(first);
                    sample->SetPreroll(FALSE);
                    input->Receive(sample);
                    first = false;
                }
                sample->Release();
                if (clock) clock->Release();
            }
        }
        input->Release();
        allocator->Release();
        CoUninitialize();
    }

    std::atomic<long> refs_{1};
    std::mutex transition_; // one Run/Pause/Stop at a time; lock_ alone cannot be held while joining the thread
    std::mutex lock_;
    Pin pin_;
    FILTER_STATE state_ = State_Stopped;
    IFilterGraph* graph_ = nullptr;
    IReferenceClock* clock_ = nullptr;
    wchar_t name_[MAX_FILTER_NAME] = L"MoonCam";
    IPin* peer_ = nullptr;
    IMemInputPin* input_ = nullptr;
    IMemAllocator* allocator_ = nullptr;
    Mode mode_{1280, 720, Format::Nv12, kInterval30};
    bool fixed_ = false; // the app chose a format with SetFormat
    REFERENCE_TIME start_ = 0;
    std::thread thread_;
    std::atomic<bool> stopping_{false};
};

class Factory final : public IClassFactory {
public:
    STDMETHODIMP QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        if (iid == IID_IUnknown || iid == IID_IClassFactory) {
            *out = static_cast<IClassFactory*>(this);
            return S_OK;
        }
        *out = nullptr;
        return E_NOINTERFACE;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return 2; } // static object
    STDMETHODIMP_(ULONG) Release() override { return 1; }
    STDMETHODIMP CreateInstance(IUnknown* outer, REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (outer) return CLASS_E_NOAGGREGATION;
        auto* camera = new (std::nothrow) Camera();
        if (!camera) return E_OUTOFMEMORY;
        const HRESULT hr = camera->QueryInterface(iid, out);
        camera->Release();
        return hr;
    }
    STDMETHODIMP LockServer(BOOL lock) override {
        lock ? ++g_objects : --g_objects;
        return S_OK;
    }
} g_factory;

} // namespace

STDAPI DllGetClassObject(REFCLSID clsid, REFIID iid, void** out) {
    if (!out) return E_POINTER;
    *out = nullptr;
    return clsid == CLSID_MoonCam ? g_factory.QueryInterface(iid, out) : CLASS_E_CLASSNOTAVAILABLE;
}

STDAPI DllCanUnloadNow() { return g_objects == 0 ? S_OK : S_FALSE; }

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, void*) {
    if (reason == DLL_PROCESS_ATTACH) DisableThreadLibraryCalls(module);
    return TRUE;
}
