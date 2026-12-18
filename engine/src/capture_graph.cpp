#include "capture_graph.hpp"

#include "event_writer.hpp"
#include "plugins/app_audio/app_audio_source.hpp"
#include "plugins/other_audio/other_audio_source.hpp"

#include <algorithm>
#include <cmath>
#include <cstring>

#include <windows.h>
#include <mmdeviceapi.h>

namespace clipforge {

namespace {

// Output channels follow the OBS frontend convention (1-2 desktop, 3-5 mic)
// so log output and diagnostics read the same as in OBS Studio. Channel 2 is
// the second desktop slot in OBS; we use it for the per-process game source.
constexpr uint32_t kSceneChannel = 0;
constexpr uint32_t kDesktopChannel = 1;
constexpr uint32_t kGameChannel = 2;
constexpr uint32_t kMicChannel = 3;
constexpr uint32_t kOtherChannel = 4;
constexpr uint32_t kFirstAppChannel = 6;
// The input overlays have a scene of their own on a higher channel. libobs draws
// channels in order, so they always land on top of the capture, and the Preview
// page can draw the capture scene alone (see drawCaptureOnly).
constexpr uint32_t kInputOverlayChannel = 16;
static_assert(kInputOverlayChannel >= kFirstAppChannel + kMaxApplications && kInputOverlayChannel < MAX_CHANNELS);

constexpr uint32_t trackBit(int trackNumber)
{
	return 1u << (trackNumber - 1);
}

constexpr uint32_t kGameMixers = trackBit(1) | trackBit(2);
constexpr uint32_t kMicMixers = trackBit(1) | trackBit(3);

// Split mode's "everything but the game" is always in the mix, which makes the
// mix what you heard. It gets track 4 unless picked apps have that track.
constexpr uint32_t otherMixers(bool appsPicked)
{
	return trackBit(1) | (appsPicked ? 0u : trackBit(4));
}

// An app joins the main mix (track 1) only when game sound comes from the
// game process and Split mode isn't recording everything else. When the desktop loopback is the game source, that loopback
// already contains every app, so adding the app again would play it twice in
// the mix; the app then goes to its own track only.
constexpr uint32_t appMixers(int appIndex, bool includeInMix)
{
	return (includeInMix ? trackBit(1) : 0u) | trackBit(4 + appIndex);
}

// win-capture window specs match by executable with priority 2, so the
// game keeps being found after its title changes (level names, FPS counters).
constexpr int kMatchExecutable = 2;

constexpr float kSilentDb = -100.0f;

// "title:class:exe" -> "exe". win-capture escapes colons inside a part as #3A.
std::string executableFromWindowSpec(const std::string &spec)
{
	const size_t colon = spec.find_last_of(':');
	return colon == std::string::npos ? std::string() : spec.substr(colon + 1);
}

// Endpoint id of Windows' "Default Device" for recording (eConsole role), or
// "" if it can't be read.
//
// WHY we resolve this ourselves instead of passing "default" to OBS:
// win-wasapi maps an input "default" to the eCommunications role, i.e. the
// Default COMMUNICATION Device. Many setups (Discord, Wave Link, VB-Cable,
// Voicemod) leave that pointing at a different, often silent, device than
// the one Windows' Sound settings show as the input device. Our UI labels
// "Default (...)" with the eConsole device, so the engine must record that
// one too. Don't "simplify" this back to "default".
//
// COM is initialised per call (MTA) so it's safe from any thread; if the
// thread already has a different apartment, CoInitializeEx fails with
// RPC_E_CHANGED_MODE and we just use the existing one without uninitialising.
std::string defaultCaptureDeviceId()
{
	const HRESULT init = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
	std::string result;
	IMMDeviceEnumerator *enumerator = nullptr;
	if (SUCCEEDED(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, __uuidof(IMMDeviceEnumerator),
				       reinterpret_cast<void **>(&enumerator)))) {
		IMMDevice *device = nullptr;
		if (SUCCEEDED(enumerator->GetDefaultAudioEndpoint(eCapture, eConsole, &device))) {
			LPWSTR id = nullptr;
			if (SUCCEEDED(device->GetId(&id)) && id) {
				const int size = WideCharToMultiByte(CP_UTF8, 0, id, -1, nullptr, 0, nullptr, nullptr);
				if (size > 1) {
					result.resize(static_cast<size_t>(size - 1));
					WideCharToMultiByte(CP_UTF8, 0, id, -1, result.data(), size, nullptr, nullptr);
				}
				CoTaskMemFree(id);
			}
			device->Release();
		}
		enumerator->Release();
	}
	if (SUCCEEDED(init))
		CoUninitialize();
	return result;
}

const char *videoSourceTypeId(CaptureMode mode)
{
	switch (mode) {
	case CaptureMode::Game:
		return "game_capture";
	case CaptureMode::Window:
		return "window_capture";
	case CaptureMode::TestPattern:
		return "color_source_v3";
	default:
		return "monitor_capture";
	}
}

// Returns the first entry of a source's list property, e.g. the first
// monitor id. Used when the UI hasn't picked one yet: monitor_capture's own
// default is an invalid id that captures nothing.
std::string firstListValue(const char *sourceTypeId, const char *propertyName)
{
	OBSProperties properties = obs_get_source_properties(sourceTypeId);
	if (!properties)
		return {};
	obs_property_t *property = obs_properties_get(properties, propertyName);
	if (!property || obs_property_list_item_count(property) == 0)
		return {};
	const char *value = obs_property_list_item_string(property, 0);
	return value ? value : "";
}

} // namespace

