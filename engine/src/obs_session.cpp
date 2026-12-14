#include "obs_session.hpp"

#include "plugins/input_overlay/overlay_source.hpp"
#include "plugins/other_audio/other_audio_source.hpp"
#include "utf8.hpp"

#include <util/base.h>
#include <util/platform.h>

#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <ctime>
#include <mutex>
#include <share.h>

namespace clipforge {

namespace {

constexpr float kSdrWhiteLevelNits = 300.0f;
constexpr float kHdrNominalPeakNits = 1000.0f;

std::FILE *g_logFile = nullptr;
std::mutex g_logMutex;

const char *levelName(int level)
{
	switch (level) {
	case LOG_ERROR:
		return "error";
	case LOG_WARNING:
		return "warning";
	case LOG_INFO:
		return "info";
	default:
		return "debug";
	}
}

// libobs calls this from any thread (graphics, encoders, audio). The mutex
// keeps lines intact. LOG_DEBUG is dropped in release to keep the log small:
// OBS plugins are chatty and the log is meant to be readable by users.
void logHandler(int level, const char *format, va_list args, void *)
{
#ifdef NDEBUG
	if (level == LOG_DEBUG)
		return;
#endif
	char message[8192];
	std::vsnprintf(message, sizeof(message), format, args);

	std::time_t now = std::time(nullptr);
	std::tm localTime{};
	localtime_s(&localTime, &now);
	char stamp[32];
	std::strftime(stamp, sizeof(stamp), "%H:%M:%S", &localTime);

	std::lock_guard lock(g_logMutex);
	if (g_logFile) {
		std::fprintf(g_logFile, "%s [%s] %s\n", stamp, levelName(level), message);
		// Flush every line: a crash must still leave its lead-up in the log
		// for diagnostics. Logging is rare in steady state (a few lines per
		// minute), so the cost is negligible.
		std::fflush(g_logFile);
	}
	// stderr is captured by the UI into its own log as a fallback channel.
	if (level <= LOG_WARNING)
		std::fprintf(stderr, "[%s] %s\n", levelName(level), message);
}

obs_video_info makeVideoInfo(const VideoConfig &video)
{
	obs_video_info info{};
	info.graphics_module = "libobs-d3d11";
	info.fps_num = video.fps;
	info.fps_den = 1;
	info.base_width = video.baseWidth;
	info.base_height = video.baseHeight;
	info.output_width = video.outputWidth;
	info.output_height = video.outputHeight;
	// NV12 + GPU conversion: colour conversion happens in a shader so the
	// texture encoders (AMF/NVENC/QSV) can consume frames without a CPU
	// round-trip. That is the single biggest factor in capture overhead.
	info.output_format = VIDEO_FORMAT_NV12;
	info.adapter = video.adapterIndex;
	info.gpu_conversion = true;
	info.colorspace = VIDEO_CS_709;
	info.range = VIDEO_RANGE_PARTIAL;
	info.scale_type = OBS_SCALE_BICUBIC;
	return info;
}

const char *describeVideoResetError(int code)
{
	switch (code) {
	case OBS_VIDEO_NOT_SUPPORTED:
		return "The graphics adapter doesn't support the requested video settings.";
	case OBS_VIDEO_INVALID_PARAM:
		return "The video settings are invalid.";
	case OBS_VIDEO_CURRENTLY_ACTIVE:
		return "Video can't be changed while capture is running.";
	case OBS_VIDEO_MODULE_NOT_FOUND:
		return "The Direct3D 11 graphics module is missing from the install.";
	default:
		return "Direct3D 11 failed to initialise.";
	}
}

} // namespace

void installFileLogger(const std::filesystem::path &logDir)
{
	std::error_code ignored;
	std::filesystem::create_directories(logDir, ignored);

	std::time_t now = std::time(nullptr);
	std::tm localTime{};
	localtime_s(&localTime, &now);
	char name[64];
	std::strftime(name, sizeof(name), "engine-%Y-%m-%d_%H-%M-%S.log", &localTime);

	std::lock_guard lock(g_logMutex);
	// _wfsopen with _SH_DENYWR (not _wfopen_s, which denies all sharing) so
	// the UI's Diagnostics page and the user can read the log while the
	// engine is still writing it.
	g_logFile = _wfsopen((logDir / name).wstring().c_str(), L"w", _SH_DENYWR);
	base_set_log_handler(logHandler, nullptr);
}

ObsSession::~ObsSession()
{
	shutdown();
}

bool ObsSession::start(const std::filesystem::path &runtimeRoot, const std::filesystem::path &dataDir,
		       const VideoConfig &video, std::string &error)
{
	const std::string moduleConfig = pathToUtf8(dataDir / "plugin_config");
	if (!obs_startup("en-US", moduleConfig.c_str(), nullptr)) {
		error = "libobs failed to start.";
		return false;
	}
	started_ = true;

	// 48 kHz stereo matches nearly every Windows output device, so WASAPI
	// sources rarely need resampling.
	obs_audio_info audio{};
	audio.samples_per_sec = 48000;
	audio.speakers = SPEAKERS_STEREO;
	if (!obs_reset_audio(&audio)) {
		error = "The audio pipeline failed to start.";
		shutdown();
		return false;
	}

	if (!resetVideo(video, error)) {
		shutdown();
		return false;
	}

	// NOTE: OBS 33 made obs_load_all_modules2 a no-op. See module_loader.hpp
	// for why we don't use its replacement obs_load_core_modules().
	moduleResult_ = loadEngineModules(runtimeRoot);
	if (!moduleResult_.fatalError.empty()) {
		error = moduleResult_.fatalError;
		shutdown();
		return false;
	}
	input_overlay::registerSource();
	other_audio::registerSource();
	obs_log_loaded_modules();
	obs_post_load_modules();
	return true;
}

bool ObsSession::resetVideo(const VideoConfig &video, std::string &error)
{
	obs_video_info info = makeVideoInfo(video);
	const int result = obs_reset_video(&info);
	if (result != OBS_VIDEO_SUCCESS) {
		error = describeVideoResetError(result);
		// These two are found before anything is taken down.
		if (result != OBS_VIDEO_CURRENTLY_ACTIVE && result != OBS_VIDEO_INVALID_PARAM)
			videoReady_ = false;
		blog(LOG_ERROR, "[clipforge] obs_reset_video failed: %d", result);
		return false;
	}
	// REQUIRED after every reset: HDR sources (an HDR desktop, HDR games) are
	// tone-mapped to our SDR output using these levels. libobs leaves them at
	// 0, which turns the conversion multiplier into 0/inf and every HDR frame
	// into solid black. 300 / 1000 nits are OBS Studio's own defaults.
	obs_set_video_levels(kSdrWhiteLevelNits, kHdrNominalPeakNits);
	video_ = video;
	videoReady_ = true;
	return true;
}

void ObsSession::shutdown()
{
	if (!started_)
		return;
	started_ = false;
	obs_shutdown();
	blog(LOG_INFO, "[clipforge] libobs shut down, %ld leaked allocations", bnum_allocs());
}

} // namespace clipforge
