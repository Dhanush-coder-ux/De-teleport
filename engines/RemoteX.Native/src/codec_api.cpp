#include "mf_common.h"
#include <cwchar>

namespace remotex::native
{
    class IMfEncoderInstance
    {
    public:
        virtual ~IMfEncoderInstance() = default;
        virtual bool IsHardware() const noexcept = 0;
        virtual bool IsGpuDirectCapable() const noexcept = 0;
        virtual const std::wstring& AdapterName() const noexcept = 0;
        virtual int32_t EncodeBgra(const uint8_t* bgraData, int32_t width, int32_t height, int32_t stride, int64_t timestampHns, bool keepConfiguredSize) = 0;
        virtual int32_t EncodeGpu(ID3D11Device* srcDevice, ID3D11Texture2D* srcTexture, int32_t width, int32_t height, int64_t timestampHns) = 0;
        virtual int32_t UpdateBitrate(int32_t bitrateKbps) = 0;
        virtual int32_t RequestKeyFrame() = 0;
    };

    class IMfDecoderInstance
    {
    public:
        virtual ~IMfDecoderInstance() = default;
        virtual bool IsHardware() const noexcept = 0;
        virtual const std::wstring& AdapterName() const noexcept = 0;
        virtual int32_t Decode(const uint8_t* data, int32_t length, int64_t timestampHns) = 0;
    };

    int32_t CreateMfH264Encoder(
        int32_t width,
        int32_t height,
        int32_t fps,
        int32_t bitrateKbps,
        bool preferHardware,
        RemoteXEncodedPacketCallback onPacket,
        void* userContext,
        void** outHandle,
        bool* outIsHardware,
        bool* outIsGpuDirect,
        std::wstring* outAdapterName);

    int32_t CreateMfH264Decoder(
        bool preferHardware,
        RemoteXDecodedFrameCallback onFrame,
        void* userContext,
        void** outHandle,
        bool* outIsHardware,
        std::wstring* outAdapterName);
}

namespace
{
    bool QueryFirstMftName(const GUID& category, bool isEncoder, bool hardware, std::wstring& outName)
    {
        MFT_REGISTER_TYPE_INFO typeInfo{ MFMediaType_Video, MFVideoFormat_H264 };
        UINT32 flags = hardware
            ? (MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_ASYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER)
            : (MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER);

        IMFActivate** activates = nullptr;
        UINT32 count = 0;
        HRESULT hr = ::MFTEnumEx(
            category,
            flags,
            isEncoder ? nullptr : &typeInfo,
            isEncoder ? &typeInfo : nullptr,
            &activates,
            &count);

        if (FAILED(hr) || count == 0 || !activates)
        {
            return false;
        }

        int bestScore = -1;
        for (UINT32 i = 0; i < count; ++i)
        {
            wchar_t* name = nullptr;
            UINT32 len = 0;
            if (SUCCEEDED(activates[i]->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute, &name, &len)) && name)
            {
                std::wstring candidateName(name);
                ::CoTaskMemFree(name);
                int score = hardware ? remotex::native::ScoreHardwareMftName(candidateName) : (i == 0 ? 10 : 1);
                if (score > bestScore)
                {
                    bestScore = score;
                    outName = std::move(candidateName);
                }
            }
        }

