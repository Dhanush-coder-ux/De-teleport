#pragma once

#include <stdint.h>
#include "remotex_capture.h"

#ifdef __cplusplus
extern "C" {
#endif

typedef struct RemoteXCodecCapabilities
{
    int32_t hardwareEncodeAvailable;
    int32_t hardwareDecodeAvailable;
    wchar_t encoderName[128];
    wchar_t decoderName[128];
} RemoteXCodecCapabilities;

typedef void (REMOTEX_CALL *RemoteXEncodedPacketCallback)(
    void* userContext,
    const uint8_t* h264AnnexBData,
    int32_t byteLength,
    int64_t timestampHns,
    int32_t isKeyFrame,
    int32_t isHardwareEncoded,
    int32_t isGpuDirectPath);

typedef void (REMOTEX_CALL *RemoteXDecodedFrameCallback)(
    void* userContext,
    const uint8_t* bgraData,
    int32_t width,
    int32_t height,
    int32_t stride,
    int64_t timestampHns,
    int32_t isHardwareDecoded);

REMOTEX_API int32_t REMOTEX_CALL remotex_codec_query_capabilities(RemoteXCodecCapabilities* outCaps);

REMOTEX_API int32_t REMOTEX_CALL remotex_encoder_create(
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
    int32_t adapterNameCapacity);

REMOTEX_API int32_t REMOTEX_CALL remotex_encoder_encode_bgra(
    void* encoderHandle,
    const uint8_t* bgraData,
    int32_t width,
    int32_t height,
    int32_t stride,
    int64_t timestampHns);

// Scale the BGRA source to the encoder's configured size while converting to NV12.
REMOTEX_API int32_t REMOTEX_CALL remotex_encoder_encode_bgra_scaled(
    void* encoderHandle,
    const uint8_t* bgraData,
    int32_t width,
    int32_t height,
    int32_t stride,
    int64_t timestampHns);

REMOTEX_API int32_t REMOTEX_CALL remotex_encoder_encode_d3d11(
    void* encoderHandle,
    void* d3d11Device,
    void* d3d11Texture2D,
    int32_t width,
    int32_t height,
    int64_t timestampHns);

REMOTEX_API int32_t REMOTEX_CALL remotex_encoder_update_bitrate(void* encoderHandle, int32_t bitrateKbps);
REMOTEX_API int32_t REMOTEX_CALL remotex_encoder_request_keyframe(void* encoderHandle);
REMOTEX_API void REMOTEX_CALL remotex_encoder_destroy(void* encoderHandle);

REMOTEX_API int32_t REMOTEX_CALL remotex_decoder_create(
    int32_t preferHardware,
    RemoteXDecodedFrameCallback onDecodedFrame,
    void* userContext,
    void** outDecoderHandle,
    int32_t* outIsHardware,
    wchar_t* outAdapterName,
    int32_t adapterNameCapacity);

REMOTEX_API int32_t REMOTEX_CALL remotex_decoder_decode_h264(
    void* decoderHandle,
    const uint8_t* h264AnnexBData,
    int32_t byteLength,
    int64_t timestampHns);

REMOTEX_API void REMOTEX_CALL remotex_decoder_destroy(void* decoderHandle);

REMOTEX_API int32_t REMOTEX_CALL remotex_recorder_create(
    const wchar_t* outputFilePath,
    int32_t width,
    int32_t height,
    int32_t fps,
    int32_t bitrateKbps,
    void** outRecorderHandle);

REMOTEX_API int32_t REMOTEX_CALL remotex_recorder_write_bgra(
    void* recorderHandle,
    const uint8_t* bgraData,
    int32_t width,
    int32_t height,
    int32_t stride,
    int64_t timestampHns);

REMOTEX_API void REMOTEX_CALL remotex_recorder_destroy(void* recorderHandle);

#ifdef __cplusplus
}
#endif
