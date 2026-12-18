// engine.hpp
//
// Command dispatcher: turns protocol commands (one JSON object per stdin
// line) into calls on ObsSession / CaptureGraph / OutputController, and runs
// the 1 Hz stats + save-watchdog thread.
//
// THREADING: handle() is only ever called from the stdin reader (main
// thread), so command handlers need no locking between themselves. The
// stats thread takes graphMutex_ for the capture graph and the video output;
// OutputController locks internally.
#pragma once

#include "capture_graph.hpp"
#include "obs_session.hpp"
#include "outputs.hpp"
#include "preview_stream.hpp"

#include <util/platform.h>

#include <atomic>
#include <mutex>
#include <filesystem>
#include <thread>

namespace clipforge {

class Engine {
public:
	Engine(std::filesystem::path runtimeRoot, std::filesystem::path dataDir);
	~Engine();

	// Returns false when the engine should exit (shutdown command).
	bool handle(obs_data_t *command);

	// Graceful stop: finalises an active recording, stops replay, releases
	// every libobs object, then shuts libobs down. Idempotent.
	void shutdown();

private:
	using Handler = void (Engine::*)(long long requestId, obs_data_t *args);

	void cmdInit(long long requestId, obs_data_t *args);
	void cmdConfigure(long long requestId, obs_data_t *args);
	void cmdStartReplay(long long requestId, obs_data_t *args);
	void cmdStopReplay(long long requestId, obs_data_t *args);
	void cmdSaveReplay(long long requestId, obs_data_t *args);
	void cmdStartRecording(long long requestId, obs_data_t *args);
	void cmdStopRecording(long long requestId, obs_data_t *args);
	void cmdScreenshot(long long requestId, obs_data_t *args);
	void cmdListOptions(long long requestId, obs_data_t *args);
	void cmdListEncoders(long long requestId, obs_data_t *args);
	void cmdStats(long long requestId, obs_data_t *args);
	void cmdSetMuted(long long requestId, obs_data_t *args);
	void cmdSetGameAudio(long long requestId, obs_data_t *args);
	void cmdPreviewFrame(long long requestId, obs_data_t *args);
	void cmdStartPreview(long long requestId, obs_data_t *args);
	void cmdStopPreview(long long requestId, obs_data_t *args);
	void cmdSetPreviewOverlays(long long requestId, obs_data_t *args);
	void cmdSetInputOverlays(long long requestId, obs_data_t *args);
	void cmdListGamepads(long long requestId, obs_data_t *args);
	void cmdControllerShortcut(long long requestId, obs_data_t *args);
	void cmdSimulateGpuLoss(long long requestId, obs_data_t *args);

	bool requireStarted(long long requestId);
	OBSData collectStats() const;
	void statsLoop();
	void checkGraphicsDevice();

	std::filesystem::path runtimeRoot_;
	std::filesystem::path dataDir_;
	ObsSession session_;
	CaptureGraph graph_;
	// Serialises graph_ and video resets between the command thread and the
	// stats thread (syncCaptureTarget, level meters, stats). Never held while waiting on libobs
	// outputs, so it can't deadlock with save/stop signals.
	mutable std::mutex graphMutex_;
	OutputController outputs_;
	PreviewStream preview_;

	std::atomic<bool> statsRunning_{false};
	std::thread statsThread_;
	os_cpu_usage_info_t *cpuInfo_ = nullptr;
	std::atomic<bool> simulatedGpuLoss_{false};
	bool gpuLostReported_ = false; // stats thread only; the event is sent once per engine
	bool shutDown_ = false;
};

} // namespace clipforge
