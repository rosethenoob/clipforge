#include "module_loader.hpp"

#include "utf8.hpp"

#include <obs.h>

#include <array>

namespace clipforge {

namespace {

struct ModuleSpec {
	const char *name;
	bool required;
};

// Required: without these there is no capture, audio or replay buffer.
// Optional: encoders that only matter on some hardware, plus filters/image
// source used by optional features. A missing optional module is reported to
// the UI (diagnostics) but never blocks capture.
constexpr std::array<ModuleSpec, 8> kModules{{
	{"obs-ffmpeg", true},   // replay_buffer, ffmpeg_muxer, AMF encoders, AAC
	{"win-capture", true},  // game/window/monitor capture + graphics hook
	{"win-wasapi", true},   // desktop audio, microphone, per-app audio
	{"obs-x264", false},    // software fallback encoder
	{"obs-nvenc", false},   // NVIDIA
	{"obs-qsv11", false},   // Intel Quick Sync
	{"obs-filters", false}, // noise suppression etc. for the mic
	{"image-source", false},
}};

const char *describeOpenFailure(int code)
{
	switch (code) {
	case MODULE_MISSING_EXPORTS:
		return "not an OBS module";
	case MODULE_INCOMPATIBLE_VER:
		return "built for a different libobs version";
	case MODULE_FAILED_TO_OPEN:
		// LoadLibrary failed: almost always a missing dependency DLL.
		return "the module or one of its DLLs couldn't be loaded";
	default:
		return "unknown error";
	}
}

} // namespace

ModuleLoadResult loadEngineModules(const std::filesystem::path &runtimeRoot)
{
	ModuleLoadResult result;
	for (const auto &spec : kModules) {
		const auto moduleDir = runtimeRoot / "core" / spec.name;
		const auto binary = moduleDir / (std::string(spec.name) + ".dll");
		// libobs expects UTF-8 paths with forward slashes on every platform.
		const std::string binaryPath = pathToUtf8(binary.generic_u8string());
		const std::string dataPath = pathToUtf8((moduleDir / "data").generic_u8string());

		std::error_code ec;
		if (!std::filesystem::exists(binary, ec)) {
			if (spec.required) {
				result.fatalError = std::string("Required component missing: ") + spec.name;
				return result;
			}
			result.missingOptional.emplace_back(spec.name);
			continue;
		}

		obs_module_t *module = nullptr;
		const int openResult = obs_open_module(&module, binaryPath.c_str(), dataPath.c_str());
		if (openResult != MODULE_SUCCESS) {
			blog(LOG_WARNING, "[clipforge] %s failed to open: %s", spec.name, describeOpenFailure(openResult));
			if (spec.required) {
				result.fatalError = std::string("Couldn't load ") + spec.name + ": " +
						    describeOpenFailure(openResult);
				return result;
			}
			result.missingOptional.emplace_back(spec.name);
			continue;
		}
		// obs_init_module returning false is normal for hardware encoders on
		// machines without that hardware (e.g. obs-nvenc on AMD): the module
		// simply registers nothing.
		if (!obs_init_module(module)) {
			blog(LOG_INFO, "[clipforge] %s initialised without registering features", spec.name);
			if (spec.required) {
				result.fatalError = std::string(spec.name) + " failed to initialise.";
				return result;
			}
			continue;
		}
		result.loaded.emplace_back(spec.name);
	}
	return result;
}

} // namespace clipforge
