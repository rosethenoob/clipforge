// capture_graph.hpp
//
// The libobs source graph ClipForge records: one scene holding the video
// source (game, window or monitor capture, plus an optional monitor fallback
// underneath game capture) and the audio sources.
//
// AUDIO TRACK LAYOUT (documented in docs/ARCHITECTURE.md):
//   track 1 (mixer bit 0) = full mix: game + mic + apps     -> what players hear
//   track 2 (mixer bit 1) = game sound only
//   track 3 (mixer bit 2) = microphone only
//   track 4..6            = captured applications (e.g. Discord), one each
// Every source lands on track 1 plus its own isolated track, so the editor can
// mute the mic later without losing game sound, while ordinary players that
// only read the first audio stream still hear everything.
//
// GAME SOUND has two modes:
//   * Device  - loopback of an output device ("default" follows Windows).
//   * Process - per-process loopback of the game itself. Independent of which
//               device the game plays to, so routing software such as Elgato
//               Wave Link, VB-Cable or Voicemod doesn't leave the clip silent.
//               While no game is known the device loopback is used instead,
//               and the UI says so.
#pragma once

#include "plugins/input_overlay/overlay_source.hpp"

#include <obs.hpp>

#include <atomic>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

namespace clipforge {

enum class CaptureMode { Monitor, Game, Window, TestPattern };

struct CaptureConfig {
	CaptureMode mode = CaptureMode::Monitor;
	std::string monitorId;   // win-capture "monitor_id"; empty = first monitor
	std::string windowSpec;  // "title:class:exe" as listed by win-capture
	bool captureCursor = true;
	bool antiCheatHook = true; // game_capture: use the anti-cheat-compatible hook
	// Game mode only: show the monitor whenever no game is hooked, so the
	// replay buffer never silently records nothing.
	bool fallbackToMonitor = true;
	// monitor/window capture backend: 0 = automatic, 1 = DXGI/BitBlt,
	// 2 = Windows Graphics Capture. DXGI duplication returns black frames when
	// the monitor hangs off a different adapter than the render device
	// (hybrid laptops, virtual display drivers); WGC works across adapters.
	int captureMethod = 0;
};

struct AudioSourceConfig {
	bool enabled = true;
	std::string deviceId = "default"; // WASAPI endpoint id, "default" follows Windows
	float volume = 1.0f;              // linear multiplier, 0..2
	bool muted = false;
	// Microphone only: OBS's RNNoise noise suppression and noise gate filters.
	bool noiseSuppression = false;
	bool noiseGate = false;
};

struct AppAudioConfig {
	std::string windowSpec; // process to isolate (wasapi_process_output_capture)
	float volume = 1.0f;
};

// Split: the game like Process, and everything else playing on its own track.
enum class GameAudioMode { Device, Process, Split };

struct AudioConfig {
	AudioSourceConfig desktop{};
	AudioSourceConfig microphone{};
	GameAudioMode gameAudioMode = GameAudioMode::Device;
	std::vector<AppAudioConfig> applications; // at most kMaxApplications
	std::vector<std::string> trackNames;      // written into recordings, track 1 first
};

// One input overlay. The UI has already read the preset's layout file, so the
// engine only gets plain numbers and the path of the image.
struct InputOverlayConfig {
	std::string id;         // the UI's name for it, returned with errors
	std::string pictureKey; // changes whenever the layout or image changes
	std::string imagePath;
	uint32_t width = 0; // layout size in pixels
	uint32_t height = 0;
	std::vector<input_overlay::Element> elements;
	// Fractions of the picture, so a placement survives a resolution change.
	float centerX = 0.5f;
	float centerY = 0.5f;
	float heightFraction = 0.2f;
	bool sharpPixels = false; // pixel art: no smoothing when enlarged
	bool usesGamepad = false;
	input_overlay::OverlayLook look;
};

constexpr size_t kMaxInputOverlays = 4;

constexpr int kMaxApplications = 3;
// libobs MAX_AUDIO_MIXES is 6: mix + game + mic + up to three apps.
constexpr int kMaxAudioTracks = 6;

// Peak level of one source, measured by an obs_volmeter. The volmeter
// callback runs on the audio thread; it only folds the peak into an atomic,
// and the stats thread reads-and-resets it once per second.
class LevelMeter {
public:
	LevelMeter();
	~LevelMeter();
	LevelMeter(const LevelMeter &) = delete;
	LevelMeter &operator=(const LevelMeter &) = delete;

	void attach(obs_source_t *source); // nullptr detaches
	// Loudest peak (dBFS) since the last call; -100 when silent or detached.
	float takePeakDb();

private:
	static void onLevels(void *param, const float magnitude[MAX_AUDIO_CHANNELS],
			     const float peak[MAX_AUDIO_CHANNELS], const float inputPeak[MAX_AUDIO_CHANNELS]);
	obs_volmeter_t *volmeter_ = nullptr;
	std::atomic<float> peakDb_{-100.0f};
};

class CaptureGraph {
public:
	CaptureGraph();
	~CaptureGraph();
	CaptureGraph(const CaptureGraph &) = delete;
	CaptureGraph &operator=(const CaptureGraph &) = delete;

	// Creates the scene and binds it to output channel 0.
	void build();

