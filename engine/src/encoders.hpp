// encoders.hpp
//
// Hardware-first video encoder selection and per-family settings mapping.
//
// Plugins only register an encoder type when the hardware/driver supports it
// (e.g. obs-ffmpeg registers "h264_texture_amf" only after AMF initialises),
// so "is the id registered" is our capability probe. We never assume a GPU.
#pragma once

#include <obs.hpp>

#include <string>
#include <vector>

namespace clipforge {

enum class RateControl { Cbr, Vbr, Cqp };

struct EncoderConfig {
	std::string preferredId;     // empty = automatic (best hardware encoder)
	RateControl rateControl = RateControl::Cbr;
	int bitrateKbps = 40000;     // used by CBR/VBR
	int cqp = 20;                // used by CQP (lower = better quality, bigger files)
	std::string qualityPreset = "balanced"; // "quality" | "balanced" | "speed"
	int audioBitrateKbps = 192;
	// Number of AAC tracks (capture_graph.hpp layout): 4..6.
	int audioTracks = 4;

	bool operator==(const EncoderConfig &) const = default;
};

struct EncoderInfo {
	std::string id;
	std::string displayName;
	std::string codec;     // "h264" | "hevc" | "av1"
	bool hardware = false;
};

// Video encoders we know how to configure, in preference order.
std::vector<EncoderInfo> listUsableVideoEncoders();

// Picks preferredId when it is registered, otherwise the first usable
// hardware encoder, otherwise x264. Returns empty string if nothing exists.
std::string chooseVideoEncoder(const std::string &preferredId);

// Builds encoder settings for `encoderId` from the user-level config.
// Keyframe interval is pinned to 1 s on purpose: clips are cut with stream
// copy (no re-encode), which can only start on a keyframe. A 1 s GOP bounds
// the extra footage at the start of a clip to < 1 s at a small bitrate cost.
OBSData buildVideoEncoderSettings(const std::string &encoderId, const EncoderConfig &config);

} // namespace clipforge