        for (UINT32 i = 0; i < count; ++i)
        {
            activates[i]->Release();
        }
        ::CoTaskMemFree(activates);
        return true;
    }
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_codec_query_capabilities(RemoteXCodecCapabilities* outCaps)
{
    if (!outCaps)
    {
        return REMOTEX_ERR_INVALID_ARG;
    }

    *outCaps = {};
    if (!remotex::native::EnsureMediaFoundationLoaded())
    {
        return REMOTEX_ERR_UNSUPPORTED;
    }

    remotex::native::ComApartmentScope com;
    if (FAILED(::MFStartup(MF_VERSION)))
    {
        return REMOTEX_ERR_INTERNAL;
    }

    std::wstring encName = L"Unavailable";
    if (QueryFirstMftName(MFT_CATEGORY_VIDEO_ENCODER, true, true, encName))
    {
        outCaps->hardwareEncodeAvailable = 1;
    }
    else
    {
        QueryFirstMftName(MFT_CATEGORY_VIDEO_ENCODER, true, false, encName);
    }

    std::wstring decName = L"Unavailable";
    if (QueryFirstMftName(MFT_CATEGORY_VIDEO_DECODER, false, true, decName))
    {
        outCaps->hardwareDecodeAvailable = 1;
    }
    else
    {
        QueryFirstMftName(MFT_CATEGORY_VIDEO_DECODER, false, false, decName);
    }

    wcsncpy_s(outCaps->encoderName, encName.c_str(), _TRUNCATE);
    wcsncpy_s(outCaps->decoderName, decName.c_str(), _TRUNCATE);

    ::MFShutdown();
    return REMOTEX_OK;
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_encoder_create(
    int32_t width,
    int32_t height,
    int32_t fps,
    int32_t bitrateKbps,
    int32_t preferHardware,
    RemoteXEncodedPacketCallback onEncodedPacket,
    void* userContext,
    void** outEncoderHandle,
    int32_t* outIsHardware,
    int32_t* outIsGpuDirectCapable,
    wchar_t* outAdapterName,
    int32_t adapterNameCapacity)
{
    if (!onEncodedPacket || !outEncoderHandle || width <= 0 || height <= 0)
    {
        return REMOTEX_ERR_INVALID_ARG;
    }

    bool isHw = false;
    bool isGpu = false;
    std::wstring name;

    int32_t st = remotex::native::CreateMfH264Encoder(
        width, height, fps, bitrateKbps, preferHardware != 0,
        onEncodedPacket, userContext, outEncoderHandle,
        &isHw, &isGpu, &name);

    if (outIsHardware) *outIsHardware = isHw ? 1 : 0;
    if (outIsGpuDirectCapable) *outIsGpuDirectCapable = isGpu ? 1 : 0;
    if (outAdapterName && adapterNameCapacity > 0)
    {
        wcsncpy_s(outAdapterName, static_cast<size_t>(adapterNameCapacity), name.c_str(), _TRUNCATE);
    }

    return st;
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_encoder_encode_bgra(
    void* encoderHandle,
    const uint8_t* bgraData,
    int32_t width,
    int32_t height,
    int32_t stride,
    int64_t timestampHns)
{
    auto* enc = static_cast<remotex::native::IMfEncoderInstance*>(encoderHandle);
    if (!enc)
    {
        return REMOTEX_ERR_INVALID_ARG;
    }
    return enc->EncodeBgra(bgraData, width, height, stride, timestampHns, false);
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_encoder_encode_bgra_scaled(
    void* encoderHandle,
    const uint8_t* bgraData,
    int32_t width,
    int32_t height,
    int32_t stride,
    int64_t timestampHns)
{
    auto* enc = static_cast<remotex::native::IMfEncoderInstance*>(encoderHandle);
    return enc ? enc->EncodeBgra(bgraData, width, height, stride, timestampHns, true) : REMOTEX_ERR_INVALID_ARG;
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_encoder_encode_d3d11(
    void* encoderHandle,
    void* d3d11Device,
    void* d3d11Texture2D,
    int32_t width,
    int32_t height,
    int64_t timestampHns)
{
    auto* enc = static_cast<remotex::native::IMfEncoderInstance*>(encoderHandle);
    if (!enc)
    {
        return REMOTEX_ERR_INVALID_ARG;
    }
    return enc->EncodeGpu(
        static_cast<ID3D11Device*>(d3d11Device),
        static_cast<ID3D11Texture2D*>(d3d11Texture2D),
        width,
        height,
        timestampHns);
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_encoder_update_bitrate(void* encoderHandle, int32_t bitrateKbps)
{
    auto* enc = static_cast<remotex::native::IMfEncoderInstance*>(encoderHandle);
    return enc ? enc->UpdateBitrate(bitrateKbps) : REMOTEX_ERR_INVALID_ARG;
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_encoder_request_keyframe(void* encoderHandle)
{
    auto* enc = static_cast<remotex::native::IMfEncoderInstance*>(encoderHandle);
    return enc ? enc->RequestKeyFrame() : REMOTEX_ERR_INVALID_ARG;
}

extern "C" REMOTEX_API void REMOTEX_CALL remotex_encoder_destroy(void* encoderHandle)
{
    auto* enc = static_cast<remotex::native::IMfEncoderInstance*>(encoderHandle);
    delete enc;
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_decoder_create(
    int32_t preferHardware,
    RemoteXDecodedFrameCallback onDecodedFrame,
    void* userContext,
    void** outDecoderHandle,
    int32_t* outIsHardware,
    wchar_t* outAdapterName,
    int32_t adapterNameCapacity)
{
    if (!onDecodedFrame || !outDecoderHandle)
    {
        return REMOTEX_ERR_INVALID_ARG;
    }

    bool isHw = false;
    std::wstring name;

    int32_t st = remotex::native::CreateMfH264Decoder(
        preferHardware != 0,
        onDecodedFrame,
        userContext,
        outDecoderHandle,
        &isHw,
        &name);

    if (outIsHardware) *outIsHardware = isHw ? 1 : 0;
    if (outAdapterName && adapterNameCapacity > 0)
    {
        wcsncpy_s(outAdapterName, static_cast<size_t>(adapterNameCapacity), name.c_str(), _TRUNCATE);
    }

    return st;
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_decoder_decode_h264(
    void* decoderHandle,
    const uint8_t* h264AnnexBData,
    int32_t byteLength,
    int64_t timestampHns)
{
    auto* dec = static_cast<remotex::native::IMfDecoderInstance*>(decoderHandle);
    return dec ? dec->Decode(h264AnnexBData, byteLength, timestampHns) : REMOTEX_ERR_INVALID_ARG;
}

extern "C" REMOTEX_API void REMOTEX_CALL remotex_decoder_destroy(void* decoderHandle)
{
    auto* dec = static_cast<remotex::native::IMfDecoderInstance*>(decoderHandle);
    delete dec;
}
