#include "encoders.hpp"

#include <array>
#include <cstring>
#include <string_view>

namespace clipforge {

namespace {

enum class Family { Amf, Nvenc, Qsv, X264 };

struct KnownEncoder {
	const char *id;
	Family family;
	bool hardware;
};

// Order = preference when the user picks "Automatic". H.264 first: it is the
// only codec every player, editor and Windows' built-in decoder handles, which
// matters more for a clip library than HEVC/AV1's size savings. HEVC/AV1 stay
// selectable in settings.
constexpr std::array<KnownEncoder, 12> kKnownEncoders{{
	{"obs_nvenc_h264_tex", Family::Nvenc, true},
	{"h264_texture_amf", Family::Amf, true},
	{"obs_qsv11_v2", Family::Qsv, true},
	{"obs_nvenc_hevc_tex", Family::Nvenc, true},
	{"h265_texture_amf", Family::Amf, true},
	{"obs_qsv11_hevc", Family::Qsv, true},
	{"obs_nvenc_av1_tex", Family::Nvenc, true},
	{"av1_texture_amf", Family::Amf, true},
	{"obs_qsv11_av1", Family::Qsv, true},
	{"obs_x264", Family::X264, false},
	// Software-fallback variants of hardware encoders (used when the texture
	// path is unavailable, e.g. capture GPU != encode GPU).
	{"h264_fallback_amf", Family::Amf, true},
	{"obs_nvenc_h264_soft", Family::Nvenc, true},
}};

bool isRegistered(std::string_view id)
{
	const char *registered = nullptr;
	for (size_t i = 0; obs_enum_encoder_types(i, &registered); ++i) {
		if (id == registered)
			return true;
	}
	return false;
}

const KnownEncoder *findKnown(std::string_view id)
{
	for (const auto &known : kKnownEncoders) {
		if (id == known.id)
			return &known;
	}
	return nullptr;
}

const char *rateControlName(RateControl rateControl)
{
	switch (rateControl) {
	case RateControl::Vbr:
		return "VBR";
	case RateControl::Cqp:
		return "CQP";
	default:
		return "CBR";
	}
}

// Maps our three-step quality preset onto each vendor's vocabulary.
const char *presetFor(Family family, std::string_view preset)
{
	const bool quality = preset == "quality";
	const bool speed = preset == "speed";
	switch (family) {
	case Family::Amf:
		return quality ? "quality" : speed ? "speed" : "balanced";
	case Family::Nvenc:
		return quality ? "p6" : speed ? "p2" : "p4";
	case Family::Qsv:
		return quality ? "TU2" : speed ? "TU6" : "TU4";
	case Family::X264:
		// x264 runs on the CPU the game also needs, so even "quality" stays
		// at veryfast; slower presets cause frame drops in demanding games.
		return speed ? "superfast" : "veryfast";
	}
	return "balanced";
}

} // namespace

std::vector<EncoderInfo> listUsableVideoEncoders()
{
	std::vector<EncoderInfo> usable;
	for (const auto &known : kKnownEncoders) {
		if (!isRegistered(known.id))
			continue;
		const char *name = obs_encoder_get_display_name(known.id);
		const char *codec = obs_get_encoder_codec(known.id);
		usable.push_back({known.id, name ? name : known.id, codec ? codec : "", known.hardware});
	}
	return usable;
}

std::string chooseVideoEncoder(const std::string &preferredId)
{
	if (!preferredId.empty() && findKnown(preferredId) && isRegistered(preferredId))
		return preferredId;
	for (const auto &known : kKnownEncoders) {
		if (isRegistered(known.id))
			return known.id;
	}
	return {};
}

OBSData buildVideoEncoderSettings(const std::string &encoderId, const EncoderConfig &config)
{
	OBSDataAutoRelease settings = obs_data_create();
	const KnownEncoder *known = findKnown(encoderId);
	const Family family = known ? known->family : Family::X264;
	const bool useCqp = config.rateControl == RateControl::Cqp;

	obs_data_set_int(settings, "keyint_sec", 1);
	obs_data_set_int(settings, "bitrate", config.bitrateKbps);

	switch (family) {
	case Family::Amf:
		obs_data_set_string(settings, "rate_control", rateControlName(config.rateControl));
		obs_data_set_int(settings, "cqp", config.cqp);
		obs_data_set_string(settings, "preset", presetFor(family, config.qualityPreset));
		obs_data_set_string(settings, "profile", "high");
		break;
	case Family::Nvenc:
		obs_data_set_string(settings, "rate_control", rateControlName(config.rateControl));
		obs_data_set_int(settings, "cqp", config.cqp);
		obs_data_set_string(settings, "preset2", presetFor(family, config.qualityPreset));
		obs_data_set_string(settings, "profile", "high");
		break;
	case Family::Qsv:
		obs_data_set_string(settings, "rate_control", rateControlName(config.rateControl));
		obs_data_set_int(settings, "cqp", config.cqp);
		obs_data_set_string(settings, "target_usage", presetFor(family, config.qualityPreset));
		obs_data_set_string(settings, "profile", "high");
		break;
	case Family::X264:
		// x264 has no CQP in OBS; CRF is the closest constant-quality mode.
		obs_data_set_string(settings, "rate_control", useCqp ? "CRF" : rateControlName(config.rateControl));
		obs_data_set_int(settings, "crf", config.cqp);
		obs_data_set_string(settings, "preset", presetFor(family, config.qualityPreset));
		obs_data_set_string(settings, "profile", "high");
		break;
	}
	return OBSData(settings);
}

} // namespace clipforge