// ---------------------------------------------------------------------------
// LevelMeter

LevelMeter::LevelMeter() : volmeter_(obs_volmeter_create(OBS_FADER_LOG))
{
	obs_volmeter_add_callback(volmeter_, onLevels, this);
}

LevelMeter::~LevelMeter()
{
	obs_volmeter_remove_callback(volmeter_, onLevels, this);
	obs_volmeter_destroy(volmeter_);
}

void LevelMeter::attach(obs_source_t *source)
{
	if (source)
		obs_volmeter_attach_source(volmeter_, source);
	else
		obs_volmeter_detach_source(volmeter_);
	peakDb_ = kSilentDb;
}

float LevelMeter::takePeakDb()
{
	return peakDb_.exchange(kSilentDb);
}

// Audio thread. inputPeak is measured BEFORE the source's volume and mute,
// so a muted mic still shows whether the right device is picked.
void LevelMeter::onLevels(void *param, const float[MAX_AUDIO_CHANNELS], const float[MAX_AUDIO_CHANNELS],
			  const float inputPeak[MAX_AUDIO_CHANNELS])
{
	auto *self = static_cast<LevelMeter *>(param);
	float loudest = kSilentDb;
	for (int channel = 0; channel < MAX_AUDIO_CHANNELS; ++channel) {
		if (std::isfinite(inputPeak[channel]))
			loudest = std::max(loudest, inputPeak[channel]);
	}
	float current = self->peakDb_.load();
	while (loudest > current && !self->peakDb_.compare_exchange_weak(current, loudest)) {
	}
}

// ---------------------------------------------------------------------------
// Capture mode names

const char *captureModeName(CaptureMode mode)
{
	switch (mode) {
	case CaptureMode::Game:
		return "game";
	case CaptureMode::Window:
		return "window";
	case CaptureMode::TestPattern:
		return "test";
	default:
		return "monitor";
	}
}

CaptureMode parseCaptureMode(const char *name)
{
	if (name && std::strcmp(name, "game") == 0)
		return CaptureMode::Game;
	if (name && std::strcmp(name, "test") == 0)
		return CaptureMode::TestPattern;
	if (name && std::strcmp(name, "window") == 0)
		return CaptureMode::Window;
	return CaptureMode::Monitor;
}

// ---------------------------------------------------------------------------
// CaptureGraph

CaptureGraph::CaptureGraph() = default;

CaptureGraph::~CaptureGraph()
{
	teardown();
}

void CaptureGraph::build()
{
	OBSSceneAutoRelease scene = obs_scene_create_private("ClipForge Scene");
	scene_ = scene.Get();
	obs_set_output_source(kSceneChannel, obs_scene_get_source(scene_));
	OBSSceneAutoRelease overlayScene = obs_scene_create_private("ClipForge Input Overlays");
	overlayScene_ = overlayScene.Get();
	obs_set_output_source(kInputOverlayChannel, obs_scene_get_source(overlayScene_));
	// Volmeters need libobs running, so they're created here, not in the
	// constructor (the graph object exists before obs_startup).
	gameMeter_ = std::make_unique<LevelMeter>();
	micMeter_ = std::make_unique<LevelMeter>();
	for (int i = 0; i < kMaxApplications; ++i)
		appMeters_.push_back(std::make_unique<LevelMeter>());
}

