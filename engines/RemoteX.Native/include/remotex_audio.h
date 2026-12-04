#pragma once

#include <stdint.h>
#include "remotex_capture.h"

#ifdef __cplusplus
extern "C" {
#endif

typedef void (REMOTEX_CALL *RemoteXAudioPcmCallback)(
    const int16_t* pcmInterleaved,
    int32_t framesPerChannel,
    int32_t sampleRate,
    int32_t channels,
    int64_t timestampQpcTicks,
    void* userData);

REMOTEX_API int32_t REMOTEX_CALL remotex_audio_capture_create(
    int32_t targetSampleRate,
    int32_t targetChannels,
    int32_t frameDurationMs,
    RemoteXAudioPcmCallback onPcmCaptured,
    void* userData,
    void** outCaptureHandle);

REMOTEX_API int32_t REMOTEX_CALL remotex_audio_capture_start(void* captureHandle);

REMOTEX_API int32_t REMOTEX_CALL remotex_audio_capture_stop(void* captureHandle);

REMOTEX_API void REMOTEX_CALL remotex_audio_capture_destroy(void* captureHandle);

REMOTEX_API int32_t REMOTEX_CALL remotex_audio_playback_create(
    int32_t inputSampleRate,
    int32_t inputChannels,
    void** outPlaybackHandle);

REMOTEX_API int32_t REMOTEX_CALL remotex_audio_playback_start(void* playbackHandle);

REMOTEX_API int32_t REMOTEX_CALL remotex_audio_playback_submit(
    void* playbackHandle,
    const int16_t* pcmInterleaved,
    int32_t framesPerChannel);

REMOTEX_API int32_t REMOTEX_CALL remotex_audio_playback_set_volume(
    void* playbackHandle,
    float volume,
    int32_t muted);

REMOTEX_API uint64_t REMOTEX_CALL remotex_audio_playback_get_dropped_frames(void* playbackHandle);

REMOTEX_API int32_t REMOTEX_CALL remotex_audio_playback_stop(void* playbackHandle);

REMOTEX_API void REMOTEX_CALL remotex_audio_playback_destroy(void* playbackHandle);

#ifdef __cplusplus
}
#endif
