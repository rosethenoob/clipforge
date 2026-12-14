// outputs.hpp
//
// Replay buffer + full-session recording, sharing ONE set of encoders.
//
// WHY shared encoders: OBS lets several outputs consume the same encoder
// instance. Replay and session recording therefore encode each frame exactly
// once, instead of doubling GPU encoder load when both are active.
//
// REPLAY SAVE MODEL (see plugins/obs-ffmpeg/obs-ffmpeg-mux.c):
//   * proc "save" only stamps save_ts; the next encoded packet after that
//     timestamp snapshots the in-RAM packet deque and a mux thread writes it
//     through obs-ffmpeg-mux.exe.
//   * A second "save" while a mux is running OVERWRITES save_ts, so two quick
//     requests would silently collapse into one file. To keep every request
//     accounted for, this class allows one save in flight and merges requests
//     that arrive meanwhile into the next save (all their ids get that file).
//   * "saved" is only signalled on success. A failed mux signals nothing, so
//     a watchdog (checkSaveTimeout) fails the request after a deadline.
//   * A failed mux also stops the whole replay output with an error code. The
//     UI turns replay on again then; this class only reports it.
#pragma once

#include "capture_graph.hpp"
#include "encoders.hpp"

#include <obs.hpp>

#include <chrono>
#include <cstdint>
#include <mutex>
#include <optional>
#include <string>
#include <vector>

namespace clipforge {

struct ReplayConfig {
	int maxSeconds = 120;   // history kept in RAM (>= longest clip + extension window)
	int maxMegabytes = 2048; // hard memory cap; whichever limit hits first wins
	std::string cacheDirectory;   // where raw buffer dumps are written
};

class OutputController {
public:
	OutputController() = default;
	~OutputController();
	OutputController(const OutputController &) = delete;
	OutputController &operator=(const OutputController &) = delete;

	// (Re)creates encoders. An unchanged config is a no-op (so ordinary
	// settings saves work while replay runs); a changed one fails if any
	// output is active, because libobs can't swap encoders under it.
	bool configureEncoders(const EncoderConfig &config, std::string &error);

	// Names for the sound tracks of recordings started from now on. Safe while
	// one is running: its file was already given the old names.
	void nameAudioTracks(const std::vector<std::string> &names);

	// Lets go of the encoders after a video reset, which frees the video output
	// they're bound to. Without new ones, replay and recording refuse to start
	// instead of using freed memory.
	void dropEncoders();

	bool startReplay(const ReplayConfig &config, std::string &error);
	void stopReplay();
	bool replayActive() const;

	// Queues a save. Returns false (with error) if replay isn't running.
	bool requestSave(const std::string &saveId, std::string &error);

	bool startRecording(const std::string &path, std::string &error);
	void stopRecording();
	bool recordingActive() const;

	// Called once per second from the stats thread.
	void checkSaveTimeout();

	// Seconds of history currently buffered (estimate: time since start,
	// capped at maxSeconds). OBS does not expose the deque duration.
	double bufferedSeconds() const;

	std::string videoEncoderId() const;
	int droppedFrames() const;
	int totalFrames() const;

	void teardown();

private:
	static void onReplaySaved(void *param, calldata_t *data);
	static void onReplayStopped(void *param, calldata_t *data);
	static void onRecordingStopped(void *param, calldata_t *data);

	void handleSaved();
	void issueSaveLocked();
	void finishSaves();
	void attachEncoders(obs_output_t *output);
	obs_output_t *replay() const;
	obs_output_t *recording() const;

	EncoderConfig encoderConfig_{};
	bool hasEncoderConfig_ = false;
	OBSEncoder videoEncoder_;
	std::vector<OBSEncoder> audioEncoders_;
	std::string videoEncoderId_;

	OBSOutput replay_;
	OBSOutput recording_;
	ReplayConfig replayConfig_{};
	std::chrono::steady_clock::time_point replayStartedAt_{};

	// Guards videoEncoderId_ and the four members above. Only the command
	// thread writes them, so it may read them without the lock; the stats
	// thread and libobs callbacks take it, through the accessors. Held for
	// plain copies only, never around a libobs call. May be taken while
	// saveMutex_ is held, not the other way around.
	mutable std::mutex stateMutex_;

	// Guards the save queue; touched by the command thread, the mux thread
	// ("saved" signal) and the stats thread (timeout watchdog).
	mutable std::mutex saveMutex_;
	std::vector<std::string> inFlightIds_;
	std::vector<std::string> queuedIds_;
	std::chrono::steady_clock::time_point inFlightSince_{};
	uint64_t inFlightSinceFileTime_ = 0; // the same moment, comparable with a file's creation time
	// A save was given up on, but its dump may still be finished later. That
	// "saved" signal looks exactly like the one of the save after it.
	bool lateDumpPossible_ = false;
};

} // namespace clipforge