// game_capture emits "hooked"/"unhooked" from its tick on the graphics
// thread. Touching scene items from there risks lock-order problems with the
// scene's own mutexes, so the handlers only record the state; the stats
// thread applies it in syncCaptureTarget().
void CaptureGraph::onGameHooked(void *param, calldata_t *data)
{
	auto *self = static_cast<CaptureGraph *>(param);
	std::lock_guard lock(self->hookMutex_);
	self->hooked_ = true;
	self->hookChanged_ = true;
	const char *title = calldata_string(data, "title");
	const char *executable = calldata_string(data, "executable");
	self->hookedTitle_ = title ? title : "";
	self->hookedExecutable_ = executable ? executable : "";
}

void CaptureGraph::onGameUnhooked(void *param, calldata_t *)
{
	auto *self = static_cast<CaptureGraph *>(param);
	std::lock_guard lock(self->hookMutex_);
	self->hooked_ = false;
	self->hookChanged_ = true;
	self->hookedTitle_.clear();
	self->hookedExecutable_.clear();
}

OBSData CaptureGraph::makeVideoSettings(const CaptureConfig &config, CaptureMode mode) const
{
	OBSDataAutoRelease settings = obs_data_create();
	obs_data_set_bool(settings, "capture_cursor", config.captureCursor);

	switch (mode) {
	case CaptureMode::Monitor: {
		std::string monitorId = config.monitorId;
		if (monitorId.empty())
			monitorId = firstListValue("monitor_capture", "monitor_id");
		obs_data_set_string(settings, "monitor_id", monitorId.c_str());
		obs_data_set_int(settings, "method", config.captureMethod);
		break;
	}
	case CaptureMode::Game:
		if (config.windowSpec.empty()) {
			obs_data_set_string(settings, "capture_mode", "any_fullscreen");
		} else {
			obs_data_set_string(settings, "capture_mode", "window");
			obs_data_set_string(settings, "window", config.windowSpec.c_str());
			obs_data_set_int(settings, "priority", kMatchExecutable);
		}
		obs_data_set_bool(settings, "anti_cheat_hook", config.antiCheatHook);
		// Never capture third-party overlays (Steam, Discord) into clips.
		obs_data_set_bool(settings, "capture_overlays", false);
		break;
	case CaptureMode::Window:
		obs_data_set_string(settings, "window", config.windowSpec.c_str());
		obs_data_set_int(settings, "priority", kMatchExecutable);
		obs_data_set_int(settings, "method", config.captureMethod);
		break;
	case CaptureMode::TestPattern:
		// Solid colour at canvas size: a deterministic source for automated
		// tests and the first-run capture check, independent of displays.
		obs_data_set_int(settings, "color", 0xFF20A040); // ABGR: green
		obs_data_set_int(settings, "width", canvasWidth_ ? canvasWidth_ : 1920);
		obs_data_set_int(settings, "height", canvasHeight_ ? canvasHeight_ : 1080);
		break;
	}
	return OBSData(settings);
}

void CaptureGraph::removeItem(OBSSceneItem &item, OBSSource &source)
{
	if (source && obs_source_get_unversioned_id(source) &&
	    std::strcmp(obs_source_get_unversioned_id(source), "game_capture") == 0) {
		signal_handler_t *signals = obs_source_get_signal_handler(source);
		signal_handler_disconnect(signals, "hooked", onGameHooked, this);
		signal_handler_disconnect(signals, "unhooked", onGameUnhooked, this);
	}
	if (item)
		obs_sceneitem_remove(item);
	item = nullptr;
	source = nullptr;
}

void CaptureGraph::createFallbackSource(const CaptureConfig &config)
{
	OBSData settings = makeVideoSettings(config, CaptureMode::Monitor);
	OBSSourceAutoRelease source = obs_source_create_private("monitor_capture", "ClipForge Fallback", settings);
	if (!source) {
		blog(LOG_ERROR, "[clipforge] could not create the monitor fallback");
		return;
	}
	fallbackSource_ = source.Get();
	// Added first, so the game item added afterwards sits on top of it.
	fallbackItem_ = obs_scene_add(scene_, fallbackSource_);
}

void CaptureGraph::createVideoSource(const CaptureConfig &config)
{
	removeItem(videoItem_, videoSource_);
	removeItem(fallbackItem_, fallbackSource_);
	{
		std::lock_guard lock(hookMutex_);
		hooked_ = false;
		hookChanged_ = true;
		hookedTitle_.clear();
		hookedExecutable_.clear();
	}

	if (config.mode == CaptureMode::Game && config.fallbackToMonitor)
		createFallbackSource(config);

	OBSData settings = makeVideoSettings(config, config.mode);
	OBSSourceAutoRelease source =
		obs_source_create_private(videoSourceTypeId(config.mode), "ClipForge Video", settings);
	if (!source) {
		blog(LOG_ERROR, "[clipforge] could not create %s", videoSourceTypeId(config.mode));
		return;
	}
	videoSource_ = source.Get();

	if (config.mode == CaptureMode::Game) {
		signal_handler_t *signals = obs_source_get_signal_handler(videoSource_);
		signal_handler_connect(signals, "hooked", onGameHooked, this);
		signal_handler_connect(signals, "unhooked", onGameUnhooked, this);
	}

	// obs_scene_add returns a borrowed item reference owned by the scene.
	videoItem_ = obs_scene_add(scene_, videoSource_);
	if (canvasWidth_ && canvasHeight_)
		fitToCanvas(canvasWidth_, canvasHeight_);
}

