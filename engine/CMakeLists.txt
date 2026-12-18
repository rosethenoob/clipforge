# clipforge-engine: headless libobs host.
#
# Links against the libobs built by scripts/build-obs.ps1 directly from its
# build tree (headers from third_party/obs-src, import libs from
# third_party/obs-build). We deliberately don't use OBS's exported CMake
# package: it is only produced by a full `cmake --install`, which would force
# building the Qt UI plugins we exclude.
cmake_minimum_required(VERSION 3.28)
project(clipforge-engine VERSION 0.1.0 LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

set(CLIPFORGE_THIRD_PARTY "${CMAKE_CURRENT_SOURCE_DIR}/../third_party" CACHE PATH "ClipForge third_party dir")
set(OBS_SOURCE_DIR "${CLIPFORGE_THIRD_PARTY}/obs-src")
set(OBS_BUILD_DIR "${CLIPFORGE_THIRD_PARTY}/obs-build")
set(OBS_CONFIG "RelWithDebInfo" CACHE STRING "Configuration libobs was built with")

foreach(required_path
    "${OBS_SOURCE_DIR}/libobs/obs.h"
    "${OBS_BUILD_DIR}/libobs/${OBS_CONFIG}/obs.lib")
  if(NOT EXISTS "${required_path}")
    message(FATAL_ERROR "Missing ${required_path}. Run scripts/build-obs.ps1 first.")
  endif()
endforeach()

add_library(obs_import SHARED IMPORTED)
set_target_properties(obs_import PROPERTIES
  IMPORTED_IMPLIB "${OBS_BUILD_DIR}/libobs/${OBS_CONFIG}/obs.lib"
  IMPORTED_LOCATION "${OBS_BUILD_DIR}/libobs/${OBS_CONFIG}/obs.dll"
  INTERFACE_INCLUDE_DIRECTORIES "${OBS_SOURCE_DIR}/libobs;${OBS_BUILD_DIR}/libobs;${OBS_BUILD_DIR}/config"
)

add_executable(clipforge-engine
  src/main.cpp
  src/engine.cpp src/engine.hpp
  src/event_writer.cpp src/event_writer.hpp
  src/obs_session.cpp src/obs_session.hpp
  src/module_loader.cpp src/module_loader.hpp
  src/capture_graph.cpp src/capture_graph.hpp
  src/encoders.cpp src/encoders.hpp
  src/outputs.cpp src/outputs.hpp
  src/screenshot.cpp src/screenshot.hpp
  src/preview_stream.cpp src/preview_stream.hpp
  src/plugins/input_overlay/input_state.cpp src/plugins/input_overlay/input_state.hpp
  src/plugins/input_overlay/raw_input.cpp src/plugins/input_overlay/raw_input.hpp
  src/plugins/input_overlay/gamepad_input.cpp src/plugins/input_overlay/gamepad_input.hpp
  src/plugins/input_overlay/controller_shortcut.cpp src/plugins/input_overlay/controller_shortcut.hpp
  src/plugins/input_overlay/native_pads.cpp src/plugins/input_overlay/native_pads.hpp
  src/plugins/input_overlay/overlay_elements.cpp src/plugins/input_overlay/overlay_elements.hpp
  src/plugins/input_overlay/overlay_source.cpp src/plugins/input_overlay/overlay_source.hpp
  src/plugins/other_audio/other_audio_source.cpp src/plugins/other_audio/other_audio_source.hpp
  src/plugins/process_loopback/process_loopback.cpp src/plugins/process_loopback/process_loopback.hpp
  src/plugins/app_audio/app_audio_source.cpp src/plugins/app_audio/app_audio_source.hpp
  src/utf8.hpp
  src/clipforge-engine.manifest
)

# SDL3 reads controllers for input overlays. Delay-loaded, so the engine still
# starts and records if SDL3.dll is missing.
set(SDL3_DIR "${CLIPFORGE_THIRD_PARTY}/sdl3")
if(NOT EXISTS "${SDL3_DIR}/x64/SDL3.lib")
  message(FATAL_ERROR "Missing ${SDL3_DIR}. Run scripts/sync-input-overlay.ps1 first.")
endif()
target_include_directories(clipforge-engine PRIVATE src)
target_include_directories(clipforge-engine SYSTEM PRIVATE "${SDL3_DIR}/include")
target_link_options(clipforge-engine PRIVATE /DELAYLOAD:SDL3.dll)

target_link_libraries(clipforge-engine PRIVATE obs_import windowscodecs ole32 mmdevapi avrt dinput8 dxguid "${SDL3_DIR}/x64/SDL3.lib" delayimp)
target_compile_definitions(clipforge-engine PRIVATE UNICODE _UNICODE NOMINMAX WIN32_LEAN_AND_MEAN
  _SILENCE_CXX20_U8PATH_DEPRECATION_WARNING)
# /utf-8: sources and JSON payloads are UTF-8. /W4 + /permissive- for hygiene;
# C4100 (unused params) is noise in callback-heavy libobs code.
target_compile_options(clipforge-engine PRIVATE /utf-8 /W4 /permissive- /wd4100 /MP)
# Console subsystem keeps stdio pipes simple; the UI launches it with
# CREATE_NO_WINDOW so no console ever appears.
set_target_properties(clipforge-engine PROPERTIES OUTPUT_NAME "clipforge-engine")