	// Recreates the video source when the mode changes; otherwise updates it
	// in place (keeps a game hook alive when only e.g. the cursor flag changes).
	void applyCapture(const CaptureConfig &config);
	void applyAudio(const AudioConfig &config);

	// Replaces all input overlays. Returns the ids whose image couldn't be
	// loaded. Never touches the encoders, so the replay buffer keeps running.
	std::vector<std::string> applyInputOverlays(const std::vector<InputOverlayConfig> &overlays);

	// Process- and Split-mode game sound target ("title:class:exe"); empty = none known,
	// which falls back to the desktop device. No-op in Device mode.
	void setGameAudioTarget(const std::string &windowSpec);
	void setMicMuted(bool muted);

	// Applies the latest hook state to the monitor fallback and emits
	// "captureTarget" when it changed. Called from the stats thread (see
	// engine.cpp for the locking); the hook signals themselves only set flags.
	void syncCaptureTarget();

	/// Follows a change of the Windows default microphone (stats thread,
	/// once a second). No-op unless the mic is set to "default".
	void refreshDefaultMic();

	// Split mode: goes back to recording the output device when Windows refuses
	// to record "everything but the game" (stats thread, once a second).
	void checkOtherAudio();

	// Re-fits the video sources to the canvas after a video reset.
	void fitToCanvas(uint32_t canvasWidth, uint32_t canvasHeight);

	// Releases every source and clears the output channels. Must run before
	// obs_shutdown so libobs doesn't report leaked sources.
	void teardown();

	CaptureMode mode() const { return captureConfig_.mode; }
	// Tracks the encoders must produce: mix, game, mic, then one per app
	// (minimum one app track, so the long-standing 4-track layout is kept).
	int audioTrackCount() const;
	const std::vector<std::string> &trackNames() const { return audioConfig_.trackNames; }

	// Size of the captured content; 0x0 means "no picture yet" (game not
	// hooked, window minimised, monitor id invalid).
	uint32_t contentWidth() const;
	uint32_t contentHeight() const;

	// Adds per-source peak levels (dBFS) to a stats payload.
	void collectLevels(obs_data_t *stats);

private:
	void createVideoSource(const CaptureConfig &config);
	void createFallbackSource(const CaptureConfig &config);
	void removeItem(OBSSceneItem &item, OBSSource &source);
	void placeInputOverlays();
	void updateInputOverlayGame(bool hooked, const std::string &executable);
	OBSData makeVideoSettings(const CaptureConfig &config, CaptureMode mode) const;
	void applyAudioSource(OBSSource &slot, uint32_t channel, const char *typeId, const char *name,
			      const AudioSourceConfig &config, uint32_t mixers);
	// True when the device loopback feeds the mix (device mode, or process
	// mode with no game found); apps are then kept out of track 1.
	bool desktopLoopbackInMix() const;
	// An app's sound is only added to the mix when nothing else there has it.
	bool appsJoinMix() const;
	void routeApplications();
	void applyApplications(const std::vector<AppAudioConfig> &applications);
	void applyMicFilters(const AudioSourceConfig &mic);
	void updateGameAudioRouting();

	static void onGameHooked(void *param, calldata_t *data);
	static void onGameUnhooked(void *param, calldata_t *data);

	OBSScene scene_;
	OBSScene overlayScene_; // input overlays only, on a channel above scene_
	OBSSource videoSource_;
	OBSSceneItem videoItem_;
	OBSSource fallbackSource_;
	OBSSceneItem fallbackItem_;
	struct InputOverlayItem {
		OBSSource source;
		OBSSceneItem item;
		std::string pictureKey;
		std::shared_ptr<const input_overlay::OverlayPicture> picture;
		float centerX = 0.5f;
		float centerY = 0.5f;
		float heightFraction = 0.2f;
		bool sharpPixels = false;
	};
	std::vector<InputOverlayItem> inputOverlays_;
	OBSSource desktopAudio_;
	OBSSource gameAudio_;
	OBSSource otherAudio_; // Split mode only
	bool otherAudioRefused_ = false;
	OBSSource microphone_;
	std::vector<OBSSource> appAudio_;
	CaptureConfig captureConfig_{};
	AudioConfig audioConfig_{};
	std::string gameAudioTarget_;
	// "Default" mic resolved by us, not by win-wasapi: see refreshDefaultMic.
	bool micFollowsDefault_ = false;
	std::string resolvedDefaultMicId_;
	bool hasCaptureConfig_ = false;
	uint32_t canvasWidth_ = 0;
	uint32_t canvasHeight_ = 0;

	// Hook state, written by game_capture's signals on the graphics thread and
	// read by syncCaptureTarget on the stats thread.
	std::mutex hookMutex_;
	bool hooked_ = false;
	bool hookChanged_ = true; // forces one initial captureTarget event
	std::string hookedTitle_;
	std::string hookedExecutable_;
	std::string lastTargetKind_;

	std::unique_ptr<LevelMeter> gameMeter_;
	std::unique_ptr<LevelMeter> micMeter_;
	std::vector<std::unique_ptr<LevelMeter>> appMeters_;
};

// Draws the capture without the input overlays, at canvas size. Graphics
// context required. For the Preview page while it shows overlays that aren't the
// ones in use: the recorded picture already has those in it.
void drawCaptureOnly();

const char *captureModeName(CaptureMode mode);
CaptureMode parseCaptureMode(const char *name);

} // namespace clipforge