void CaptureGraph::applyCapture(const CaptureConfig &config)
{
	const bool rebuild = !hasCaptureConfig_ || !videoSource_ || config.mode != captureConfig_.mode ||
			     config.fallbackToMonitor != captureConfig_.fallbackToMonitor;
	captureConfig_ = config;
	hasCaptureConfig_ = true;
	{
		// Window mode has no hook signals, so make the next sync look at the new window.
		std::lock_guard lock(hookMutex_);
		hookChanged_ = true;
	}

	if (rebuild) {
		createVideoSource(config);
		return;
	}
	OBSData settings = makeVideoSettings(config, config.mode);
	obs_source_update(videoSource_, settings);
	if (fallbackSource_) {
		OBSData fallbackSettings = makeVideoSettings(config, CaptureMode::Monitor);
		obs_source_update(fallbackSource_, fallbackSettings);
	}
}

void CaptureGraph::syncCaptureTarget()
{
	bool hooked = false;
	std::string title;
	std::string executable;
	{
		std::lock_guard lock(hookMutex_);
		if (!hookChanged_)
			return;
		hookChanged_ = false;
		hooked = hooked_;
		title = hookedTitle_;
		executable = hookedExecutable_;
	}

	// While a game is hooked the fallback stays hidden, so letterbox bars
	// around a 4:3 game are black rather than showing the desktop behind it.
	if (fallbackItem_)
		obs_sceneitem_set_visible(fallbackItem_, !hooked);

	updateInputOverlayGame(hooked, executable);

	const char *kind = "none";
	switch (captureConfig_.mode) {
	case CaptureMode::Game:
		kind = hooked ? "game" : (fallbackItem_ ? "monitor" : "none");
		break;
	case CaptureMode::Window:
		kind = "window";
		break;
	case CaptureMode::TestPattern:
		kind = "test";
		break;
	default:
		kind = "monitor";
		break;
	}
	OBSDataAutoRelease payload = obs_data_create();
	obs_data_set_string(payload, "kind", kind);
	obs_data_set_bool(payload, "fallback", captureConfig_.mode == CaptureMode::Game && !hooked && fallbackItem_);
	obs_data_set_string(payload, "title", title.c_str());
	obs_data_set_string(payload, "executable", executable.c_str());
	EventWriter::instance().emit("captureTarget", payload);
}

void CaptureGraph::fitToCanvas(uint32_t canvasWidth, uint32_t canvasHeight)
{
	canvasWidth_ = canvasWidth;
	canvasHeight_ = canvasHeight;
	// Scale-inner keeps the aspect ratio and letterboxes instead of
	// stretching, so a 4:3 game on a 16:9 canvas never looks distorted.
	vec2 bounds{};
	vec2_set(&bounds, static_cast<float>(canvasWidth), static_cast<float>(canvasHeight));
	vec2 origin{};
	vec2_zero(&origin);
	for (obs_sceneitem_t *item : {videoItem_.Get(), fallbackItem_.Get()}) {
		if (!item)
			continue;
		obs_sceneitem_set_pos(item, &origin);
		obs_sceneitem_set_bounds_type(item, OBS_BOUNDS_SCALE_INNER);
		obs_sceneitem_set_bounds_alignment(item, OBS_ALIGN_CENTER);
		obs_sceneitem_set_bounds(item, &bounds);
	}
	placeInputOverlays();
}

void CaptureGraph::updateInputOverlayGame(bool hooked, const std::string &executable)
{
	// A window the user picked by hand counts as the game. The monitor never
	// does: overlays there are only drawn with "Always".
	std::string game;
	if (captureConfig_.mode == CaptureMode::Game && hooked)
		game = executable;
	else if (captureConfig_.mode == CaptureMode::Window)
		game = executableFromWindowSpec(captureConfig_.windowSpec);
	input_overlay::InputHub::instance().setGame(game);
}

