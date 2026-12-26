#include "apo_interfaces.h"
#include "eq_shared_state.h"
#include "biquad_dsp.h"

#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <cwchar>
#include <new>

// ============================================================================
// PixelBar Windows Audio Processing Object (sAPO / EFX)
//
// Deployed to: C:\ProgramData\PixelBar\PixelBarApo.dll
// Reads live EQ settings from: C:\ProgramData\PixelBar\eq-state.bin
// Writes non-RT heartbeat telemetry to: C:\ProgramData\PixelBar\apo-status.json
// Writes non-RT lifecycle trace to: C:\ProgramData\PixelBar\apo-trace.log
// ============================================================================

static constexpr wchar_t kStateFilePath[]  = L"C:\\ProgramData\\PixelBar\\eq-state.bin";
static constexpr wchar_t kStatusFilePath[] = L"C:\\ProgramData\\PixelBar\\apo-status.json";
static constexpr wchar_t kTraceFilePath[]  = L"C:\\ProgramData\\PixelBar\\apo-trace.log";

// Standard Microsoft APOInitSystemEffects2 structure GUID:
// {DC12A687-737F-4CF2-886B-D2695271F113} (from audioenginebaseapo.h)
static const GUID GUID_APOInitSystemEffects2 = {
    0xDC12A687, 0x737F, 0x4CF2, { 0x88, 0x6B, 0xD2, 0x69, 0x52, 0x71, 0xF1, 0x13 }
};

static std::atomic<long> g_dllRefCount{0};
static HMODULE g_hModule = nullptr;

// Non-RT diagnostic trace helper (NEVER called from APOProcess)
static void TraceLog(const char* fmt, ...) {
    char msg[512];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(msg, sizeof(msg) - 2, fmt, ap);
    va_end(ap);
    if (n <= 0) return;

    char line[560];
    const int len = std::snprintf(line, sizeof(line), "[pid=%lu t=%llu] %s\r\n",
        static_cast<unsigned long>(GetCurrentProcessId()),
        static_cast<unsigned long long>(GetTickCount64()),
        msg);
    if (len <= 0) return;

    HANDLE hFile = CreateFileW(
        kTraceFilePath,
        FILE_APPEND_DATA,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr,
        OPEN_ALWAYS,
        FILE_ATTRIBUTE_NORMAL,
        nullptr);
    if (hFile != INVALID_HANDLE_VALUE) {
        DWORD written = 0;
        WriteFile(hFile, line, static_cast<DWORD>(len), &written, nullptr);
        CloseHandle(hFile);
    }
}

// ============================================================================
// Self-contained IEEE Float32 IAudioMediaType for S_FALSE format negotiation
// (e.g., when USB Audio endpoint requests 16-bit/24-bit int PCM on EFX)
// ============================================================================

