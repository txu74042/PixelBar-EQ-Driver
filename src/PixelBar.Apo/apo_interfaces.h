#pragma once

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif

#include <windows.h>
#include <unknwn.h>
#include <mmreg.h>
#include <ks.h>
#include <ksmedia.h>
#include <propsys.h>
#include <mmdeviceapi.h>
#include <audioapotypes.h>
#include <stdint.h>

// ============================================================================
// PixelBar EQ APO Class ID: {E4A7C910-5B2D-4F88-9C3E-7A1F2B8D4E60}
// ============================================================================
static const CLSID CLSID_PixelBarEqApo = {
    0xE4A7C910, 0x5B2D, 0x4F88, { 0x9C, 0x3E, 0x7A, 0x1F, 0x2B, 0x8D, 0x4E, 0x60 }
};

// Standard Windows APO COM Interface IDs
static const IID IID_IAudioMediaType = {
    0x4E997F73, 0xB71F, 0x4798, { 0x87, 0x3B, 0xED, 0x7D, 0xFC, 0xF1, 0x5B, 0x4D }
};
static const IID IID_IAudioProcessingObject = {
    0xFD7F2B29, 0x24D0, 0x4B5C, { 0xB1, 0x77, 0x59, 0x2C, 0x39, 0xF9, 0xCA, 0x10 }
};
static const IID IID_IAudioProcessingObjectRT = {
    0x9E1D6A6D, 0xDDBC, 0x4E95, { 0xA4, 0xC7, 0xAD, 0x64, 0xBA, 0x37, 0x84, 0x6C }
};
static const IID IID_IAudioProcessingObjectConfiguration = {
    0x0E5ED805, 0xABA6, 0x49C3, { 0x8F, 0x9A, 0x2B, 0x8C, 0x88, 0x9C, 0x4F, 0xA8 }
};
static const IID IID_IAudioSystemEffects = {
    0x5FA00F27, 0xADD6, 0x499A, { 0x8A, 0x9D, 0x6B, 0x98, 0x52, 0x1F, 0xA7, 0x5B }
};
static const IID IID_IAudioSystemEffects2 = {
    0xBAFE99D2, 0x7436, 0x44CE, { 0x9E, 0x0E, 0x4D, 0x89, 0xAF, 0xBF, 0xFF, 0x56 }
};

// Standard Audio Effect Type GUID: AUDIO_EFFECT_TYPE_EQUALIZER
// {FC1CFC9B-B9D6-4CFA-B5E0-4BB2166878B2} (AUDIO_SIGNALPROCESSINGMODE_DEFAULT is C18E2F7E-...)
static const GUID PIXELBAR_AUDIO_EFFECT_EQUALIZER = {
    0xE4A7C911, 0x5B2D, 0x4F88, { 0x9C, 0x3E, 0x7A, 0x1F, 0x2B, 0x8D, 0x4E, 0x60 }
};

static const GUID PIXELBAR_SUBTYPE_IEEE_FLOAT = {
    0x00000003, 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 }
};

// APO error codes
#ifndef APOERR_ALREADY_INITIALIZED
#define APOERR_ALREADY_INITIALIZED        ((HRESULT)0x887D0001L)
#define APOERR_NOT_INITIALIZED            ((HRESULT)0x887D0002L)
#define APOERR_FORMAT_NOT_SUPPORTED       ((HRESULT)0x887D0003L)
#define APOERR_INVALID_APO_CLSID          ((HRESULT)0x887D0004L)
#define APOERR_BUFFERS_OVERLAP            ((HRESULT)0x887D0005L)
#define APOERR_ALREADY_UNLOCKED           ((HRESULT)0x887D0006L)
#define APOERR_NUM_CONNECTIONS_INVALID    ((HRESULT)0x887D0007L)
#define APOERR_INVALID_OUTPUT_MAXFRAMECOUNT ((HRESULT)0x887D0008L)
#define APOERR_INVALID_CONNECTION_FORMAT  ((HRESULT)0x887D0009L)
#define APOERR_APO_LOCKED                 ((HRESULT)0x887D000AL)
#define APOERR_INVALID_COEFFCOUNT         ((HRESULT)0x887D000BL)
#define APOERR_INVALID_COEFFICIENT        ((HRESULT)0x887D000CL)
#define APOERR_INVALID_CURVE_PARAM        ((HRESULT)0x887D000DL)
#endif

#define APO_CONNECTION_DESCRIPTOR_SIGNATURE 0x41504F43 // 'APOC'
#define APO_CONNECTION_PROPERTY_SIGNATURE   0x41504F50 // 'APOP'

typedef enum APO_FLAG {
    APO_FLAG_NONE                        = 0x00000000,
    APO_FLAG_INPLACE                     = 0x00000001,
    APO_FLAG_SAMPLESPERFRAME_MUST_MATCH  = 0x00000002,
    APO_FLAG_FRAMESPERSECOND_MUST_MATCH  = 0x00000004,
    APO_FLAG_BITSPERSAMPLE_MUST_MATCH    = 0x00000008,
    APO_FLAG_MIXER                       = 0x00000010,
    APO_FLAG_DEFAULT                     = (APO_FLAG_SAMPLESPERFRAME_MUST_MATCH |
                                            APO_FLAG_FRAMESPERSECOND_MUST_MATCH |
                                            APO_FLAG_BITSPERSAMPLE_MUST_MATCH)
} APO_FLAG;