std::vector<std::string> CaptureGraph::applyInputOverlays(const std::vector<InputOverlayConfig> &overlays)
{
	std::vector<std::string> failed;
	if (!overlayScene_)
		return failed;
	const size_t count = std::min(overlays.size(), kMaxInputOverlays);

	// Keeps loaded pictures alive while slots move, e.g. after the first
	// overlay was removed, so nothing is decoded twice.
	const std::vector<InputOverlayItem> previous = inputOverlays_;
	while (inputOverlays_.size() > count) {
		obs_sceneitem_remove(inputOverlays_.back().item);
		inputOverlays_.pop_back();
	}

	input_overlay::PadModes pads{};
	bool outsideGames = false;
	for (size_t i = 0; i < count; ++i) {
		const InputOverlayConfig &config = overlays[i];
		if (i >= inputOverlays_.size()) {
			OBSSourceAutoRelease source =
				obs_source_create_private(input_overlay::kSourceId, "ClipForge Input Overlay", nullptr);
			if (!source) {
				failed.push_back(config.id);
				break;
			}
			InputOverlayItem slot;
			slot.source = source.Get();
			slot.item = obs_scene_add(overlayScene_, slot.source);
			inputOverlays_.push_back(std::move(slot));
		}

		InputOverlayItem &slot = inputOverlays_[i];
		if (slot.pictureKey != config.pictureKey) {
			const auto known = std::find_if(previous.begin(), previous.end(), [&](const InputOverlayItem &item) {
				return item.pictureKey == config.pictureKey;
			});
			slot.picture = known != previous.end()
					       ? known->picture
					       : std::make_shared<const input_overlay::OverlayPicture>(
							 config.imagePath, config.width, config.height, config.elements);
			slot.pictureKey = config.pictureKey;
		}
		if (!slot.picture || !slot.picture->loaded())
			failed.push_back(config.id);
		slot.centerX = config.centerX;
		slot.centerY = config.centerY;
		slot.heightFraction = config.heightFraction;
		slot.sharpPixels = config.sharpPixels;
		input_overlay::setContent(slot.source, slot.picture, config.look);
		if (config.usesGamepad)
			pads[static_cast<size_t>(config.look.padMode)] = true;
		outsideGames = outsideGames || config.look.always;
	}
	// The raw input thread also checks which window has the focus, so it runs
	// for controller-only overlays too.
	input_overlay::InputHub::instance().configure(count > 0, pads, outsideGames);
	placeInputOverlays();
	return failed;
}

void CaptureGraph::placeInputOverlays()
{
	for (const InputOverlayItem &slot : inputOverlays_) {
		if (!slot.picture || !slot.picture->height() || !canvasHeight_)
			continue;
		const float scale = slot.heightFraction * static_cast<float>(canvasHeight_) /
				    static_cast<float>(slot.picture->height());
		vec2 position{};
		vec2_set(&position, slot.centerX * static_cast<float>(canvasWidth_),
			 slot.centerY * static_cast<float>(canvasHeight_));
		vec2 scaling{};
		vec2_set(&scaling, scale, scale);
		obs_sceneitem_set_alignment(slot.item, OBS_ALIGN_CENTER);
		obs_sceneitem_set_pos(slot.item, &position);
		obs_sceneitem_set_scale(slot.item, &scaling);
		// Any filter makes libobs draw the overlay at its own size first and
		// scale the result, so neighboring pictures can't bleed into a key.
		const bool keepPixels = slot.sharpPixels && scale > 1.0f;
		obs_sceneitem_set_scale_filter(slot.item, keepPixels ? OBS_SCALE_POINT : OBS_SCALE_BICUBIC);
		obs_sceneitem_set_order(slot.item, OBS_ORDER_MOVE_TOP);
	}
}

void CaptureGraph::applyAudioSource(OBSSource &slot, uint32_t channel, const char *typeId, const char *name,
				    const AudioSourceConfig &config, uint32_t mixers)
{
	if (!config.enabled) {
		obs_set_output_source(channel, nullptr);
		slot = nullptr;
		return;
	}

	OBSDataAutoRelease settings = obs_data_create();
	obs_data_set_string(settings, "device_id", config.deviceId.empty() ? "default" : config.deviceId.c_str());

	// Before the source is heard or changes device, so a muted mic is never
	// live in between.
	const auto applyLevels = [&](obs_source_t *source) {
		obs_source_set_audio_mixers(source, mixers);
		obs_source_set_volume(source, config.volume);
		obs_source_set_muted(source, config.muted);
	};
	if (!slot) {
		OBSSourceAutoRelease source = obs_source_create(typeId, name, settings, nullptr);
		if (!source) {
			blog(LOG_ERROR, "[clipforge] could not create %s", typeId);
			return;
		}
		slot = source.Get();
		applyLevels(slot);
		obs_set_output_source(channel, slot);
	} else {
		// Updating in place: WASAPI sources reconnect to the new endpoint
		// themselves and recover when a headset is unplugged/replugged.
		applyLevels(slot);
		obs_source_update(slot, settings);
	}
}