class FloatAudioMediaType final : public IAudioMediaType {
public:
    FloatAudioMediaType(uint32_t channels, uint32_t sampleRate, DWORD channelMask) {
        std::memset(&_wfx, 0, sizeof(_wfx));
        _wfx.Format.wFormatTag = WAVE_FORMAT_EXTENSIBLE;
        _wfx.Format.nChannels = static_cast<WORD>(channels);
        _wfx.Format.nSamplesPerSec = sampleRate;
        _wfx.Format.wBitsPerSample = 32;
        _wfx.Format.nBlockAlign = static_cast<WORD>(channels * 4);
        _wfx.Format.nAvgBytesPerSec = sampleRate * channels * 4;
        _wfx.Format.cbSize = 22;
        _wfx.Samples.wValidBitsPerSample = 32;
        _wfx.dwChannelMask = channelMask != 0 ? channelMask : (channels == 1 ? SPEAKER_FRONT_CENTER : (SPEAKER_FRONT_LEFT | SPEAKER_FRONT_RIGHT));
        _wfx.SubFormat = PIXELBAR_SUBTYPE_IEEE_FLOAT;
    }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_IAudioMediaType)) {
            *ppv = static_cast<IAudioMediaType*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }

    ULONG STDMETHODCALLTYPE AddRef() override {
        return static_cast<ULONG>(_ref.fetch_add(1, std::memory_order_relaxed) + 1);
    }

    ULONG STDMETHODCALLTYPE Release() override {
        const long next = _ref.fetch_sub(1, std::memory_order_acq_rel) - 1;
        if (next == 0) delete this;
        return static_cast<ULONG>(next);
    }

    HRESULT STDMETHODCALLTYPE IsCompressedFormat(BOOL* pfCompressed) override {
        if (!pfCompressed) return E_POINTER;
        *pfCompressed = FALSE;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE IsEqual(IAudioMediaType* other, DWORD* pdwFlags) override {
        if (!other || !pdwFlags) return E_POINTER;
        *pdwFlags = 0;
        UNCOMPRESSEDAUDIOFORMAT o{};
        if (SUCCEEDED(other->GetUncompressedAudioFormat(&o))) {
            if (IsEqualGUID(o.guidFormatType, PIXELBAR_SUBTYPE_IEEE_FLOAT) &&
                o.dwSamplesPerFrame == _wfx.Format.nChannels &&
                o.dwBytesPerSampleContainer == 4 &&
                o.dwValidBitsPerSample == 32 &&
                std::fabs(o.fFramesPerSecond - static_cast<float>(_wfx.Format.nSamplesPerSec)) < 1.0f) {
                *pdwFlags = 1; // AUDIOMEDIATYPE_EQUAL_FORMAT_TYPES
            }
        }
        return S_OK;
    }

    const WAVEFORMATEX* STDMETHODCALLTYPE GetAudioFormat() override {
        return reinterpret_cast<const WAVEFORMATEX*>(&_wfx);
    }

    HRESULT STDMETHODCALLTYPE GetUncompressedAudioFormat(UNCOMPRESSEDAUDIOFORMAT* pFmt) override {
        if (!pFmt) return E_POINTER;
        pFmt->guidFormatType = PIXELBAR_SUBTYPE_IEEE_FLOAT;
        pFmt->dwSamplesPerFrame = _wfx.Format.nChannels;
        pFmt->dwBytesPerSampleContainer = 4;
        pFmt->dwValidBitsPerSample = 32;
        pFmt->fFramesPerSecond = static_cast<float>(_wfx.Format.nSamplesPerSec);
        pFmt->dwChannelMask = _wfx.dwChannelMask;
        return S_OK;
    }

private:
    std::atomic<long>    _ref{1};
    WAVEFORMATEXTENSIBLE _wfx{};
};

struct ExtractedFormat {
    bool     valid = false;
    bool     isFloat32 = false;
    uint32_t channels = 0;
    double   sampleRate = 0.0;
    DWORD    channelMask = 0;
    uint32_t bits = 0;
};

static ExtractedFormat InspectFormat(IAudioMediaType* pType) {
    ExtractedFormat res{};
    if (!pType) return res;

    BOOL compressed = TRUE;
    if (FAILED(pType->IsCompressedFormat(&compressed)) || compressed) return res;

    UNCOMPRESSEDAUDIOFORMAT ufmt{};
    if (SUCCEEDED(pType->GetUncompressedAudioFormat(&ufmt))) {
        if (ufmt.dwSamplesPerFrame >= 1 && ufmt.dwSamplesPerFrame <= PB_MAX_CHANNELS &&
            ufmt.fFramesPerSecond >= 8000.0f && ufmt.fFramesPerSecond <= 384000.0f) {
            res.valid = true;
            res.channels = ufmt.dwSamplesPerFrame;
            res.sampleRate = static_cast<double>(ufmt.fFramesPerSecond);
            res.channelMask = ufmt.dwChannelMask;
            res.bits = ufmt.dwValidBitsPerSample;
            res.isFloat32 = IsEqualGUID(ufmt.guidFormatType, PIXELBAR_SUBTYPE_IEEE_FLOAT) &&
                            ufmt.dwBytesPerSampleContainer == 4 &&
                            ufmt.dwValidBitsPerSample == 32;
            return res;
        }
    }

    const WAVEFORMATEX* wfx = pType->GetAudioFormat();
    if (!wfx) return res;

    if (wfx->nChannels < 1 || wfx->nChannels > PB_MAX_CHANNELS) return res;
    if (wfx->nSamplesPerSec < 8000 || wfx->nSamplesPerSec > 384000) return res;

    res.valid = true;
    res.channels = wfx->nChannels;
    res.sampleRate = static_cast<double>(wfx->nSamplesPerSec);
    res.bits = wfx->wBitsPerSample;

    if (wfx->wFormatTag == WAVE_FORMAT_IEEE_FLOAT && wfx->wBitsPerSample == 32) {
        res.isFloat32 = true;
    } else if (wfx->wFormatTag == WAVE_FORMAT_EXTENSIBLE && wfx->cbSize >= 22) {
        const auto* ext = reinterpret_cast<const WAVEFORMATEXTENSIBLE*>(wfx);
        res.channelMask = ext->dwChannelMask;
        if (IsEqualGUID(ext->SubFormat, PIXELBAR_SUBTYPE_IEEE_FLOAT) && wfx->wBitsPerSample == 32) {
            res.isFloat32 = true;
        }
    }
    return res;
}

