#pragma once

#include <stdint.h>
#include "remotex_capture.h"

#ifdef __cplusplus
extern "C" {
#endif

typedef enum RemoteXMouseButtonKind
{
    REMOTEX_MOUSE_LEFT = 0,
    REMOTEX_MOUSE_RIGHT = 1,
    REMOTEX_MOUSE_MIDDLE = 2,
    REMOTEX_MOUSE_X1 = 3,
    REMOTEX_MOUSE_X2 = 4
} RemoteXMouseButtonKind;

REMOTEX_API int32_t REMOTEX_CALL remotex_input_get_virtual_desktop(
    int32_t* outLeft,
    int32_t* outTop,
    int32_t* outWidth,
    int32_t* outHeight);

REMOTEX_API int32_t REMOTEX_CALL remotex_input_inject_mouse_move(
    int32_t virtualLeft,
    int32_t virtualTop,
    int32_t virtualWidth,
    int32_t virtualHeight,
    int32_t targetPixelX,
    int32_t targetPixelY);

REMOTEX_API int32_t REMOTEX_CALL remotex_input_inject_mouse_button(
    int32_t button,
    int32_t isPressed,
    int32_t virtualLeft,
    int32_t virtualTop,
    int32_t virtualWidth,
    int32_t virtualHeight,
    int32_t targetPixelX,
    int32_t targetPixelY);

REMOTEX_API int32_t REMOTEX_CALL remotex_input_inject_scroll(
    int32_t deltaX,
    int32_t deltaY);

REMOTEX_API int32_t REMOTEX_CALL remotex_input_inject_key(
    uint16_t virtualKeyCode,
    uint16_t scanCode,
    int32_t isPressed,
    int32_t isExtended);

#ifdef __cplusplus
}
#endif