// Decides which source feeds the game track. In Process and Split mode with a
// known game, the per-process source does, and the device loopback stays alive
// but is routed to no track (mixers = 0) so switching back is instant. Split
// mode then adds the other half, everything but the game; without it, Split
// records the device, because a mix without voice chat would be worse.
void CaptureGraph::updateGameAudioRouting()
{
	const AudioSourceConfig &game = audioConfig_.desktop;
	const bool split = audioConfig_.gameAudioMode == GameAudioMode::Split;
	const bool wantProcess = game.enabled && audioConfig_.gameAudioMode != GameAudioMode::Device &&
				 !gameAudioTarget_.empty() && !(split && otherAudioRefused_);

	if (!wantProcess) {
		obs_set_output_source(kGameChannel, nullptr);
		gameAudio_ = nullptr;
	} else {
		OBSDataAutoRelease settings = obs_data_create();
		obs_data_set_string(settings, "window", gameAudioTarget_.c_str());
		obs_data_set_int(settings, "priority", kMatchExecutable);
		if (!gameAudio_) {
			// Per-process capture needs Windows 10 2004+. The type is simply
			// not registered on older systems: report it and use the device.
			OBSSourceAutoRelease source = obs_source_create("wasapi_process_output_capture",
									"ClipForge Game Audio", settings, nullptr);
			if (source) {
				gameAudio_ = source.Get();
				obs_set_output_source(kGameChannel, gameAudio_);
			} else {
				EventWriter::instance().emit("processAudioUnavailable");
			}
		} else {
			obs_source_update(gameAudio_, settings);
		}
		if (gameAudio_) {
			obs_source_set_audio_mixers(gameAudio_, kGameMixers);
			obs_source_set_volume(gameAudio_, game.volume);
			obs_source_set_muted(gameAudio_, game.muted);
		}
	}

	if (split && gameAudio_) {
		OBSDataAutoRelease settings = obs_data_create();
		obs_data_set_string(settings, "window", gameAudioTarget_.c_str());
		if (!otherAudio_) {
			OBSSourceAutoRelease source =
				obs_source_create(other_audio::kSourceId, "ClipForge Other Audio", settings, nullptr);
			otherAudio_ = source.Get();
			obs_set_output_source(kOtherChannel, otherAudio_);
		} else {
			obs_source_update(otherAudio_, settings);
		}
		// One "game sound" setting covers everything the PC plays.
		obs_source_set_volume(otherAudio_, game.volume);
		obs_source_set_muted(otherAudio_, game.muted);
	} else {
		obs_set_output_source(kOtherChannel, nullptr);
		otherAudio_ = nullptr;
	}

	if (desktopAudio_)
		obs_source_set_audio_mixers(desktopAudio_, gameAudio_ ? 0u : kGameMixers);
	if (gameMeter_)
		gameMeter_->attach(gameAudio_ ? gameAudio_.Get() : desktopAudio_.Get());
	routeApplications();
}

bool CaptureGraph::desktopLoopbackInMix() const
{
	return desktopAudio_ && !gameAudio_;
}

bool CaptureGraph::appsJoinMix() const
{
	return !desktopLoopbackInMix() && !otherAudio_;
}

void CaptureGraph::routeApplications()
{
	for (size_t i = 0; i < appAudio_.size(); ++i)
		obs_source_set_audio_mixers(appAudio_[i], appMixers(static_cast<int>(i), appsJoinMix()));
	if (otherAudio_)
		obs_source_set_audio_mixers(otherAudio_, otherMixers(!audioConfig_.applications.empty()));
}

void CaptureGraph::checkOtherAudio()
{
	if (!otherAudio_ || other_audio::state(otherAudio_) != other_audio::State::Failed)
		return;
	otherAudioRefused_ = true;
	updateGameAudioRouting();
	EventWriter::instance().emit("otherAudioUnavailable");
}

