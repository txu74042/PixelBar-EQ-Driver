#pragma once

#include "eq_shared_state.h"
#include <atomic>
#include <cmath>
#include <cstring>
#include <algorithm>

// ============================================================================
// Real-time lock-free 16-band RBJ Biquad Parametric EQ Engine
//
// Design goals for audiodg.exe real-time thread safety:
//   - Zero heap allocations inside Process()
//   - Zero locks / mutexes inside Process()
//   - Double-buffered coefficient bank swapped atomically
//   - Flush denormals to zero to avoid x86 CPU spikes on silence
//   - Optional soft-clipper limiter to protect desktop speaker drivers
// ============================================================================

static constexpr uint32_t PB_MAX_CHANNELS = 8;
static constexpr double   PB_PI = 3.14159265358979323846;

struct BiquadCoeffs {
    float b0 = 1.0f;
    float b1 = 0.0f;
    float b2 = 0.0f;
    float a1 = 0.0f;
    float a2 = 0.0f;
    bool  active = false;
};

struct BiquadState {
    float z1 = 0.0f;
    float z2 = 0.0f;
};

struct EqBank {
    bool         enabled = true;
    bool         limiter = true;
    float        preampLinear = 1.0f;
    uint32_t     bandCount = 0;
    uint32_t     revision = 0;
    BiquadCoeffs bands[PIXELBAR_EQ_MAX_BANDS];
};

inline BiquadCoeffs ComputeRbjBiquad(const PixelBarEqBandParam& p, double sampleRate) {
    BiquadCoeffs out{};
    if (!p.enabled || sampleRate < 8000.0) return out;

    const double gainDb = std::clamp(static_cast<double>(p.gainDb), -18.0, 18.0);
    const double q = std::clamp(static_cast<double>(p.q), 0.15, 16.0);
    const double maxFreq = sampleRate * 0.48;
    const double freq = std::clamp(static_cast<double>(p.frequencyHz), 15.0, maxFreq);

    // Bypass near-zero gain peaking/shelving filters for pure bit-transparency
    if ((p.filterType == PB_FILTER_PEAKING ||
         p.filterType == PB_FILTER_LOWSHELF ||
         p.filterType == PB_FILTER_HIGHSHELF) &&
        std::fabs(gainDb) < 0.02) {
        return out;
    }

    const double w0 = 2.0 * PB_PI * freq / sampleRate;
    const double cosW0 = std::cos(w0);
    const double sinW0 = std::sin(w0);
    const double alpha = sinW0 / (2.0 * q);
    const double A = std::pow(10.0, gainDb / 40.0);

    double b0 = 1.0, b1 = 0.0, b2 = 0.0;
    double a0 = 1.0, a1 = 0.0, a2 = 0.0;

    switch (p.filterType) {
        case PB_FILTER_PEAKING:
            b0 = 1.0 + alpha * A;
            b1 = -2.0 * cosW0;
            b2 = 1.0 - alpha * A;
            a0 = 1.0 + alpha / A;
            a1 = -2.0 * cosW0;
            a2 = 1.0 - alpha / A;
            break;

        case PB_FILTER_LOWSHELF: {
            const double twoSqrtAAlpha = 2.0 * std::sqrt(A) * alpha;
            b0 = A * ((A + 1.0) - (A - 1.0) * cosW0 + twoSqrtAAlpha);
            b1 = 2.0 * A * ((A - 1.0) - (A + 1.0) * cosW0);
            b2 = A * ((A + 1.0) - (A - 1.0) * cosW0 - twoSqrtAAlpha);
            a0 = (A + 1.0) + (A - 1.0) * cosW0 + twoSqrtAAlpha;
            a1 = -2.0 * ((A - 1.0) + (A + 1.0) * cosW0);
            a2 = (A + 1.0) + (A - 1.0) * cosW0 - twoSqrtAAlpha;
            break;
        }

        case PB_FILTER_HIGHSHELF: {
            const double twoSqrtAAlpha = 2.0 * std::sqrt(A) * alpha;
            b0 = A * ((A + 1.0) + (A - 1.0) * cosW0 + twoSqrtAAlpha);
            b1 = -2.0 * A * ((A - 1.0) + (A + 1.0) * cosW0);
            b2 = A * ((A + 1.0) + (A - 1.0) * cosW0 - twoSqrtAAlpha);
            a0 = (A + 1.0) - (A - 1.0) * cosW0 + twoSqrtAAlpha;
            a1 = 2.0 * ((A - 1.0) - (A + 1.0) * cosW0);
            a2 = (A + 1.0) - (A - 1.0) * cosW0 - twoSqrtAAlpha;
            break;
        }

        case PB_FILTER_LOWPASS:
            b0 = (1.0 - cosW0) * 0.5;
            b1 = 1.0 - cosW0;
            b2 = (1.0 - cosW0) * 0.5;
            a0 = 1.0 + alpha;
            a1 = -2.0 * cosW0;
            a2 = 1.0 - alpha;
            break;

        case PB_FILTER_HIGHPASS:
            b0 = (1.0 + cosW0) * 0.5;
            b1 = -(1.0 + cosW0);
            b2 = (1.0 + cosW0) * 0.5;
            a0 = 1.0 + alpha;
            a1 = -2.0 * cosW0;
            a2 = 1.0 - alpha;
            break;

        default:
            return out;
    }

    if (std::fabs(a0) < 1e-12) return out;
    const double invA0 = 1.0 / a0;
    out.b0 = static_cast<float>(b0 * invA0);
    out.b1 = static_cast<float>(b1 * invA0);
    out.b2 = static_cast<float>(b2 * invA0);
    out.a1 = static_cast<float>(a1 * invA0);
    out.a2 = static_cast<float>(a2 * invA0);
    out.active = true;
    return out;
}

