// obs_session.hpp
//
// Owns the libobs core lifetime: logging, startup, graphics/audio reset,
// module loading and shutdown. Exactly one instance exists per engine process
// because libobs itself is a process-wide singleton.
#pragma once

#include "module_loader.hpp"

#include <obs.hpp>

#include <filesystem>
#include <string>

namespace clipforge {

struct VideoConfig {
	uint32_t baseWidth = 1920;   // compositing canvas (usually the monitor/game size)
	uint32_t baseHeight = 1080;
	uint32_t outputWidth = 1920; // encoded size; GPU downscales when smaller
	uint32_t outputHeight = 1080;
	uint32_t fps = 60;
	uint32_t adapterIndex = 0;   // DXGI adapter index; 0 = adapter driving the primary display
};

class ObsSession {
public:
	ObsSession() = default;
	~ObsSession();
	ObsSession(const ObsSession &) = delete;
	ObsSession &operator=(const ObsSession &) = delete;

	// Starts libobs, resets audio + video and loads the engine's modules from
	// <runtimeRoot>\core. `dataDir` is the per-user ClipForge data folder.
	// PRECONDITION: the working directory is <runtimeRoot>\bin\64bit, because
	// libobs resolves its shaders as "../../data/libobs" relative to the cwd.
	// Returns false with `error` filled on failure; libobs is left shut down.
	bool start(const std::filesystem::path &runtimeRoot, const std::filesystem::path &dataDir,
		   const VideoConfig &video, std::string &error);

	const ModuleLoadResult &modules() const { return moduleResult_; }

	// Re-initialises the video pipeline. libobs refuses (OBS_VIDEO_CURRENTLY_ACTIVE)
	// while any output is running, so callers must stop outputs first.
	bool resetVideo(const VideoConfig &video, std::string &error);

	const VideoConfig &video() const { return video_; }
	// False after a reset that failed partway: libobs then has no picture
	// until a reset works, even one to the settings it had before.
	bool videoReady() const { return videoReady_; }
	bool started() const { return started_; }

	// Non-zero (a DXGI HRESULT such as 0x887A0005) once the Direct3D device is
	// gone: a driver reset (TDR), a driver update, or a GPU that dropped off
	// the bus. libobs-d3d11 only rebuilds a lost device inside device_present,
	// which needs a swap chain; this engine has none, so the device stays dead
	// and every capture init and texture fails from then on. The only way back
	// is a fresh libobs, i.e. a new engine process. Takes the graphics lock.
	long deviceRemovedReason() const;

	void shutdown();

private:
	VideoConfig video_{};
	bool videoReady_ = false;
	ModuleLoadResult moduleResult_{};
	bool started_ = false;
};

// Routes libobs/plugin log output into <dataDir>/logs/engine-<timestamp>.log.
// Must be called before obs_startup so module-load messages are captured.
void installFileLogger(const std::filesystem::path &logDir);

} // namespace clipforge
