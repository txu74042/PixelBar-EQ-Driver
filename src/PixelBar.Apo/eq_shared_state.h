#pragma once

#include <stdint.h>
#include <stddef.h>

// ============================================================================
// Binary IPC layout shared between PixelBarApo.dll (C++, Session 0 audiodg)
// and PixelBar.Driver / PixelBar.App (C#, user session).
//
// File path: C:\ProgramData\PixelBar\eq-state.bin
// ============================================================================

static const uint32_t PIXELBAR_EQ_MAGIC      = 0x50424551u; // "PBEQ"
static const uint32_t PIXELBAR_EQ_VERSION    = 1u;
static const uint32_t PIXELBAR_EQ_MAX_BANDS  = 16u;

static const uint32_t PIXELBAR_FLAG_ENABLED  = 1u << 0;
static const uint32_t PIXELBAR_FLAG_LIMITER  = 1u << 1;

enum PixelBarFilterType : uint32_t {
    PB_FILTER_PEAKING   = 0,
    PB_FILTER_LOWSHELF  = 1,
    PB_FILTER_HIGHSHELF = 2,
    PB_FILTER_LOWPASS   = 3,
    PB_FILTER_HIGHPASS  = 4
};

#pragma pack(push, 1)
struct PixelBarEqBandParam {
    uint32_t filterType;  // PixelBarFilterType
    uint32_t enabled;     // 0 or 1
    float    frequencyHz; // 20.0 .. 20000.0
    float    gainDb;      // -15.0 .. +15.0
    float    q;           // 0.2 .. 12.0
};

struct PixelBarEqStateBlob {
    uint32_t            magic;      // PIXELBAR_EQ_MAGIC
    uint32_t            version;    // PIXELBAR_EQ_VERSION
    uint32_t            revision;   // increments on every update
    uint32_t            flags;      // PIXELBAR_FLAG_*
    float               preampDb;   // -18.0 .. +12.0
    uint32_t            bandCount;  // 0 .. PIXELBAR_EQ_MAX_BANDS
    PixelBarEqBandParam bands[PIXELBAR_EQ_MAX_BANDS];
    uint32_t            checksum;   // FNV-1a 32-bit of all bytes before checksum
};
#pragma pack(pop)

static_assert(sizeof(PixelBarEqBandParam) == 20, "PixelBarEqBandParam size must be 20 bytes");
static_assert(sizeof(PixelBarEqStateBlob) == 24 + 16 * 20 + 4, "PixelBarEqStateBlob size must be 348 bytes");

inline uint32_t PixelBarComputeFnv1a(const void* data, size_t len) {
    const uint8_t* bytes = reinterpret_cast<const uint8_t*>(data);
    uint32_t hash = 2166136261u;
    for (size_t i = 0; i < len; ++i) {
        hash ^= bytes[i];
        hash *= 16777619u;
    }
    return hash;
}

inline bool PixelBarValidateState(const PixelBarEqStateBlob& blob) {
    if (blob.magic != PIXELBAR_EQ_MAGIC) return false;
    if (blob.version != PIXELBAR_EQ_VERSION) return false;
    if (blob.bandCount > PIXELBAR_EQ_MAX_BANDS) return false;
    const uint32_t expected = PixelBarComputeFnv1a(&blob, offsetof(PixelBarEqStateBlob, checksum));
    return blob.checksum == expected;
}

inline void PixelBarInitDefaultState(PixelBarEqStateBlob& blob) {
    static const float kDefaultFreqs[10] = {
        32.0f, 64.0f, 125.0f, 250.0f, 500.0f,
        1000.0f, 2000.0f, 4000.0f, 8000.0f, 16000.0f
    };
    blob.magic = PIXELBAR_EQ_MAGIC;
    blob.version = PIXELBAR_EQ_VERSION;
    blob.revision = 0;
    blob.flags = PIXELBAR_FLAG_ENABLED | PIXELBAR_FLAG_LIMITER;
    blob.preampDb = 0.0f;
    blob.bandCount = 10;
    for (uint32_t i = 0; i < PIXELBAR_EQ_MAX_BANDS; ++i) {
        blob.bands[i].filterType = PB_FILTER_PEAKING;
        blob.bands[i].enabled = (i < 10) ? 1u : 0u;
        blob.bands[i].frequencyHz = (i < 10) ? kDefaultFreqs[i] : 1000.0f;
        blob.bands[i].gainDb = 0.0f;
        blob.bands[i].q = 1.41421356f;
    }
    blob.checksum = PixelBarComputeFnv1a(&blob, offsetof(PixelBarEqStateBlob, checksum));
}