void CaptureGraph::applyApplications(const std::vector<AppAudioConfig> &applications)
{
	const size_t wanted = std::min<size_t>(applications.size(), kMaxApplications);
	// Drop sources beyond the new count first; channels are released so the
	// mixer stops pulling them.
	while (appAudio_.size() > wanted) {
		const size_t index = appAudio_.size() - 1;
		obs_set_output_source(kFirstAppChannel + static_cast<uint32_t>(index), nullptr);
		if (index < appMeters_.size())
			appMeters_[index]->attach(nullptr);
		appAudio_.pop_back();
	}
	for (size_t i = 0; i < wanted; ++i) {
		OBSDataAutoRelease settings = obs_data_create();
		obs_data_set_string(settings, "window", applications[i].windowSpec.c_str());
		obs_data_set_int(settings, "priority", kMatchExecutable);
		if (i >= appAudio_.size()) {
			const std::string name = "ClipForge App Audio " + std::to_string(i + 1);
			// ClipForge's own source finds the app without a window (closed to the
			// tray) and records every copy. It uses the same Windows API as OBS's
			// per-process capture, which is only registered where that API exists.
			OBSSourceAutoRelease source =
				obs_source_get_display_name("wasapi_process_output_capture")
					? obs_source_create(app_audio::kSourceId, name.c_str(), settings, nullptr)
					: nullptr;
			if (!source) {
				EventWriter::instance().emit("appAudioUnavailable");
				return;
			}
			appAudio_.emplace_back(source.Get());
			obs_set_output_source(kFirstAppChannel + static_cast<uint32_t>(i), appAudio_[i]);
		} else {
			obs_source_update(appAudio_[i], settings);
		}
		obs_source_set_audio_mixers(appAudio_[i], appMixers(static_cast<int>(i), appsJoinMix()));
		obs_source_set_volume(appAudio_[i], applications[i].volume);
		if (i < appMeters_.size())
			appMeters_[i]->attach(appAudio_[i]);
	}
}

void CaptureGraph::applyAudio(const AudioConfig &config)
{
	audioConfig_ = config;
	otherAudioRefused_ = false; // changing a setting is a reason to try again
	if (config.gameAudioMode == GameAudioMode::Device)
		gameAudioTarget_.clear();
	applyAudioSource(desktopAudio_, kDesktopChannel, "wasapi_output_capture", "ClipForge Desktop Audio",
			 config.desktop, kGameMixers);
	updateGameAudioRouting();
	AudioSourceConfig mic = config.microphone;
	micFollowsDefault_ = mic.deviceId.empty() || mic.deviceId == "default";
	resolvedDefaultMicId_.clear();
	if (micFollowsDefault_) {
		// Falls back to win-wasapi's own "default" if Windows won't say.
		resolvedDefaultMicId_ = defaultCaptureDeviceId();
		if (!resolvedDefaultMicId_.empty())
			mic.deviceId = resolvedDefaultMicId_;
	}
	applyAudioSource(microphone_, kMicChannel, "wasapi_input_capture", "ClipForge Microphone", mic, kMicMixers);
	if (micMeter_)
		micMeter_->attach(microphone_);
	applyMicFilters(mic);
	applyApplications(config.applications);
}

// Mic clean-up, as OBS's own filters on the mic source. Suppression comes first,
// so the gate opens and closes on the cleaned-up sound. obs-filters is an
// optional module: without it the toggles do nothing and the log says so.
void CaptureGraph::applyMicFilters(const AudioSourceConfig &mic)
{
	if (!microphone_)
		return;
	constexpr const char *kSuppression = "ClipForge Noise Suppression";
	constexpr const char *kGate = "ClipForge Noise Gate";

	const auto remove = [&](const char *name) {
		if (OBSSourceAutoRelease filter = obs_source_get_filter_by_name(microphone_, name)) {
			obs_source_filter_remove(microphone_, filter);
			blog(LOG_INFO, "[clipforge] mic: %s off", name);
		}
	};
	const auto add = [&](const char *name, const char *typeId, obs_data_t *settings) {
		OBSSourceAutoRelease filter = obs_source_create_private(typeId, name, settings);
		if (!filter) {
			blog(LOG_WARNING, "[clipforge] could not add %s (is obs-filters missing?)", typeId);
			return;
		}
		obs_source_filter_add(microphone_, filter);
		blog(LOG_INFO, "[clipforge] mic: %s on", name);
	};

	OBSSourceAutoRelease suppression = obs_source_get_filter_by_name(microphone_, kSuppression);
	const bool addingSuppression = mic.noiseSuppression && !suppression;
	if (addingSuppression) {
		OBSDataAutoRelease settings = obs_data_create();
		obs_data_set_string(settings, "method", "rnnoise"); // better than Speex on voice, and cheap
		add(kSuppression, "noise_suppress_filter", settings);
	} else if (!mic.noiseSuppression && suppression) {
		remove(kSuppression);
	}

	OBSSourceAutoRelease gate = obs_source_get_filter_by_name(microphone_, kGate);
	// A gate added earlier would now sit before the new suppression: add it again after it.
	if (gate && (!mic.noiseGate || addingSuppression))
		remove(kGate);
	if (mic.noiseGate && (!gate || addingSuppression))
		add(kGate, "noise_gate_filter", nullptr); // OBS's defaults: opens at -26 dB, closes at -32 dB
}