class PixelBarDspEngine {
public:
    PixelBarDspEngine() {
        PixelBarInitDefaultState(_lastBlob);
        ConfigureFormat(48000.0, 2);
        UpdateState(_lastBlob);
    }

    void ConfigureFormat(double sampleRate, uint32_t channels) {
        _sampleRate = (sampleRate >= 8000.0 && sampleRate <= 384000.0) ? sampleRate : 48000.0;
        _channels = std::clamp(channels, 1u, PB_MAX_CHANNELS);
        ResetStates();
        UpdateState(_lastBlob);
    }

    void ResetStates() {
        std::memset(_states, 0, sizeof(_states));
    }

    // Called from non-RT control/watcher thread (serialized by caller)
    void UpdateState(const PixelBarEqStateBlob& blob) {
        if (!PixelBarValidateState(blob)) return;
        _lastBlob = blob;

        const uint32_t current = _activeIndex.load(std::memory_order_acquire);
        const uint32_t next = current ^ 1u;

        EqBank& bank = _banks[next];
        bank.enabled = (blob.flags & PIXELBAR_FLAG_ENABLED) != 0;
        bank.limiter = (blob.flags & PIXELBAR_FLAG_LIMITER) != 0;
        const double preampDb = std::clamp(static_cast<double>(blob.preampDb), -18.0, 12.0);
        bank.preampLinear = static_cast<float>(std::pow(10.0, preampDb / 20.0));
        bank.bandCount = std::min(blob.bandCount, PIXELBAR_EQ_MAX_BANDS);
        bank.revision = blob.revision;

        for (uint32_t i = 0; i < bank.bandCount; ++i) {
            bank.bands[i] = ComputeRbjBiquad(blob.bands[i], _sampleRate);
        }

        _activeIndex.store(next, std::memory_order_release);
    }

