// other_audio_source.hpp
//
// Records everything playing on the PC except one program (the game), so a
// clip can hold the game and all other sound on separate tracks.
//
// WHY our own source: OBS's win-wasapi can record one program, but it has no
// "everything but that program". Windows offers both through the same process
// loopback API, so this asks it for the other half. The two halves add up to
// what you hear, with nothing missing and nothing twice.
#pragma once

#include <obs.h>

namespace clipforge::other_audio {

constexpr const char *kSourceId = "clipforge_other_audio";

// Failed: Windows refused the capture several times in a row (too old, or an
// audio driver that doesn't support it). The caller should record the whole
// device instead.
enum class State { Starting, Running, Failed };

// Once, after obs_startup. Settings: "window", the program to leave out, as a
// win-capture "title:class:exe" spec matched by executable.
void registerSource();

State state(obs_source_t *source);

} // namespace clipforge::other_audio
