#include "outputs.hpp"

#include "event_writer.hpp"
#include "utf8.hpp"

#include <algorithm>
#include <filesystem>
#include <thread>

#include <windows.h>

namespace clipforge {

namespace {

// Mux of a multi-GB buffer to a slow HDD can take a while; anything beyond
// this is treated as a stuck/failed save. Generous on purpose: a false
// "failed" is worse than a slow one, because the user may retry and get
// duplicate clips.
constexpr auto kSaveTimeout = std::chrono::seconds(45);

// How long turning replay off waits for a save that's still being written. Has
// to stay well under the UI's 30 s command timeout, because the wait happens
// before the reply.
constexpr auto kFinishSavesBeforeStop = std::chrono::seconds(20);

OBSData makeAudioEncoderSettings(int bitrateKbps)
{
	OBSDataAutoRelease settings = obs_data_create();
	obs_data_set_int(settings, "bitrate", bitrateKbps);
	return OBSData(settings);
}

// Renames "<dir>/replay_<time>.mkv" to "<dir>/replay_<time>_<saveId>.mkv".
// Returns the new path, or the original if the rename failed (the file is
// still valid; it just risks being overwritten by a same-second save).
std::string makeDumpNameUnique(const std::string &path, const std::string &saveId)
{
	// saveId comes from the UI; keep only filename-safe characters so it can
	// never inject path separators.
	std::string safeId;
	for (const char c : saveId) {
		if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-')
			safeId.push_back(c);
	}
	if (safeId.empty())
		return path;
	const std::filesystem::path original = utf8ToPath(path);
	std::filesystem::path renamed = original;
	renamed.replace_filename(original.stem().wstring() + L"_" + utf8ToPath(safeId).wstring() +
				 original.extension().wstring());
	std::error_code ec;
	std::filesystem::rename(original, renamed, ec);
	if (ec) {
		blog(LOG_WARNING, "[clipforge] couldn't rename replay dump: %s", ec.message().c_str());
		return path;
	}
	return pathToUtf8(renamed);
}

uint64_t fileTimeNow()
{
	FILETIME now{};
	GetSystemTimeAsFileTime(&now); // the clock NTFS stamps files with
	return (static_cast<uint64_t>(now.dwHighDateTime) << 32) | now.dwLowDateTime;
}

// Whether a dump was begun clearly before `moment`. False if that can't be told.
bool createdBefore(const std::string &path, uint64_t moment)
{
	constexpr uint64_t kOneSecond = 10'000'000;
	WIN32_FILE_ATTRIBUTE_DATA info{};
	if (path.empty() || !GetFileAttributesExW(utf8ToPath(path).c_str(), GetFileExInfoStandard, &info))
		return false;
	const uint64_t created =
		(static_cast<uint64_t>(info.ftCreationTime.dwHighDateTime) << 32) | info.ftCreationTime.dwLowDateTime;
	return created + kOneSecond < moment;
}

void emitSaveFailed(const std::vector<std::string> &ids, const char *reason)
{
	OBSDataAutoRelease payload = obs_data_create();
	OBSDataArrayAutoRelease idArray = obs_data_array_create();
	for (const auto &id : ids) {
		OBSDataAutoRelease item = obs_data_create();
		obs_data_set_string(item, "id", id.c_str());
		obs_data_array_push_back(idArray, item);
	}
	obs_data_set_array(payload, "ids", idArray);
	obs_data_set_string(payload, "reason", reason);
	EventWriter::instance().emit("replaySaveFailed", payload);
}

} // namespace

OutputController::~OutputController()
{
	teardown();
}

bool OutputController::configureEncoders(const EncoderConfig &config, std::string &error)
{
	if (hasEncoderConfig_ && config == encoderConfig_ && videoEncoder_)
		return true;
	if (replayActive() || recordingActive()) {
		error = "Stop instant replay and recording before changing encoder settings.";
		return false;
	}

	const std::string encoderId = chooseVideoEncoder(config.preferredId);
	if (encoderId.empty()) {
		error = "No video encoder is available on this PC.";
		return false;
	}

	OBSData videoSettings = buildVideoEncoderSettings(encoderId, config);
	OBSEncoderAutoRelease video = obs_video_encoder_create(encoderId.c_str(), "ClipForge Video", videoSettings, nullptr);
	if (!video) {
		error = "The video encoder couldn't be created.";
		return false;
	}
	obs_encoder_set_video(video, obs_get_video());

	std::vector<OBSEncoder> audio;
	OBSData audioSettings = makeAudioEncoderSettings(config.audioBitrateKbps);
	const int trackCount = std::clamp(config.audioTracks, 1, kMaxAudioTracks);
	for (int track = 0; track < trackCount; ++track) {
		const std::string name = "ClipForge Audio " + std::to_string(track + 1);
		OBSEncoderAutoRelease encoder =
			obs_audio_encoder_create("ffmpeg_aac", name.c_str(), audioSettings, static_cast<size_t>(track), nullptr);
		if (!encoder) {
			error = "The AAC audio encoder couldn't be created.";
			return false;
		}
		obs_encoder_set_audio(encoder, obs_get_audio());
		audio.emplace_back(encoder.Get());
	}

	// Commit only after everything succeeded, so a failure leaves the
	// previous working encoder set in place.
	videoEncoder_ = video.Get();
	audioEncoders_ = std::move(audio);
	{
		std::lock_guard lock(stateMutex_);
		videoEncoderId_ = encoderId;
	}
	encoderConfig_ = config;
	hasEncoderConfig_ = true;
	blog(LOG_INFO, "[clipforge] video encoder: %s", encoderId.c_str());
	return true;
}

void OutputController::dropEncoders()
{
	hasEncoderConfig_ = false;
	videoEncoder_ = nullptr;
	audioEncoders_.clear();
}

std::string OutputController::videoEncoderId() const
{
	std::lock_guard lock(stateMutex_);
	return videoEncoderId_;
}

// A plain pointer, not a reference: the last reference must never be dropped
// on the mux thread, because destroying the output waits for that thread.
// Outputs live until teardown(), which runs after the stats thread has ended.
obs_output_t *OutputController::replay() const
{
	std::lock_guard lock(stateMutex_);
	return replay_;
}

obs_output_t *OutputController::recording() const
{
	std::lock_guard lock(stateMutex_);
	return recording_;
}

void OutputController::nameAudioTracks(const std::vector<std::string> &names)
{
	for (size_t track = 0; track < audioEncoders_.size() && track < names.size(); ++track) {
		if (!names[track].empty())
			obs_encoder_set_name(audioEncoders_[track], names[track].c_str());
	}
}

void OutputController::attachEncoders(obs_output_t *output)
{
	obs_output_set_video_encoder(output, videoEncoder_);
	for (size_t track = 0; track < audioEncoders_.size(); ++track)
		obs_output_set_audio_encoder(output, audioEncoders_[track], track);
}

bool OutputController::startReplay(const ReplayConfig &config, std::string &error)
{
	if (replayActive())
		return true;
	if (!videoEncoder_) {
		error = "Encoders aren't configured yet.";
		return false;
	}

	std::error_code ec;
	std::filesystem::create_directories(utf8ToPath(config.cacheDirectory), ec);
	if (ec) {
		error = "The replay cache folder couldn't be created.";
		return false;
	}

	OBSDataAutoRelease settings = obs_data_create();
	obs_data_set_int(settings, "max_time_sec", config.maxSeconds);
	obs_data_set_int(settings, "max_size_mb", config.maxMegabytes);
	obs_data_set_string(settings, "directory", config.cacheDirectory.c_str());
	// Unique, sortable names; the UI renames into the library afterwards, so
	// this only has to be collision-free inside the cache folder.
	obs_data_set_string(settings, "format", "replay_%CCYY-%MM-%DD_%hh-%mm-%ss");
	// MKV for the raw dump: if the engine dies mid-write the partial file is
	// still readable, unlike an MP4 whose index (moov) is written last.
	obs_data_set_string(settings, "extension", "mkv");
	obs_data_set_bool(settings, "allow_spaces", false);

	if (!replay_) {
		OBSOutputAutoRelease output = obs_output_create("replay_buffer", "ClipForge Replay", settings, nullptr);
		if (!output) {
			error = "The replay buffer couldn't be created.";
			return false;
		}
		{
			std::lock_guard lock(stateMutex_);
			replay_ = output.Get();
		}
		signal_handler_t *signals = obs_output_get_signal_handler(replay_);
		signal_handler_connect(signals, "saved", onReplaySaved, this);
		signal_handler_connect(signals, "stop", onReplayStopped, this);
	} else {
		obs_output_update(replay_, settings);
	}

	// Track selection for encoded outputs comes from the audio encoders
	// attached per index (obs_output_set_mixers only applies to raw outputs).
	attachEncoders(replay_);

	if (!obs_output_start(replay_)) {
		const char *lastError = obs_output_get_last_error(replay_);
		error = lastError ? lastError : "Instant replay couldn't start. The encoder may be busy or unsupported.";
		return false;
	}
	std::lock_guard lock(stateMutex_);
	replayConfig_ = config;
	replayStartedAt_ = std::chrono::steady_clock::now();
	return true;
}

void OutputController::stopReplay()
{
	if (replay_ && obs_output_active(replay_)) {
		finishSaves();
		obs_output_stop(replay_);
		// obs_output_stop() only REQUESTS a stop: the output stays active
		// until its encoders have drained, which happens on libobs threads a
		// few frames later. Callers treat "stopReplay replied" as "stopped"
		// (e.g. a configure that resets video right after, for a resolution
		// change or a game profile switch), and configure refuses a video
		// reset while an output is active. So wait here, bounded: if the
		// drain hangs (driver trouble), force it rather than block forever.
		// Polling is fine: this runs on the command thread, never in a
		// libobs callback, and the wait is normally tens of milliseconds.
		const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(3);
		while (obs_output_active(replay_) && std::chrono::steady_clock::now() < deadline)
			std::this_thread::sleep_for(std::chrono::milliseconds(10));
		if (obs_output_active(replay_))
			obs_output_force_stop(replay_);
	}
	std::vector<std::string> abandoned;
	{
		std::lock_guard lock(saveMutex_);
		abandoned = queuedIds_;
		queuedIds_.clear();
	}
	if (!abandoned.empty())
		emitSaveFailed(abandoned, "replay-stopped");
}

// Saving and then turning replay off (or changing a setting that restarts it)
// must not lose the clip. While replay runs, a save that's queued behind another
// one still gets its dump, so wait for both. Runs on the command thread, so no
// new save can arrive meanwhile; the mux thread empties the lists.
void OutputController::finishSaves()
{
	const auto deadline = std::chrono::steady_clock::now() + kFinishSavesBeforeStop;
	while (replayActive() && std::chrono::steady_clock::now() < deadline) {
		{
			std::lock_guard lock(saveMutex_);
			if (inFlightIds_.empty() && queuedIds_.empty())
				return;
		}
		std::this_thread::sleep_for(std::chrono::milliseconds(10));
	}
}

bool OutputController::replayActive() const
{
	obs_output_t *output = replay();
	return output && obs_output_active(output);
}

bool OutputController::requestSave(const std::string &saveId, std::string &error)
{
	if (!replayActive()) {
		error = "Instant replay isn't running.";
		return false;
	}
	std::lock_guard lock(saveMutex_);
	queuedIds_.push_back(saveId);
	if (inFlightIds_.empty())
		issueSaveLocked();
	return true;
}

// PRECONDITION: saveMutex_ held, nothing in flight, queue non-empty.
void OutputController::issueSaveLocked()
{
	inFlightIds_ = std::move(queuedIds_);
	queuedIds_.clear();
	inFlightSince_ = std::chrono::steady_clock::now();
	inFlightSinceFileTime_ = fileTimeNow();

	proc_handler_t *procs = obs_output_get_proc_handler(replay());
	calldata_t data{};
	proc_handler_call(procs, "save", &data);
	calldata_free(&data);
}

void OutputController::onReplaySaved(void *param, calldata_t *)
{
	static_cast<OutputController *>(param)->handleSaved();
}

// Runs on the OBS mux thread right after the file was fully written.
void OutputController::handleSaved()
{
	std::string path;
	{
		proc_handler_t *procs = obs_output_get_proc_handler(replay());
		calldata_t data{};
		proc_handler_call(procs, "get_last_replay", &data);
		const char *lastPath = calldata_string(&data, "path");
		if (lastPath)
			path = lastPath;
		calldata_free(&data);
	}

	std::vector<std::string> completed;
	{
		std::lock_guard lock(saveMutex_);
		// The dump of a save we gave up on holds older footage. Whoever is
		// waiting now gets their own: OBS writes it next, because their
		// "save" is already stamped. Their time starts over, since until
		// now OBS was busy with this one.
		const bool isLate = lateDumpPossible_ && !inFlightIds_.empty() && createdBefore(path, inFlightSinceFileTime_);
		lateDumpPossible_ = false;
		if (isLate) {
			inFlightSince_ = std::chrono::steady_clock::now();
			blog(LOG_WARNING, "[clipforge] a replay dump was finished after its save had timed out");
			return;
		}
		completed = std::move(inFlightIds_);
		inFlightIds_.clear();
		// BUG GUARD: obs-ffmpeg names dumps from a seconds-resolution
		// timestamp and overwrites on collision, so two saves within the same
		// second would clobber each other. Give the finished dump a unique
		// name BEFORE the next save is issued (the next mux can't start until
		// "save" is called again, below).
		if (!completed.empty() && !path.empty())
			path = makeDumpNameUnique(path, completed.front());
		// Merged requests that arrived during the mux get the next dump.
		// Calling "save" from this thread is safe: it only stamps save_ts.
		if (!queuedIds_.empty() && replayActive())
			issueSaveLocked();
	}
	if (completed.empty())
		return; // late signal for a save we already timed out

	OBSDataAutoRelease payload = obs_data_create();
	OBSDataArrayAutoRelease idArray = obs_data_array_create();
	for (const auto &id : completed) {
		OBSDataAutoRelease item = obs_data_create();
		obs_data_set_string(item, "id", id.c_str());
		obs_data_array_push_back(idArray, item);
	}
	obs_data_set_array(payload, "ids", idArray);
	obs_data_set_string(payload, "path", path.c_str());
	obs_data_set_double(payload, "bufferedSeconds", bufferedSeconds());
	EventWriter::instance().emit("replaySaved", payload);
}

void OutputController::checkSaveTimeout()
{
	std::vector<std::string> failed;
	{
		std::lock_guard lock(saveMutex_);
		if (inFlightIds_.empty())
			return;
		if (std::chrono::steady_clock::now() - inFlightSince_ < kSaveTimeout)
			return;
		failed = std::move(inFlightIds_);
		inFlightIds_.clear();
		lateDumpPossible_ = true;
		if (!queuedIds_.empty() && replayActive())
			issueSaveLocked();
	}
	emitSaveFailed(failed, "timeout");
}

void OutputController::onReplayStopped(void *param, calldata_t *data)
{
	auto *self = static_cast<OutputController *>(param);
	const long long code = calldata_int(data, "code");
	OBSDataAutoRelease payload = obs_data_create();
	obs_data_set_bool(payload, "active", false);
	obs_data_set_int(payload, "code", code);
	if (code != OBS_OUTPUT_SUCCESS) {
		const char *lastError = obs_output_get_last_error(self->replay());
		obs_data_set_string(payload, "error", lastError ? lastError : "");
	}
	EventWriter::instance().emit("replayState", payload);

	std::vector<std::string> abandoned;
	{
		std::lock_guard lock(self->saveMutex_);
		// After a normal stop the mux thread goes on writing the dump it
		// started, and "saved" still comes. If it never does, the watchdog
		// fails the request. After an error there may be no thread left.
		if (code != OBS_OUTPUT_SUCCESS) {
			abandoned = std::move(self->inFlightIds_);
			self->inFlightIds_.clear();
		}
		abandoned.insert(abandoned.end(), self->queuedIds_.begin(), self->queuedIds_.end());
		self->queuedIds_.clear();
	}
	if (!abandoned.empty())
		emitSaveFailed(abandoned, code == OBS_OUTPUT_SUCCESS ? "replay-stopped" : "encoder-error");
}

bool OutputController::startRecording(const std::string &path, std::string &error)
{
	if (recordingActive())
		return true;
	if (!videoEncoder_) {
		error = "Encoders aren't configured yet.";
		return false;
	}
	OBSDataAutoRelease settings = obs_data_create();
	obs_data_set_string(settings, "path", path.c_str());

	if (!recording_) {
		OBSOutputAutoRelease output = obs_output_create("ffmpeg_muxer", "ClipForge Recording", settings, nullptr);
		if (!output) {
			error = "Recording couldn't be created.";
			return false;
		}
		{
			std::lock_guard lock(stateMutex_);
			recording_ = output.Get();
		}
		signal_handler_connect(obs_output_get_signal_handler(recording_), "stop", onRecordingStopped, this);
	} else {
		obs_output_update(recording_, settings);
	}
	attachEncoders(recording_);

	if (!obs_output_start(recording_)) {
		const char *lastError = obs_output_get_last_error(recording_);
		error = lastError ? lastError : "Recording couldn't start.";
		return false;
	}
	return true;
}

void OutputController::stopRecording()
{
	if (recording_ && obs_output_active(recording_))
		obs_output_stop(recording_);
}

bool OutputController::recordingActive() const
{
	obs_output_t *output = recording();
	return output && obs_output_active(output);
}

void OutputController::onRecordingStopped(void *param, calldata_t *data)
{
	auto *self = static_cast<OutputController *>(param);
	const long long code = calldata_int(data, "code");
	OBSDataAutoRelease payload = obs_data_create();
	obs_data_set_bool(payload, "active", false);
	obs_data_set_int(payload, "code", code);
	if (code != OBS_OUTPUT_SUCCESS) {
		const char *lastError = obs_output_get_last_error(self->recording());
		obs_data_set_string(payload, "error", lastError ? lastError : "");
	}
	EventWriter::instance().emit("recordingState", payload);
}

double OutputController::bufferedSeconds() const
{
	if (!replayActive())
		return 0.0;
	std::lock_guard lock(stateMutex_);
	const double elapsed =
		std::chrono::duration<double>(std::chrono::steady_clock::now() - replayStartedAt_).count();
	return std::min(elapsed, static_cast<double>(replayConfig_.maxSeconds));
}

int OutputController::droppedFrames() const
{
	int dropped = 0;
	if (obs_output_t *output = replay())
		dropped = std::max(dropped, obs_output_get_frames_dropped(output));
	if (obs_output_t *output = recording())
		dropped = std::max(dropped, obs_output_get_frames_dropped(output));
	return dropped;
}

int OutputController::totalFrames() const
{
	obs_output_t *output = replay();
	return output ? obs_output_get_total_frames(output) : 0;
}

void OutputController::teardown()
{
	// force_stop: on shutdown we don't wait for a graceful flush of the RAM
	// buffer (nothing to flush; unsaved history is by definition discarded).
	// A recording, however, must be finalised, so stop it gracefully first.
	if (recording_ && obs_output_active(recording_))
		obs_output_stop(recording_);
	if (replay_ && obs_output_active(replay_))
		obs_output_force_stop(replay_);
	// Not under stateMutex_: releasing waits for a dump that's being written,
	// and its "saved" callback takes that lock. The stats thread is gone.
	replay_ = nullptr;
	recording_ = nullptr;
	audioEncoders_.clear();
	videoEncoder_ = nullptr;
	hasEncoderConfig_ = false;
}

} // namespace clipforge
