// preview_stream.hpp
//
// Live preview for the UI's Preview page: the composited picture, shared with
// the UI process as GPU textures so no frame is ever read back to the CPU,
// compressed or written to disk.
//
//   render thread: main texture -> scaled copy -> shared texture 0/1/2
//   UI process:    opens the three shared handles once, then reads the newest
//                  one each time the frame event is signalled
//
// Without input overlays (setOverlaysShown) the capture scene is drawn a second
// time instead of the main texture. It reuses the captured frame.
//
// COST: one scaled draw and one texture copy per shown frame, and nothing at
// all while the stream is stopped (the UI only runs it while the page is open).
#pragma once

#include <obs.h>

#include <windows.h>

#include <array>
#include <atomic>
#include <cstdint>
#include <string>

namespace clipforge {

// Three textures keep the reader at least one shown frame away from the writer.
constexpr size_t kPreviewTextureCount = 3;

struct PreviewStreamInfo {
	uint32_t width = 0;
	uint32_t height = 0;
	uint32_t fps = 0;
	// Legacy (global) DXGI share handles: plain 32-bit values that any process
	// on the same adapter can open, no DuplicateHandle needed.
	std::array<uint32_t, kPreviewTextureCount> handles{};
	uint32_t adapterLuidLow = 0;
	int32_t adapterLuidHigh = 0;
	std::string mappingName;
	std::string frameEventName;
};

class PreviewStream {
public:
	PreviewStream() = default;
	~PreviewStream();
	PreviewStream(const PreviewStream &) = delete;
	PreviewStream &operator=(const PreviewStream &) = delete;

	// Starts (or restarts) streaming at output size / divisor and recording
	// FPS / divisor. Command thread only.
	bool start(uint32_t divisor, PreviewStreamInfo &info, std::string &error);

	// MUST run before obs_reset_video and before obs_shutdown: both destroy the
	// graphics device these textures live on. Idempotent.
	void stop();

	bool active() const { return active_; }

	// Leaves the input overlays out of the preview. Recordings keep them.
	// Takes effect with the next picture, and survives a restart of the stream.
	void setOverlaysShown(bool shown) { overlaysShown_ = shown; }
	bool overlaysShown() const { return overlaysShown_; }

private:
	static void onFrameRendered(void *param);
	void renderFrame();
	bool createResources(PreviewStreamInfo &info, std::string &error);
	void destroyResources();

	bool active_ = false;
	std::atomic<bool> overlaysShown_{true};
	uint32_t divisor_ = 1;
	uint32_t width_ = 0;
	uint32_t height_ = 0;

	// Touched only by the render thread while active, and by the command
	// thread before the callback is added or after it is removed.
	uint32_t skippedFrames_ = 0;
	uint64_t shownFrames_ = 0;
	size_t nextTexture_ = 0;
	int pendingTexture_ = -1;

	gs_texrender_t *scaled_ = nullptr;
	std::array<gs_texture_t *, kPreviewTextureCount> shared_{};

	HANDLE mapping_ = nullptr;
	// Auto-reset. Lets the UI draw only when there is a new picture instead of
	// redrawing at the monitor's refresh rate to look for one.
	HANDLE frameEvent_ = nullptr;
	// (shown frame number << 2) | texture index, in one 64-bit value so the
	// reader can never pair a new frame number with an old index.
	std::atomic<uint64_t> *published_ = nullptr;
};

} // namespace clipforge