// Non-delegating IUnknown for COM Aggregation (required by Windows audiodg.exe!)
struct INonDelegatingUnknown {
    virtual HRESULT STDMETHODCALLTYPE NDQueryInterface(REFIID riid, void** ppvObject) = 0;
    virtual ULONG STDMETHODCALLTYPE NDAddRef() = 0;
    virtual ULONG STDMETHODCALLTYPE NDRelease() = 0;
};

class PixelBarEqApo final
    : public IAudioProcessingObject
    , public IAudioProcessingObjectRT
    , public IAudioProcessingObjectConfiguration
    , public IAudioSystemEffects2
    , public INonDelegatingUnknown
{
public:
    explicit PixelBarEqApo(IUnknown* pUnkOuter)
        : _pUnkOuter(pUnkOuter)
    {
        g_dllRefCount.fetch_add(1, std::memory_order_relaxed);
        InitializeCriticalSection(&_configCs);
        _stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        TraceLog("PixelBarEqApo created aggregated=%d", pUnkOuter != nullptr ? 1 : 0);
    }

    ~PixelBarEqApo() {
        StopWatcher();
        if (_stopEvent) CloseHandle(_stopEvent);
        DeleteCriticalSection(&_configCs);
        g_dllRefCount.fetch_sub(1, std::memory_order_relaxed);
        TraceLog("PixelBarEqApo destroyed");
    }

    // ---- Non-Delegating IUnknown (COM Aggregation inner object) ----
    HRESULT STDMETHODCALLTYPE NDQueryInterface(REFIID riid, void** ppvObject) override {
        if (!ppvObject) return E_POINTER;
        *ppvObject = nullptr;

        if (IsEqualIID(riid, IID_IUnknown)) {
            *ppvObject = static_cast<INonDelegatingUnknown*>(this);
            NDAddRef();
            return S_OK;
        }

        if (IsEqualIID(riid, IID_IAudioProcessingObject)) {
            *ppvObject = static_cast<IAudioProcessingObject*>(this);
        } else if (IsEqualIID(riid, IID_IAudioProcessingObjectRT)) {
            *ppvObject = static_cast<IAudioProcessingObjectRT*>(this);
        } else if (IsEqualIID(riid, IID_IAudioProcessingObjectConfiguration)) {
            *ppvObject = static_cast<IAudioProcessingObjectConfiguration*>(this);
        } else if (IsEqualIID(riid, IID_IAudioSystemEffects)) {
            *ppvObject = static_cast<IAudioSystemEffects*>(this);
        } else if (IsEqualIID(riid, IID_IAudioSystemEffects2)) {
            *ppvObject = static_cast<IAudioSystemEffects2*>(this);
        } else {
            return E_NOINTERFACE;
        }

        // Non-IUnknown interfaces delegate AddRef to controlling outer unknown when aggregated
        if (_pUnkOuter) _pUnkOuter->AddRef();
        else NDAddRef();
        return S_OK;
    }

    ULONG STDMETHODCALLTYPE NDAddRef() override {
        return static_cast<ULONG>(_refCount.fetch_add(1, std::memory_order_relaxed) + 1);
    }

    ULONG STDMETHODCALLTYPE NDRelease() override {
        const long next = _refCount.fetch_sub(1, std::memory_order_acq_rel) - 1;
        if (next == 0) {
            delete this;
        }
        return static_cast<ULONG>(next);
    }

    // ---- Delegating IUnknown ----
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppvObject) override {
        return _pUnkOuter ? _pUnkOuter->QueryInterface(riid, ppvObject) : NDQueryInterface(riid, ppvObject);
    }

    ULONG STDMETHODCALLTYPE AddRef() override {
        return _pUnkOuter ? _pUnkOuter->AddRef() : NDAddRef();
    }

    ULONG STDMETHODCALLTYPE Release() override {
        return _pUnkOuter ? _pUnkOuter->Release() : NDRelease();
    }

    // ---- IAudioProcessingObject ----
    HRESULT STDMETHODCALLTYPE Reset() override {
        _dsp.ResetStates();
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE GetLatency(HNSTIME* pTime) override {
        if (!pTime) return E_POINTER;
        *pTime = 0;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE GetRegistrationProperties(APO_REG_PROPERTIES** ppRegProps) override {
        if (!ppRegProps) return E_POINTER;
        *ppRegProps = nullptr;

        const UINT32 numIfaces = 5;
        const size_t totalBytes = sizeof(APO_REG_PROPERTIES) + (numIfaces - 1) * sizeof(IID);
        auto* props = static_cast<APO_REG_PROPERTIES*>(CoTaskMemAlloc(totalBytes));
        if (!props) return E_OUTOFMEMORY;

        std::memset(props, 0, totalBytes);
        props->clsid = CLSID_PixelBarEqApo;
        props->Flags = static_cast<APO_FLAG>(
            APO_FLAG_INPLACE |
            APO_FLAG_SAMPLESPERFRAME_MUST_MATCH |
            APO_FLAG_FRAMESPERSECOND_MUST_MATCH |
            APO_FLAG_BITSPERSAMPLE_MUST_MATCH);
        wcsncpy(props->szFriendlyName, L"Halo PixelBar Parametric EQ APO", 255);
        wcsncpy(props->szCopyrightInfo, L"PixelBar Audio EQ Driver", 255);
        props->u32MajorVersion = 1;
        props->u32MinorVersion = 0;
        props->u32MinInputConnections = 1;
        props->u32MaxInputConnections = 1;
        props->u32MinOutputConnections = 1;
        props->u32MaxOutputConnections = 1;
        props->u32MaxInstances = 0xFFFFFFFFu;
        props->u32NumAPOInterfaces = numIfaces;
        props->iidAPOInterfaceList[0] = IID_IAudioProcessingObject;
        props->iidAPOInterfaceList[1] = IID_IAudioProcessingObjectRT;
        props->iidAPOInterfaceList[2] = IID_IAudioProcessingObjectConfiguration;
        props->iidAPOInterfaceList[3] = IID_IAudioSystemEffects;
        props->iidAPOInterfaceList[4] = IID_IAudioSystemEffects2;

        *ppRegProps = props;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE Initialize(UINT32 cbDataSize, BYTE* pbyData) override {
        EnterCriticalSection(&_configCs);
        if (_initialized) {
            LeaveCriticalSection(&_configCs);
            return APOERR_ALREADY_INITIALIZED;
        }

        // Note: APOInitBaseStruct.clsid identifies the Windows init structure schema
        // (APOInitSystemEffects / APOInitSystemEffects2 / APOInitSystemEffects3), NOT CLSID_PixelBarEqApo.
        if (pbyData != nullptr && cbDataSize >= sizeof(APOInitSystemEffects2)) {
            const auto* init2 = reinterpret_cast<const APOInitSystemEffects2*>(pbyData);
            if (IsEqualGUID(init2->APOInit.clsid, GUID_APOInitSystemEffects2)) {
                _discoveryOnly = (init2->InitializeForDiscoveryOnly != FALSE);
            }
        }

        _initialized = true;
        TryReloadStateFile();
        TraceLog("Initialize ok cb=%u discoveryOnly=%d", cbDataSize, _discoveryOnly ? 1 : 0);
        LeaveCriticalSection(&_configCs);
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE IsInputFormatSupported(
        IAudioMediaType* pOppositeFormat,
        IAudioMediaType* pRequestedInputFormat,
        IAudioMediaType** ppSupportedInputFormat) override
    {
        return NegotiateFormat("IsInputFormatSupported", pOppositeFormat, pRequestedInputFormat, ppSupportedInputFormat);
    }

    HRESULT STDMETHODCALLTYPE IsOutputFormatSupported(
        IAudioMediaType* pOppositeFormat,
        IAudioMediaType* pRequestedOutputFormat,
        IAudioMediaType** ppSupportedOutputFormat) override
    {
        return NegotiateFormat("IsOutputFormatSupported", pOppositeFormat, pRequestedOutputFormat, ppSupportedOutputFormat);
    }

    HRESULT STDMETHODCALLTYPE GetInputChannelCount(UINT32* pu32ChannelCount) override {
        if (!pu32ChannelCount) return E_POINTER;
        if (!_locked) return APOERR_NOT_INITIALIZED;
        *pu32ChannelCount = _channels;
        return S_OK;
    }

    // ---- IAudioProcessingObjectConfiguration ----
    HRESULT STDMETHODCALLTYPE LockForProcess(
        UINT32 u32NumInputConnections,
        APO_CONNECTION_DESCRIPTOR** ppInputConnections,
        UINT32 u32NumOutputConnections,
        APO_CONNECTION_DESCRIPTOR** ppOutputConnections) override
    {
        if (u32NumInputConnections != 1 || u32NumOutputConnections != 1)
            return APOERR_NUM_CONNECTIONS_INVALID;
        if (!ppInputConnections || !ppOutputConnections || !ppInputConnections[0] || !ppOutputConnections[0])
            return E_POINTER;

        EnterCriticalSection(&_configCs);
        if (_locked) {
            LeaveCriticalSection(&_configCs);
            return APOERR_APO_LOCKED;
        }

        const ExtractedFormat inFmt = InspectFormat(ppInputConnections[0]->pFormat);
        const ExtractedFormat outFmt = InspectFormat(ppOutputConnections[0]->pFormat);
        if (!inFmt.valid || !inFmt.isFloat32 || !outFmt.valid || !outFmt.isFloat32 ||
            inFmt.channels != outFmt.channels || std::fabs(inFmt.sampleRate - outFmt.sampleRate) > 1.0) {
            TraceLog("LockForProcess REJECT in(f32=%d ch=%u sr=%.0f) out(f32=%d ch=%u sr=%.0f)",
                inFmt.isFloat32 ? 1 : 0, inFmt.channels, inFmt.sampleRate,
                outFmt.isFloat32 ? 1 : 0, outFmt.channels, outFmt.sampleRate);
            LeaveCriticalSection(&_configCs);
            return APOERR_INVALID_CONNECTION_FORMAT;
        }

        _channels = inFmt.channels;
        _sampleRate = inFmt.sampleRate;
        _dsp.ConfigureFormat(_sampleRate, _channels);
        TryReloadStateFile();
        _locked = true;
        WriteHeartbeat();
        StartWatcher();
        TraceLog("LockForProcess OK ch=%u sr=%.0f rev=%u", _channels, _sampleRate, _dsp.ActiveRevision());
        LeaveCriticalSection(&_configCs);
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE UnlockForProcess() override {
        EnterCriticalSection(&_configCs);
        if (!_locked) {
            LeaveCriticalSection(&_configCs);
            return APOERR_ALREADY_UNLOCKED;
        }
        _locked = false;
        StopWatcher();
        TraceLog("UnlockForProcess OK frames=%llu", static_cast<unsigned long long>(_framesProcessed.load()));
        LeaveCriticalSection(&_configCs);
        return S_OK;
    }

    // ---- IAudioProcessingObjectRT (real-time audio thread) ----
    void STDMETHODCALLTYPE APOProcess(
        UINT32 u32NumInputConnections,
        APO_CONNECTION_PROPERTY** ppInputConnections,
        UINT32 u32NumOutputConnections,
        APO_CONNECTION_PROPERTY** ppOutputConnections) override
    {
        if (u32NumInputConnections < 1 || u32NumOutputConnections < 1 ||
            !ppInputConnections || !ppOutputConnections ||
            !ppInputConnections[0] || !ppOutputConnections[0]) {
            return;
        }

        const APO_CONNECTION_PROPERTY* inConn = ppInputConnections[0];
        APO_CONNECTION_PROPERTY* outConn = ppOutputConnections[0];

        const uint32_t frames = inConn->u32ValidFrameCount;
        outConn->u32ValidFrameCount = frames;

        if (inConn->u32BufferFlags == BUFFER_SILENT || frames == 0) {
            outConn->u32BufferFlags = BUFFER_SILENT;
            return;
        }

        if (inConn->u32BufferFlags != BUFFER_VALID || !inConn->pBuffer || !outConn->pBuffer) {
            outConn->u32BufferFlags = inConn->u32BufferFlags;
            return;
        }

        const auto* inPtr = reinterpret_cast<const float*>(inConn->pBuffer);
        auto* outPtr = reinterpret_cast<float*>(outConn->pBuffer);

        _dsp.ProcessInterleaved(inPtr, outPtr, frames, _channels);
        outConn->u32BufferFlags = BUFFER_VALID;
        _framesProcessed.fetch_add(frames, std::memory_order_relaxed);
    }

    UINT32 STDMETHODCALLTYPE CalcInputFrames(UINT32 u32OutputFrameCount) override {
        return u32OutputFrameCount;
    }

    UINT32 STDMETHODCALLTYPE CalcOutputFrames(UINT32 u32InputFrameCount) override {
        return u32InputFrameCount;
    }

    // ---- IAudioSystemEffects2 ----
    HRESULT STDMETHODCALLTYPE GetEffectsList(LPGUID* ppEffectsIds, UINT* pcEffects, HANDLE /*Event*/) override {
        if (!ppEffectsIds || !pcEffects) return E_POINTER;
        auto* guids = static_cast<GUID*>(CoTaskMemAlloc(sizeof(GUID)));
        if (!guids) return E_OUTOFMEMORY;
        guids[0] = PIXELBAR_AUDIO_EFFECT_EQUALIZER;
        *ppEffectsIds = guids;
        *pcEffects = 1;
        return S_OK;
    }

private:
    HRESULT NegotiateFormat(
        const char* tag,
        IAudioMediaType* pOpposite,
        IAudioMediaType* pRequested,
        IAudioMediaType** ppSupported)
    {
        if (!pRequested) return E_POINTER;
        if (ppSupported) *ppSupported = nullptr;

        const ExtractedFormat req = InspectFormat(pRequested);
        const ExtractedFormat opp = InspectFormat(pOpposite);

        if (!req.valid) {
            TraceLog("%s -> APOERR_FORMAT_NOT_SUPPORTED (invalid/compressed)", tag);
            return APOERR_FORMAT_NOT_SUPPORTED;
        }

        // Exact match: requested is IEEE float32 and matches opposite (if opposite was provided)
        const bool oppMatches = !opp.valid ||
            (opp.isFloat32 && opp.channels == req.channels && std::fabs(opp.sampleRate - req.sampleRate) <= 1.0);

        if (req.isFloat32 && oppMatches) {
            if (ppSupported) {
                pRequested->AddRef();
                *ppSupported = pRequested;
            }
            TraceLog("%s -> S_OK (f32 ch=%u sr=%.0f)", tag, req.channels, req.sampleRate);
            return S_OK;
        }

        // Format conversion hint: suggest IEEE float32 matching opposite (preferred) or requested rate/channels
        if (ppSupported) {
            if (opp.valid && opp.isFloat32 && pOpposite) {
                pOpposite->AddRef();
                *ppSupported = pOpposite;
                TraceLog("%s -> S_FALSE suggest opposite f32 (ch=%u sr=%.0f) for req(bits=%u f32=%d)",
                    tag, opp.channels, opp.sampleRate, req.bits, req.isFloat32 ? 1 : 0);
                return S_FALSE;
            }

            const uint32_t targetCh = opp.valid ? opp.channels : req.channels;
            const uint32_t targetSr = static_cast<uint32_t>(opp.valid ? opp.sampleRate : req.sampleRate);
            const DWORD targetMask = opp.valid ? opp.channelMask : req.channelMask;
            auto* suggested = new (std::nothrow) FloatAudioMediaType(targetCh, targetSr, targetMask);
            if (!suggested) return E_OUTOFMEMORY;
            *ppSupported = suggested;
            TraceLog("%s -> S_FALSE suggest new f32 (ch=%u sr=%u) for req(bits=%u f32=%d)",
                tag, targetCh, targetSr, req.bits, req.isFloat32 ? 1 : 0);
            return S_FALSE;
        }

        return APOERR_FORMAT_NOT_SUPPORTED;
    }

    bool TryReloadStateFile() {
        WIN32_FILE_ATTRIBUTE_DATA attrs{};
        if (!GetFileAttributesExW(kStateFilePath, GetFileExInfoStandard, &attrs)) {
            return false;
        }

        const uint64_t mtime = (static_cast<uint64_t>(attrs.ftLastWriteTime.dwHighDateTime) << 32) |
                               attrs.ftLastWriteTime.dwLowDateTime;
        if (mtime == _lastFileWriteTime && attrs.nFileSizeLow == sizeof(PixelBarEqStateBlob)) {
            return false;
        }

        HANDLE hFile = CreateFileW(
            kStateFilePath,
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            nullptr,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            nullptr);
        if (hFile == INVALID_HANDLE_VALUE) return false;

        PixelBarEqStateBlob blob{};
        DWORD bytesRead = 0;
        const BOOL ok = ReadFile(hFile, &blob, sizeof(blob), &bytesRead, nullptr);
        CloseHandle(hFile);

        if (ok && bytesRead == sizeof(blob) && PixelBarValidateState(blob)) {
            _lastFileWriteTime = mtime;
            _dsp.UpdateState(blob);
            return true;
        }
        return false;
    }

    void WriteHeartbeat() {
        char buf[256];
        const unsigned long long frames = _framesProcessed.load(std::memory_order_relaxed);
        const int len = std::snprintf(
            buf, sizeof(buf),
            "{\"active\":true,\"pid\":%lu,\"sampleRate\":%.0f,\"channels\":%u,\"revision\":%u,\"framesProcessed\":%llu,\"tickMs\":%llu}\n",
            static_cast<unsigned long>(GetCurrentProcessId()),
            _sampleRate,
            _channels,
            _dsp.ActiveRevision(),
            frames,
            static_cast<unsigned long long>(GetTickCount64()));
        if (len <= 0) return;

        HANDLE hFile = CreateFileW(
            kStatusFilePath,
            GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            nullptr,
            CREATE_ALWAYS,
            FILE_ATTRIBUTE_NORMAL,
            nullptr);
        if (hFile != INVALID_HANDLE_VALUE) {
            DWORD written = 0;
            WriteFile(hFile, buf, static_cast<DWORD>(len), &written, nullptr);
            CloseHandle(hFile);
        }
    }

    static DWORD WINAPI WatcherThreadProc(LPVOID param) {
        auto* self = static_cast<PixelBarEqApo*>(param);
        uint32_t tick = 0;
        while (WaitForSingleObject(self->_stopEvent, 50) == WAIT_TIMEOUT) {
            self->TryReloadStateFile();
            if ((tick++ % 20u) == 0u) {
                self->WriteHeartbeat();
            }
        }
        return 0;
    }

    void StartWatcher() {
        if (_watcherThread) return;
        ResetEvent(_stopEvent);
        _watcherThread = CreateThread(nullptr, 0, WatcherThreadProc, this, 0, nullptr);
    }

    void StopWatcher() {
        if (!_watcherThread) return;
        SetEvent(_stopEvent);
        WaitForSingleObject(_watcherThread, 1000);
        CloseHandle(_watcherThread);
        _watcherThread = nullptr;
    }

    IUnknown*              _pUnkOuter = nullptr;
    std::atomic<long>      _refCount{1};
    CRITICAL_SECTION       _configCs{};
    bool                   _initialized = false;
    bool                   _locked = false;
    bool                   _discoveryOnly = false;
    uint32_t               _channels = 2;
    double                 _sampleRate = 48000.0;
    uint64_t               _lastFileWriteTime = 0;
    std::atomic<uint64_t>  _framesProcessed{0};
    HANDLE                 _stopEvent = nullptr;
    HANDLE                 _watcherThread = nullptr;
    PixelBarDspEngine      _dsp;
};

// ============================================================================
// COM Class Factory
// ============================================================================

class PixelBarClassFactory final : public IClassFactory {
public:
    PixelBarClassFactory() {
        g_dllRefCount.fetch_add(1, std::memory_order_relaxed);
    }

    ~PixelBarClassFactory() {
        g_dllRefCount.fetch_sub(1, std::memory_order_relaxed);
    }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppvObject) override {
        if (!ppvObject) return E_POINTER;
        *ppvObject = nullptr;
        if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_IClassFactory)) {
            *ppvObject = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    ULONG STDMETHODCALLTYPE AddRef() override {
        return static_cast<ULONG>(_refCount.fetch_add(1, std::memory_order_relaxed) + 1);
    }

    ULONG STDMETHODCALLTYPE Release() override {
        const long next = _refCount.fetch_sub(1, std::memory_order_acq_rel) - 1;
        if (next == 0) delete this;
        return static_cast<ULONG>(next);
    }

    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppvObject) override {
        if (!ppvObject) return E_POINTER;
        *ppvObject = nullptr;

        // Per COM Aggregation rules, if pUnkOuter != nullptr, riid must be IID_IUnknown
        if (pUnkOuter != nullptr && !IsEqualIID(riid, IID_IUnknown)) {
            TraceLog("CreateInstance aggregated non-IUnknown rejected");
            return CLASS_E_NOAGGREGATION;
        }

        auto* apo = new (std::nothrow) PixelBarEqApo(pUnkOuter);
        if (!apo) return E_OUTOFMEMORY;

        const HRESULT hr = apo->NDQueryInterface(riid, ppvObject);
        apo->NDRelease();
        TraceLog("CreateInstance aggregated=%d hr=0x%08lX", pUnkOuter != nullptr ? 1 : 0, static_cast<unsigned long>(hr));
        return hr;
    }

    HRESULT STDMETHODCALLTYPE LockServer(BOOL fLock) override {
        if (fLock) g_dllRefCount.fetch_add(1, std::memory_order_relaxed);
        else g_dllRefCount.fetch_sub(1, std::memory_order_relaxed);
        return S_OK;
    }

private:
    std::atomic<long> _refCount{1};
};

// ============================================================================
// Standard COM DLL Exports + Direct C-ABI DSP Verification Exports
// ============================================================================

extern "C" {

BOOL WINAPI DllMain(HINSTANCE hinstDLL, DWORD fdwReason, LPVOID /*lpvReserved*/) {
    if (fdwReason == DLL_PROCESS_ATTACH) {
        g_hModule = hinstDLL;
        DisableThreadLibraryCalls(hinstDLL);
    }
    return TRUE;
}

HRESULT STDAPICALLTYPE DllGetClassObject(REFCLSID rclsid, REFIID riid, LPVOID* ppv) {
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (!IsEqualCLSID(rclsid, CLSID_PixelBarEqApo)) return CLASS_E_CLASSNOTAVAILABLE;

    TraceLog("DllGetClassObject matched CLSID_PixelBarEqApo");
    auto* factory = new (std::nothrow) PixelBarClassFactory();
    if (!factory) return E_OUTOFMEMORY;

    const HRESULT hr = factory->QueryInterface(riid, ppv);
    factory->Release();
    return hr;
}

HRESULT STDAPICALLTYPE DllCanUnloadNow(void) {
    return g_dllRefCount.load(std::memory_order_acquire) == 0 ? S_OK : S_FALSE;
}

void* __stdcall PixelBarDsp_Create(double sampleRate, uint32_t channels) {
    auto* engine = new (std::nothrow) PixelBarDspEngine();
    if (engine) engine->ConfigureFormat(sampleRate, channels);
    return engine;
}

void __stdcall PixelBarDsp_Destroy(void* handle) {
    delete static_cast<PixelBarDspEngine*>(handle);
}

int __stdcall PixelBarDsp_UpdateState(void* handle, const PixelBarEqStateBlob* blob) {
    if (!handle || !blob || !PixelBarValidateState(*blob)) return 0;
    static_cast<PixelBarDspEngine*>(handle)->UpdateState(*blob);
    return 1;
}

void __stdcall PixelBarDsp_ProcessInterleaved(void* handle, const float* inBuf, float* outBuf, uint32_t frames, uint32_t channels) {
    if (!handle) return;
    static_cast<PixelBarDspEngine*>(handle)->ProcessInterleaved(inBuf, outBuf, frames, channels);
}

double __stdcall PixelBarDsp_MagnitudeDb(void* handle, double freqHz) {
    if (!handle) return 0.0;
    return static_cast<PixelBarDspEngine*>(handle)->EvaluateMagnitudeDb(freqHz);
}

} // extern "C"