typedef enum APO_CONNECTION_BUFFER_TYPE {
    APO_CONNECTION_BUFFER_TYPE_ALLOCATED = 0,
    APO_CONNECTION_BUFFER_TYPE_EXTERNAL  = 1,
    APO_CONNECTION_BUFFER_TYPE_DEPENDANT = 2
} APO_CONNECTION_BUFFER_TYPE;

typedef struct _UNCOMPRESSEDAUDIOFORMAT {
    GUID  guidFormatType;
    DWORD dwSamplesPerFrame;
    DWORD dwBytesPerSampleContainer;
    DWORD dwValidBitsPerSample;
    FLOAT fFramesPerSecond;
    DWORD dwChannelMask;
} UNCOMPRESSEDAUDIOFORMAT;

struct IAudioMediaType;

typedef struct _APO_CONNECTION_DESCRIPTOR {
    APO_CONNECTION_BUFFER_TYPE Type;
    UINT_PTR                   pBuffer;
    UINT32                     u32MaxFrameCount;
    IAudioMediaType*           pFormat;
    UINT32                     u32Signature;
} APO_CONNECTION_DESCRIPTOR;

typedef struct _APO_REG_PROPERTIES {
    CLSID    clsid;
    APO_FLAG Flags;
    WCHAR    szFriendlyName[256];
    WCHAR    szCopyrightInfo[256];
    UINT32   u32MajorVersion;
    UINT32   u32MinorVersion;
    UINT32   u32MinInputConnections;
    UINT32   u32MaxInputConnections;
    UINT32   u32MinOutputConnections;
    UINT32   u32MaxOutputConnections;
    UINT32   u32MaxInstances;
    UINT32   u32NumAPOInterfaces;
    IID      iidAPOInterfaceList[1];
} APO_REG_PROPERTIES;

typedef struct _APOInitBaseStruct {
    UINT32 cbSize;
    CLSID  clsid;
} APOInitBaseStruct;

typedef struct _APOInitSystemEffects {
    APOInitBaseStruct    APOInit;
    IPropertyStore*      pAPOEndpointProperties;
    IPropertyStore*      pAPOSystemEffectsProperties;
    void*                pReserved;
    IMMDeviceCollection* pDeviceCollection;
} APOInitSystemEffects;

typedef struct _APOInitSystemEffects2 {
    APOInitBaseStruct    APOInit;
    IPropertyStore*      pAPOEndpointProperties;
    IPropertyStore*      pAPOSystemEffectsProperties;
    void*                pReserved;
    IMMDeviceCollection* pDeviceCollection;
    UINT                 nSoftwareIoDeviceInCollection;
    UINT                 nSoftwareIoConnectorIndex;
    GUID                 AudioProcessingMode;
    BOOL                 InitializeForDiscoveryOnly;
} APOInitSystemEffects2;

// ============================================================================
// COM Interface Definitions (exact Windows SDK vtable layouts)
// ============================================================================

struct IAudioMediaType : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE IsCompressedFormat(BOOL* pfCompressed) = 0;
    virtual HRESULT STDMETHODCALLTYPE IsEqual(IAudioMediaType* pIAudioType, DWORD* pdwFlags) = 0;
    virtual const WAVEFORMATEX* STDMETHODCALLTYPE GetAudioFormat(void) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetUncompressedAudioFormat(UNCOMPRESSEDAUDIOFORMAT* pUncompressedAudioFormat) = 0;
};

struct IAudioProcessingObject : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE Reset(void) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetLatency(HNSTIME* pTime) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetRegistrationProperties(APO_REG_PROPERTIES** ppRegProps) = 0;
    virtual HRESULT STDMETHODCALLTYPE Initialize(UINT32 cbDataSize, BYTE* pbyData) = 0;
    virtual HRESULT STDMETHODCALLTYPE IsInputFormatSupported(
        IAudioMediaType* pOppositeFormat,
        IAudioMediaType* pRequestedInputFormat,
        IAudioMediaType** ppSupportedInputFormat) = 0;
    virtual HRESULT STDMETHODCALLTYPE IsOutputFormatSupported(
        IAudioMediaType* pOppositeFormat,
        IAudioMediaType* pRequestedOutputFormat,
        IAudioMediaType** ppSupportedOutputFormat) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetInputChannelCount(UINT32* pu32ChannelCount) = 0;
};

struct IAudioProcessingObjectRT : public IUnknown {
    virtual void STDMETHODCALLTYPE APOProcess(
        UINT32 u32NumInputConnections,
        APO_CONNECTION_PROPERTY** ppInputConnections,
        UINT32 u32NumOutputConnections,
        APO_CONNECTION_PROPERTY** ppOutputConnections) = 0;
    virtual UINT32 STDMETHODCALLTYPE CalcInputFrames(UINT32 u32OutputFrameCount) = 0;
    virtual UINT32 STDMETHODCALLTYPE CalcOutputFrames(UINT32 u32InputFrameCount) = 0;
};

struct IAudioProcessingObjectConfiguration : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE LockForProcess(
        UINT32 u32NumInputConnections,
        APO_CONNECTION_DESCRIPTOR** ppInputConnections,
        UINT32 u32NumOutputConnections,
        APO_CONNECTION_DESCRIPTOR** ppOutputConnections) = 0;
    virtual HRESULT STDMETHODCALLTYPE UnlockForProcess(void) = 0;
};

struct IAudioSystemEffects : public IUnknown {
};

struct IAudioSystemEffects2 : public IAudioSystemEffects {
    virtual HRESULT STDMETHODCALLTYPE GetEffectsList(
        LPGUID* ppEffectsIds,
        UINT* pcEffects,
        HANDLE Event) = 0;
};