    // Real-time audio thread: zero locks, zero allocations
    void ProcessInterleaved(const float* inBuf, float* outBuf, uint32_t frameCount, uint32_t channels) {
        if (!inBuf || !outBuf || frameCount == 0 || channels == 0) return;

        const EqBank& bank = _banks[_activeIndex.load(std::memory_order_acquire)];
        const uint32_t chCount = std::min(channels, PB_MAX_CHANNELS);

        if (!bank.enabled) {
            if (inBuf != outBuf) {
                std::memcpy(outBuf, inBuf, static_cast<size_t>(frameCount) * channels * sizeof(float));
            }
            return;
        }

        const float preamp = bank.preampLinear;
        const bool useLimiter = bank.limiter;
        const uint32_t bandCount = bank.bandCount;

        for (uint32_t f = 0; f < frameCount; ++f) {
            const uint32_t base = f * channels;
            for (uint32_t ch = 0; ch < chCount; ++ch) {
                float x = inBuf[base + ch] * preamp;

                for (uint32_t b = 0; b < bandCount; ++b) {
                    const BiquadCoeffs& c = bank.bands[b];
                    if (!c.active) continue;

                    BiquadState& s = _states[ch][b];
                    const float y = c.b0 * x + s.z1;
                    float nz1 = c.b1 * x - c.a1 * y + s.z2;
                    float nz2 = c.b2 * x - c.a2 * y;

                    // Flush subnormals to prevent x86 denormal slowdowns on silent passages
                    if (std::fabs(nz1) < 1e-24f) nz1 = 0.0f;
                    if (std::fabs(nz2) < 1e-24f) nz2 = 0.0f;

                    s.z1 = nz1;
                    s.z2 = nz2;
                    x = y;
                }

                if (useLimiter) {
                    // Transparent up to 0.94 (-0.54 dBFS), smooth tanh knee approaching +-0.995
                    const float ax = std::fabs(x);
                    if (ax > 0.94f) {
                        const float excess = (ax - 0.94f) / 0.06f;
                        const float limited = 0.94f + 0.055f * std::tanh(excess);
                        x = (x >= 0.0f) ? limited : -limited;
                    }
                }

                outBuf[base + ch] = x;
            }

            // Copy any channels beyond PB_MAX_CHANNELS untouched
            for (uint32_t ch = chCount; ch < channels; ++ch) {
                outBuf[base + ch] = inBuf[base + ch];
            }
        }
    }

    // Evaluates theoretical composite frequency response (dB) at a given frequency
    double EvaluateMagnitudeDb(double freqHz) const {
        const EqBank& bank = _banks[_activeIndex.load(std::memory_order_acquire)];
        if (!bank.enabled || freqHz <= 0.0 || _sampleRate <= 0.0) return 0.0;

        double totalMagSq = static_cast<double>(bank.preampLinear) * static_cast<double>(bank.preampLinear);
        const double w = 2.0 * PB_PI * freqHz / _sampleRate;
        const double cosW = std::cos(w);
        const double cos2W = std::cos(2.0 * w);
        const double sinW = std::sin(w);
        const double sin2W = std::sin(2.0 * w);

        for (uint32_t b = 0; b < bank.bandCount; ++b) {
            const BiquadCoeffs& c = bank.bands[b];
            if (!c.active) continue;

            const double numRe = c.b0 + c.b1 * cosW + c.b2 * cos2W;
            const double numIm = -(c.b1 * sinW + c.b2 * sin2W);
            const double denRe = 1.0 + c.a1 * cosW + c.a2 * cos2W;
            const double denIm = -(c.a1 * sinW + c.a2 * sin2W);
            const double denSq = denRe * denRe + denIm * denIm;
            if (denSq > 1e-18) {
                totalMagSq *= (numRe * numRe + numIm * numIm) / denSq;
            }
        }

        if (totalMagSq < 1e-18) return -180.0;
        return 10.0 * std::log10(totalMagSq);
    }

    double SampleRate() const { return _sampleRate; }
    uint32_t Channels() const { return _channels; }
    uint32_t ActiveRevision() const { return _banks[_activeIndex.load(std::memory_order_acquire)].revision; }

private:
    double              _sampleRate = 48000.0;
    uint32_t            _channels = 2;
    EqBank              _banks[2];
    std::atomic<uint32_t> _activeIndex{0};
    BiquadState         _states[PB_MAX_CHANNELS][PIXELBAR_EQ_MAX_BANDS]{};
    PixelBarEqStateBlob _lastBlob{};
};
