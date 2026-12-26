#include "apo_interfaces.h"
#include "eq_shared_state.h"

#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <vector>

using PfnDllGetClassObject = HRESULT(STDAPICALLTYPE*)(REFCLSID, REFIID, LPVOID*);
using PfnDspCreate = void*(__stdcall*)(double, uint32_t);
using PfnDspDestroy = void(__stdcall*)(void*);
using PfnDspUpdate = int(__stdcall*)(void*, const PixelBarEqStateBlob*);
using PfnDspProcess = void(__stdcall*)(void*, const float*, float*, uint32_t, uint32_t);
using PfnDspMag = double(__stdcall*)(void*, double);

template <typename T>
static T LoadProc(HMODULE mod, const char* name) {
    return reinterpret_cast<T>(reinterpret_cast<void*>(GetProcAddress(mod, name)));
}

class MockAudioMediaType final : public IAudioMediaType {
public:
    MockAudioMediaType(uint32_t channels, uint32_t sampleRate) {
        std::memset(&_wfx, 0, sizeof(_wfx));
        _wfx.Format.wFormatTag = WAVE_FORMAT_EXTENSIBLE;
        _wfx.Format.nChannels = static_cast<WORD>(channels);
        _wfx.Format.nSamplesPerSec = sampleRate;
        _wfx.Format.wBitsPerSample = 32;
        _wfx.Format.nBlockAlign = static_cast<WORD>(channels * 4);
        _wfx.Format.nAvgBytesPerSec = sampleRate * channels * 4;
        _wfx.Format.cbSize = 22;
        _wfx.Samples.wValidBitsPerSample = 32;
        _wfx.dwChannelMask = SPEAKER_FRONT_LEFT | SPEAKER_FRONT_RIGHT;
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
    ULONG STDMETHODCALLTYPE AddRef() override { return static_cast<ULONG>(_ref.fetch_add(1) + 1); }
    ULONG STDMETHODCALLTYPE Release() override {
        const long r = _ref.fetch_sub(1) - 1;
        if (r == 0) delete this;
        return static_cast<ULONG>(r);
    }

    HRESULT STDMETHODCALLTYPE IsCompressedFormat(BOOL* pfCompressed) override {
        if (!pfCompressed) return E_POINTER;
        *pfCompressed = FALSE;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE IsEqual(IAudioMediaType* other, DWORD* pdwFlags) override {
        if (pdwFlags) *pdwFlags = (other == this) ? 1 : 0;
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
    std::atomic<long> _ref{1};
    WAVEFORMATEXTENSIBLE _wfx{};
};

static int g_passed = 0;
static int g_failed = 0;

static void Check(const char* name, bool ok, const char* detail = "") {
    if (ok) {
        g_passed++;
        std::printf("  [PASS] %-44s %s\n", name, detail);
    } else {
        g_failed++;
        std::printf("  [FAIL] %-44s %s\n", name, detail);
    }
}

static double MeasureSineGainDb(void* dsp, PfnDspProcess proc, double freqHz, double sampleRate) {
    const uint32_t frames = 9600;
    const uint32_t settle = 2400;
    std::vector<float> inBuf(frames * 2);
    std::vector<float> outBuf(frames * 2);
    const double pi2 = 6.28318530717958647692;
    for (uint32_t i = 0; i < frames; ++i) {
        const float s = static_cast<float>(0.25 * std::sin(pi2 * freqHz * i / sampleRate));
        inBuf[i * 2] = s;
        inBuf[i * 2 + 1] = s;
    }

    proc(dsp, inBuf.data(), outBuf.data(), frames, 2);

    double inSq = 0.0, outSq = 0.0;
    for (uint32_t i = settle; i < frames; ++i) {
        inSq += static_cast<double>(inBuf[i * 2]) * inBuf[i * 2];
        outSq += static_cast<double>(outBuf[i * 2]) * outBuf[i * 2];
    }
    return 10.0 * std::log10(outSq / inSq);
}

int main() {
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);

    std::printf("=== PixelBarApo Native ABI & DSP Self-Test ===\n");

    HMODULE hApo = LoadLibraryW(L"PixelBarApo.dll");
    Check("Load PixelBarApo.dll", hApo != nullptr);
    if (!hApo) return 1;

    auto pGetClassObject = LoadProc<PfnDllGetClassObject>(hApo, "DllGetClassObject");
    Check("Export DllGetClassObject", pGetClassObject != nullptr);

    IClassFactory* factory = nullptr;
    HRESULT hr = pGetClassObject(CLSID_PixelBarEqApo, IID_IClassFactory, reinterpret_cast<void**>(&factory));
    Check("DllGetClassObject -> IClassFactory", SUCCEEDED(hr) && factory != nullptr);

    // Test COM Aggregation (exact path used by Windows audiodg.exe!)
    struct DummyOuter : public IUnknown {
        std::atomic<long> ref{1};
        IUnknown* inner = nullptr;
        HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
            if (IsEqualIID(riid, IID_IUnknown)) { *ppv = this; AddRef(); return S_OK; }
            return inner ? inner->QueryInterface(riid, ppv) : E_NOINTERFACE;
        }
        ULONG STDMETHODCALLTYPE AddRef() override { return static_cast<ULONG>(ref.fetch_add(1) + 1); }
        ULONG STDMETHODCALLTYPE Release() override { return static_cast<ULONG>(ref.fetch_sub(1) - 1); }
    } outer;

    hr = factory->CreateInstance(&outer, IID_IUnknown, reinterpret_cast<void**>(&outer.inner));
    Check("COM Aggregation CreateInstance(pUnkOuter)", SUCCEEDED(hr) && outer.inner != nullptr);
    IAudioProcessingObject* aggApo = nullptr;
    hr = outer.QueryInterface(IID_IAudioProcessingObject, reinterpret_cast<void**>(&aggApo));
    Check("COM Aggregation QI -> IAudioProcessingObject", SUCCEEDED(hr) && aggApo != nullptr && outer.ref.load() == 2);
    if (aggApo) aggApo->Release();
    if (outer.inner) outer.inner->Release();
    Check("COM Aggregation Release refcount balanced", outer.ref.load() == 1);

    IClassFactory* factoryCheck = factory;
    (void)factoryCheck;

    IAudioProcessingObject* apo = nullptr;
    hr = factory->CreateInstance(nullptr, IID_IAudioProcessingObject, reinterpret_cast<void**>(&apo));
    Check("CreateInstance -> IAudioProcessingObject", SUCCEEDED(hr) && apo != nullptr);

    IAudioProcessingObjectRT* apoRt = nullptr;
    IAudioProcessingObjectConfiguration* apoCfg = nullptr;
    IAudioSystemEffects* apoFx = nullptr;
    IAudioSystemEffects2* apoFx2 = nullptr;

    Check("QI IAudioProcessingObjectRT", SUCCEEDED(apo->QueryInterface(IID_IAudioProcessingObjectRT, reinterpret_cast<void**>(&apoRt))));
    Check("QI IAudioProcessingObjectConfiguration", SUCCEEDED(apo->QueryInterface(IID_IAudioProcessingObjectConfiguration, reinterpret_cast<void**>(&apoCfg))));
    Check("QI IAudioSystemEffects", SUCCEEDED(apo->QueryInterface(IID_IAudioSystemEffects, reinterpret_cast<void**>(&apoFx))));
    Check("QI IAudioSystemEffects2", SUCCEEDED(apo->QueryInterface(IID_IAudioSystemEffects2, reinterpret_cast<void**>(&apoFx2))));

    APO_REG_PROPERTIES* regProps = nullptr;
    hr = apo->GetRegistrationProperties(&regProps);
    Check("GetRegistrationProperties", SUCCEEDED(hr) && regProps != nullptr && regProps->u32NumAPOInterfaces == 5);
    if (regProps) CoTaskMemFree(regProps);

    // Test Initialize with real Windows APOInitSystemEffects2 schema GUID (NOT CLSID_PixelBarEqApo!)
    static const GUID kInit2Guid = { 0xDC12A687, 0x737F, 0x4CF2, { 0x88, 0x6B, 0xD2, 0x69, 0x52, 0x71, 0xF1, 0x13 } };
    APOInitSystemEffects2 init{};
    init.APOInit.cbSize = sizeof(init);
    init.APOInit.clsid = kInit2Guid;
    init.InitializeForDiscoveryOnly = FALSE;
    hr = apo->Initialize(sizeof(init), reinterpret_cast<BYTE*>(&init));
    Check("Initialize(Windows APOInitSystemEffects2 GUID)", SUCCEEDED(hr));

    LPGUID fxIds = nullptr;
    UINT fxCount = 0;
    hr = apoFx2->GetEffectsList(&fxIds, &fxCount, nullptr);
    Check("GetEffectsList returns 1 effect GUID", SUCCEEDED(hr) && fxCount == 1 && fxIds != nullptr);
    if (fxIds) CoTaskMemFree(fxIds);

    // Full COM APO format negotiation + LockForProcess + APOProcess + UnlockForProcess
    auto* mediaType = new MockAudioMediaType(2, 48000);
    IAudioMediaType* supported = nullptr;
    hr = apo->IsInputFormatSupported(mediaType, mediaType, &supported);
    Check("APO IsInputFormatSupported (48kHz F32 2ch)", SUCCEEDED(hr) && supported != nullptr);
    if (supported) supported->Release();

    std::vector<float> audioBuf(480 * 2, 0.25f);
    APO_CONNECTION_DESCRIPTOR inDesc{ APO_CONNECTION_BUFFER_TYPE_EXTERNAL, reinterpret_cast<UINT_PTR>(audioBuf.data()), 480, mediaType, APO_CONNECTION_DESCRIPTOR_SIGNATURE };
    APO_CONNECTION_DESCRIPTOR outDesc{ APO_CONNECTION_BUFFER_TYPE_EXTERNAL, reinterpret_cast<UINT_PTR>(audioBuf.data()), 480, mediaType, APO_CONNECTION_DESCRIPTOR_SIGNATURE };
    APO_CONNECTION_DESCRIPTOR* inArr[1] = { &inDesc };
    APO_CONNECTION_DESCRIPTOR* outArr[1] = { &outDesc };

    hr = apoCfg->LockForProcess(1, inArr, 1, outArr);
    Check("APO LockForProcess", SUCCEEDED(hr));

    APO_CONNECTION_PROPERTY inProp{ reinterpret_cast<UINT_PTR>(audioBuf.data()), 480, BUFFER_VALID, APO_CONNECTION_PROPERTY_SIGNATURE };
    APO_CONNECTION_PROPERTY outProp{ reinterpret_cast<UINT_PTR>(audioBuf.data()), 480, BUFFER_INVALID, APO_CONNECTION_PROPERTY_SIGNATURE };
    APO_CONNECTION_PROPERTY* inPropArr[1] = { &inProp };
    APO_CONNECTION_PROPERTY* outPropArr[1] = { &outProp };

    apoRt->APOProcess(1, inPropArr, 1, outPropArr);
    Check("APO APOProcess in-place valid audio", outProp.u32BufferFlags == BUFFER_VALID && outProp.u32ValidFrameCount == 480);

    inProp.u32BufferFlags = BUFFER_SILENT;
    apoRt->APOProcess(1, inPropArr, 1, outPropArr);
    Check("APO APOProcess silent fast-path", outProp.u32BufferFlags == BUFFER_SILENT);

    Check("APO CalcInputFrames == CalcOutputFrames", apoRt->CalcInputFrames(480) == 480 && apoRt->CalcOutputFrames(480) == 480);

    hr = apoCfg->UnlockForProcess();
    Check("APO UnlockForProcess", SUCCEEDED(hr));
    mediaType->Release();

    // DSP frequency response verification (+6 dB @ 64 Hz, -6 dB @ 1 kHz, +4 dB @ 8 kHz)
    auto pCreate  = LoadProc<PfnDspCreate>(hApo, "PixelBarDsp_Create");
    auto pDestroy = LoadProc<PfnDspDestroy>(hApo, "PixelBarDsp_Destroy");
    auto pUpdate  = LoadProc<PfnDspUpdate>(hApo, "PixelBarDsp_UpdateState");
    auto pProcess = LoadProc<PfnDspProcess>(hApo, "PixelBarDsp_ProcessInterleaved");
    auto pMag     = LoadProc<PfnDspMag>(hApo, "PixelBarDsp_MagnitudeDb");

    void* dsp = pCreate(48000.0, 2);
    PixelBarEqStateBlob state{};
    PixelBarInitDefaultState(state);
    state.revision = 42;
    state.bands[1].gainDb = 6.0f;  // 64 Hz   -> +6 dB
    state.bands[5].gainDb = -6.0f; // 1000 Hz -> -6 dB
    state.bands[8].gainDb = 4.0f;  // 8000 Hz -> +4 dB
    state.checksum = PixelBarComputeFnv1a(&state, offsetof(PixelBarEqStateBlob, checksum));

    Check("DSP UpdateState accepts valid checksum", pUpdate(dsp, &state) == 1);

    // Reject corrupted checksum
    PixelBarEqStateBlob bad = state;
    bad.checksum ^= 0x12345678u;
    Check("DSP UpdateState rejects corrupt checksum", pUpdate(dsp, &bad) == 0);

    const double g64 = MeasureSineGainDb(dsp, pProcess, 64.0, 48000.0);
    const double g1k = MeasureSineGainDb(dsp, pProcess, 1000.0, 48000.0);
    const double g8k = MeasureSineGainDb(dsp, pProcess, 8000.0, 48000.0);
    const double m64 = pMag(dsp, 64.0);
    const double m1k = pMag(dsp, 1000.0);
    const double m8k = pMag(dsp, 8000.0);

    char d64[96], d1k[96], d8k[96];
    std::snprintf(d64, sizeof(d64), "measured=%+.2f dB theory=%+.2f dB", g64, m64);
    std::snprintf(d1k, sizeof(d1k), "measured=%+.2f dB theory=%+.2f dB", g1k, m1k);
    std::snprintf(d8k, sizeof(d8k), "measured=%+.2f dB theory=%+.2f dB", g8k, m8k);

    Check("DSP 64 Hz +6 dB boost accuracy", std::fabs(g64 - 6.0) < 0.35 && std::fabs(g64 - m64) < 0.15, d64);
    Check("DSP 1 kHz -6 dB cut accuracy", std::fabs(g1k - (-6.0)) < 0.35 && std::fabs(g1k - m1k) < 0.15, d1k);
    Check("DSP 8 kHz +4 dB boost accuracy", std::fabs(g8k - 4.0) < 0.35 && std::fabs(g8k - m8k) < 0.15, d8k);

    // Verify bypass mode returns 0.00 dB
    state.flags &= ~PIXELBAR_FLAG_ENABLED;
    state.checksum = PixelBarComputeFnv1a(&state, offsetof(PixelBarEqStateBlob, checksum));
    pUpdate(dsp, &state);
    const double gBypass = MeasureSineGainDb(dsp, pProcess, 64.0, 48000.0);
    char dBypass[64];
    std::snprintf(dBypass, sizeof(dBypass), "measured=%+.3f dB", gBypass);
    Check("DSP bypass is bit-transparent (0 dB)", std::fabs(gBypass) < 0.001, dBypass);

    pDestroy(dsp);

    apoFx2->Release();
    apoFx->Release();
    apoCfg->Release();
    apoRt->Release();
    apo->Release();
    factory->Release();
    FreeLibrary(hApo);
    CoUninitialize();

    std::printf("\nResult: %d passed, %d failed\n", g_passed, g_failed);
    return g_failed == 0 ? 0 : 1;
}
