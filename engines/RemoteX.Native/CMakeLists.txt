cmake_minimum_required(VERSION 3.24)
cmake_policy(SET CMP0091 NEW)
project(RemoteXNative LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

# Statically link MSVC C/C++ runtime (/MT in Release) so target Windows PCs do not fail
# with 0x8007007E when matching VC++ Redistributable DLLs (MSVCP140/VCRUNTIME140) are absent.
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")

if(WIN32)
  add_library(RemoteX.Native SHARED
    src/capture_api.cpp
    src/monitor_enum.cpp
    src/wgc_capture.cpp
    src/dxgi_capture.cpp
    src/codec_api.cpp
    src/mf_h264_encoder.cpp
    src/mf_h264_decoder.cpp
    src/input_api.cpp
    src/clipboard_api.cpp
    src/wasapi_audio.cpp
  )

  target_include_directories(RemoteX.Native PUBLIC
    ${CMAKE_CURRENT_SOURCE_DIR}/include
    ${CMAKE_CURRENT_SOURCE_DIR}/src
  )

  target_compile_definitions(RemoteX.Native PRIVATE
    REMOTEX_NATIVE_EXPORTS
    UNICODE
    _UNICODE
    WIN32_LEAN_AND_MEAN
    NOMINMAX
  )

  if(MSVC)
    target_compile_options(RemoteX.Native PRIVATE
      /W4
      /EHsc
      /permissive-
    )
  endif()

  target_link_libraries(RemoteX.Native PRIVATE
    d3d11
    dxgi
    windowsapp
    shcore
    user32
    mfplat
    mf
    mfuuid
    ole32
    oleaut32
    strmiids
    delayimp
  )

  if(MSVC)
    # Delay-load MFPlat.dll so capture & monitor APIs still load cleanly on Windows N editions
    # lacking the Media Feature Pack, allowing codec initialization to report a typed error.
    target_link_options(RemoteX.Native PRIVATE "/DELAYLOAD:MFPlat.dll")
  endif()

  set_target_properties(RemoteX.Native PROPERTIES
    OUTPUT_NAME "RemoteX.Native"
    RUNTIME_OUTPUT_DIRECTORY "${CMAKE_CURRENT_SOURCE_DIR}/runtimes/win-x64/native"
    RUNTIME_OUTPUT_DIRECTORY_RELEASE "${CMAKE_CURRENT_SOURCE_DIR}/runtimes/win-x64/native"
    RUNTIME_OUTPUT_DIRECTORY_DEBUG "${CMAKE_CURRENT_SOURCE_DIR}/runtimes/win-x64/native"
  )
else()
  message(STATUS "RemoteX.Native: Non-Windows native capture targets are scheduled for Milestone 7.")
endif()
