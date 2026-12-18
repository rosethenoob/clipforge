// app_audio_source.hpp
//
// Records one app's sound (Discord, Spotify...) for an app track, found by its
// .exe name.
//
// WHY our own source: OBS's wasapi_process_output_capture finds the app through
// a visible window. Apps closed to the tray have none, so their track stayed
// silent while they still played sound, and only the first copy of an app was
// recorded. This finds the app in the process list instead, records every copy
// (each with the programs it started) and mixes them. The idea comes from the
// win-capture-audio plugin (GPL-2.0), which finds apps through audio sessions;
// the process list is simpler and gives the same programs.
#pragma once

#include <obs.h>

namespace clipforge::app_audio {

constexpr const char *kSourceId = "clipforge_app_audio";

// Once, after obs_startup. Settings: "window", a win-capture "title:class:exe"
// spec; only the exe part is used.
void registerSource();

} // namespace clipforge::app_audio