void CaptureGraph::setGameAudioTarget(const std::string &windowSpec)
{
	if (audioConfig_.gameAudioMode == GameAudioMode::Device || windowSpec == gameAudioTarget_)
		return;
	gameAudioTarget_ = windowSpec;
	updateGameAudioRouting();
}

void CaptureGraph::refreshDefaultMic()
{
	if (!micFollowsDefault_ || !microphone_)
		return;
	const std::string id = defaultCaptureDeviceId();
	if (id.empty() || id == resolvedDefaultMicId_)
		return;
	resolvedDefaultMicId_ = id;
	OBSDataAutoRelease settings = obs_data_create();
	obs_data_set_string(settings, "device_id", id.c_str());
	// win-wasapi reconnects to the new endpoint on update.
	obs_source_update(microphone_, settings);
	blog(LOG_INFO, "[clipforge] default microphone changed");
}

void CaptureGraph::setMicMuted(bool muted)
{
	audioConfig_.microphone.muted = muted;
	if (microphone_)
		obs_source_set_muted(microphone_, muted);
}

int CaptureGraph::audioTrackCount() const
{
	const int apps = static_cast<int>(std::min<size_t>(audioConfig_.applications.size(), kMaxApplications));
	return 3 + std::max(1, apps);
}

void CaptureGraph::collectLevels(obs_data_t *stats)
{
	OBSDataAutoRelease levels = obs_data_create();
	if (gameMeter_)
		obs_data_set_double(levels, "game", gameMeter_->takePeakDb());
	if (micMeter_)
		obs_data_set_double(levels, "mic", micMeter_->takePeakDb());
	OBSDataArrayAutoRelease apps = obs_data_array_create();
	for (size_t i = 0; i < appAudio_.size() && i < appMeters_.size(); ++i) {
		OBSDataAutoRelease item = obs_data_create();
		obs_data_set_double(item, "peakDb", appMeters_[i]->takePeakDb());
		obs_data_array_push_back(apps, item);
	}
	obs_data_set_array(levels, "apps", apps);
	obs_data_set_string(levels, "gameSource", gameAudio_ ? "process" : "device");
	obs_data_set_obj(stats, "audioLevels", levels);
}

uint32_t CaptureGraph::contentWidth() const
{
	const uint32_t width = videoSource_ ? obs_source_get_width(videoSource_) : 0;
	if (width == 0 && fallbackSource_)
		return obs_source_get_width(fallbackSource_);
	return width;
}

uint32_t CaptureGraph::contentHeight() const
{
	const uint32_t height = videoSource_ ? obs_source_get_height(videoSource_) : 0;
	if (height == 0 && fallbackSource_)
		return obs_source_get_height(fallbackSource_);
	return height;
}

void CaptureGraph::teardown()
{
	// Idempotent: Engine::shutdown() tears down before obs_shutdown(), and the
	// destructor runs again afterwards. Touching output channels once libobs
	// is gone is an access violation, so bail if nothing was ever built.
	if (!scene_)
		return;
	// Meters first: they hold references into the sources' audio callbacks.
	gameMeter_.reset();
	micMeter_.reset();
	appMeters_.clear();
	for (uint32_t channel = 0; channel < MAX_CHANNELS; ++channel)
		obs_set_output_source(channel, nullptr);
	removeItem(videoItem_, videoSource_);
	removeItem(fallbackItem_, fallbackSource_);
	// Pictures own textures, so they have to go before obs_shutdown.
	input_overlay::InputHub::instance().stop();
	for (InputOverlayItem &slot : inputOverlays_)
		obs_sceneitem_remove(slot.item);
	inputOverlays_.clear();
	desktopAudio_ = nullptr;
	gameAudio_ = nullptr;
	otherAudio_ = nullptr;
	microphone_ = nullptr;
	micFollowsDefault_ = false;
	resolvedDefaultMicId_.clear();
	appAudio_.clear();
	overlayScene_ = nullptr;
	scene_ = nullptr;
}

void drawCaptureOnly()
{
	OBSSourceAutoRelease capture = obs_get_output_source(kSceneChannel);
	if (capture)
		obs_source_video_render(capture);
}

} // namespace clipforge
