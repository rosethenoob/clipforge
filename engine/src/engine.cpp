#include "engine.hpp"

#include "event_writer.hpp"
#include "screenshot.hpp"
#include "plugins/input_overlay/controller_shortcut.hpp"
#include "utf8.hpp"

#include <algorithm>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string_view>
#include <unordered_map>

namespace clipforge {

namespace {

constexpr const char *kEngineProtocolVersion = "1";

// Graceful recording stop waits for the muxer to write the MKV trailer.
// Bounded so a hung encoder can't keep the process alive forever.
constexpr auto kRecordingStopTimeout = std::chrono::seconds(15);

// The largest bundled overlay preset is 2048 pixels wide.
constexpr long long kMaxOverlayPixels = 8192;

OBSDataAutoRelease getObject(obs_data_t *data, const char *name)
{
	return OBSDataAutoRelease(obs_data_has_user_value(data, name) ? obs_data_get_obj(data, name) : nullptr);
}

std::string getString(obs_data_t *data, const char *name, const char *fallback = "")
{
	if (!obs_data_has_user_value(data, name))
		return fallback;
	const char *value = obs_data_get_string(data, name);
	return value ? value : fallback;
}

long long getInt(obs_data_t *data, const char *name, long long fallback)
{
	return obs_data_has_user_value(data, name) ? obs_data_get_int(data, name) : fallback;
}

double getDouble(obs_data_t *data, const char *name, double fallback)
{
	return obs_data_has_user_value(data, name) ? obs_data_get_double(data, name) : fallback;
}

bool getBool(obs_data_t *data, const char *name, bool fallback)
{
	return obs_data_has_user_value(data, name) ? obs_data_get_bool(data, name) : fallback;
}

uint32_t clampDimension(long long value, uint32_t fallback)
{
	// 7680 = 8K; anything outside this range is a corrupt config, not a wish.
	if (value < 128 || value > 7680)
		return fallback;
	// NV12 needs even dimensions; odd sizes make libobs reject the reset.
	return static_cast<uint32_t>(value) & ~1u;
}

VideoConfig parseVideo(obs_data_t *video, const VideoConfig &current)
{
	VideoConfig config = current;
	config.baseWidth = clampDimension(getInt(video, "baseWidth", current.baseWidth), current.baseWidth);
	config.baseHeight = clampDimension(getInt(video, "baseHeight", current.baseHeight), current.baseHeight);
	config.outputWidth = clampDimension(getInt(video, "outputWidth", current.outputWidth), current.outputWidth);
	config.outputHeight = clampDimension(getInt(video, "outputHeight", current.outputHeight), current.outputHeight);
	const long long fps = getInt(video, "fps", current.fps);
	config.fps = (fps >= 10 && fps <= 240) ? static_cast<uint32_t>(fps) : current.fps;
	const long long adapter = getInt(video, "adapter", current.adapterIndex);
	config.adapterIndex = adapter >= 0 && adapter < 16 ? static_cast<uint32_t>(adapter) : 0;
	return config;
}

CaptureConfig parseCapture(obs_data_t *capture)
{
	CaptureConfig config;
	config.mode = parseCaptureMode(obs_data_get_string(capture, "mode"));
	config.monitorId = getString(capture, "monitorId");
	config.windowSpec = getString(capture, "window");
	config.captureCursor = getBool(capture, "captureCursor", true);
	config.antiCheatHook = getBool(capture, "antiCheatHook", true);
	config.fallbackToMonitor = getBool(capture, "fallbackToMonitor", true);
	const long long method = getInt(capture, "method", 0);
	config.captureMethod = method >= 0 && method <= 2 ? static_cast<int>(method) : 0;
	return config;
}

AudioSourceConfig parseAudioSource(obs_data_t *source)
{
	AudioSourceConfig config;
	if (!source)
		return config;
	config.enabled = getBool(source, "enabled", true);
	config.deviceId = getString(source, "deviceId", "default");
	const double volume = getDouble(source, "volume", 1.0);
	config.volume = static_cast<float>(volume < 0.0 ? 0.0 : (volume > 2.0 ? 2.0 : volume));
	config.muted = getBool(source, "muted", false);
	config.noiseSuppression = getBool(source, "noiseSuppression", false);
	config.noiseGate = getBool(source, "noiseGate", false);
	return config;
}

AudioConfig parseAudio(obs_data_t *audio)
{
	AudioConfig config;
	OBSDataAutoRelease desktop = getObject(audio, "desktop");
	OBSDataAutoRelease microphone = getObject(audio, "microphone");
	config.desktop = parseAudioSource(desktop);
	config.microphone = parseAudioSource(microphone);
	const std::string mode = getString(audio, "gameAudioMode", "device");
	config.gameAudioMode = mode == "split"     ? GameAudioMode::Split
			       : mode == "process" ? GameAudioMode::Process
						   : GameAudioMode::Device;
	OBSDataArrayAutoRelease names =
		obs_data_has_user_value(audio, "trackNames") ? obs_data_get_array(audio, "trackNames") : nullptr;
	for (size_t i = 0; names && i < obs_data_array_count(names) && i < kMaxAudioTracks; ++i) {
		OBSDataAutoRelease item = obs_data_array_item(names, i);
		config.trackNames.push_back(getString(item, "name"));
	}
	OBSDataArrayAutoRelease applications =
		obs_data_has_user_value(audio, "applications") ? obs_data_get_array(audio, "applications") : nullptr;
	const size_t count = applications ? obs_data_array_count(applications) : 0;
	for (size_t i = 0; i < count && config.applications.size() < kMaxApplications; ++i) {
		OBSDataAutoRelease item = obs_data_array_item(applications, i);
		AppAudioConfig app;
		app.windowSpec = getString(item, "window");
		const double volume = getDouble(item, "volume", 1.0);
		app.volume = static_cast<float>(volume < 0.0 ? 0.0 : (volume > 2.0 ? 2.0 : volume));
		if (!app.windowSpec.empty())
			config.applications.push_back(app);
	}
	return config;
}

EncoderConfig parseEncoder(obs_data_t *encoder)
{
	EncoderConfig config;
	config.preferredId = getString(encoder, "id");
	const std::string rateControl = getString(encoder, "rateControl", "CBR");
	config.rateControl = rateControl == "CQP" ? RateControl::Cqp
			     : rateControl == "VBR" ? RateControl::Vbr
						    : RateControl::Cbr;
	const long long bitrate = getInt(encoder, "bitrateKbps", config.bitrateKbps);
	config.bitrateKbps = static_cast<int>(bitrate < 1000 ? 1000 : (bitrate > 200000 ? 200000 : bitrate));
	const long long cqp = getInt(encoder, "cqp", config.cqp);
	config.cqp = static_cast<int>(cqp < 1 ? 1 : (cqp > 51 ? 51 : cqp));
	config.qualityPreset = getString(encoder, "preset", "balanced");
	const long long audioBitrate = getInt(encoder, "audioBitrateKbps", config.audioBitrateKbps);
	config.audioBitrateKbps = static_cast<int>(audioBitrate < 64 ? 64 : (audioBitrate > 320 ? 320 : audioBitrate));
	return config;
}

std::wstring utf8ToWide(const std::string &text)
{
	return utf8ToPath(text).wstring();
}

} // namespace

Engine::Engine(std::filesystem::path runtimeRoot, std::filesystem::path dataDir)
	: runtimeRoot_(std::move(runtimeRoot)), dataDir_(std::move(dataDir))
{
}

Engine::~Engine()
{
	shutdown();
}

bool Engine::handle(obs_data_t *command)
{
	static const std::unordered_map<std::string_view, Handler> handlers = {
		{"init", &Engine::cmdInit},
		{"configure", &Engine::cmdConfigure},
		{"startReplay", &Engine::cmdStartReplay},
		{"stopReplay", &Engine::cmdStopReplay},
		{"saveReplay", &Engine::cmdSaveReplay},
		{"startRecording", &Engine::cmdStartRecording},
		{"stopRecording", &Engine::cmdStopRecording},
		{"screenshot", &Engine::cmdScreenshot},
		{"listOptions", &Engine::cmdListOptions},
		{"listEncoders", &Engine::cmdListEncoders},
		{"stats", &Engine::cmdStats},
		{"setMuted", &Engine::cmdSetMuted},
		{"setGameAudio", &Engine::cmdSetGameAudio},
		{"previewFrame", &Engine::cmdPreviewFrame},
		{"startPreview", &Engine::cmdStartPreview},
		{"stopPreview", &Engine::cmdStopPreview},
		{"setPreviewOverlays", &Engine::cmdSetPreviewOverlays},
		{"setInputOverlays", &Engine::cmdSetInputOverlays},
		{"listGamepads", &Engine::cmdListGamepads},
		{"controllerShortcut", &Engine::cmdControllerShortcut},
		{"simulateGpuLoss", &Engine::cmdSimulateGpuLoss},
	};

	const long long requestId = obs_data_get_int(command, "requestId");
	const char *name = obs_data_get_string(command, "cmd");
	if (std::strcmp(name, "shutdown") == 0) {
		shutdown();
		EventWriter::instance().reply(requestId, true);
		return false;
	}
	const auto handler = handlers.find(name);
	if (handler == handlers.end()) {
		EventWriter::instance().reply(requestId, false, nullptr, "Unknown command.");
		return true;
	}
	(this->*handler->second)(requestId, command);
	return true;
}

bool Engine::requireStarted(long long requestId)
{
	if (session_.started())
		return true;
	EventWriter::instance().reply(requestId, false, nullptr, "The capture engine hasn't started yet.");
	return false;
}

void Engine::cmdInit(long long requestId, obs_data_t *args)
{
	if (session_.started()) {
		EventWriter::instance().reply(requestId, true);
		return;
	}
	OBSDataAutoRelease videoArgs = getObject(args, "video");
	const VideoConfig video = videoArgs ? parseVideo(videoArgs, VideoConfig{}) : VideoConfig{};

	std::string error;
	if (!session_.start(runtimeRoot_, dataDir_, video, error)) {
		EventWriter::instance().reply(requestId, false, nullptr, error.c_str());
		return;
	}
	{
		std::lock_guard lock(graphMutex_);
		graph_.build();
		graph_.fitToCanvas(video.baseWidth, video.baseHeight);
	}
	cpuInfo_ = os_cpu_usage_info_start();

	statsRunning_ = true;
	statsThread_ = std::thread(&Engine::statsLoop, this);

	OBSDataAutoRelease result = obs_data_create();
	obs_data_set_string(result, "obsVersion", obs_get_version_string());
	obs_data_set_string(result, "protocol", kEngineProtocolVersion);
	OBSDataArrayAutoRelease missing = obs_data_array_create();
	for (const auto &module : session_.modules().missingOptional) {
		OBSDataAutoRelease item = obs_data_create();
		obs_data_set_string(item, "name", module.c_str());
		obs_data_array_push_back(missing, item);
	}
	obs_data_set_array(result, "missingModules", missing);
	// Per-process audio (Windows 10 2004+) decides whether "just the game"
	// sound is offered; the source type is only registered when supported.
	bool processAudio = false;
	const char *typeId = nullptr;
	for (size_t i = 0; obs_enum_source_types(i, &typeId); ++i) {
		if (std::strcmp(typeId, "wasapi_process_output_capture") == 0)
			processAudio = true;
	}
	obs_data_set_bool(result, "processAudio", processAudio);
	EventWriter::instance().reply(requestId, true, result);
}

void Engine::cmdConfigure(long long requestId, obs_data_t *args)
{
	if (!requireStarted(requestId))
		return;
	std::string error;
	const bool outputsActive = outputs_.replayActive() || outputs_.recordingActive();

	// Order matters: video reset first (it invalidates encoder bindings),
	// then sources, then encoders.
	if (OBSDataAutoRelease video = getObject(args, "video")) {
		const VideoConfig next = parseVideo(video, session_.video());
		const VideoConfig &current = session_.video();
		const bool changed = !session_.videoReady() || next.baseWidth != current.baseWidth || next.baseHeight != current.baseHeight ||
				     next.outputWidth != current.outputWidth ||
				     next.outputHeight != current.outputHeight || next.fps != current.fps ||
				     next.adapterIndex != current.adapterIndex;
		if (changed) {
			if (outputsActive) {
				EventWriter::instance().reply(requestId, false, nullptr,
							      "Stop instant replay and recording before changing resolution or FPS.");
				return;
			}
			// The shared textures belong to the device that is about to be
			// rebuilt. The UI opens a new stream when it sees the event.
			const bool previewWasActive = preview_.active();
			preview_.stop();
			bool resetOk = false;
			{
				// The stats thread reads the video output that a reset frees.
				std::lock_guard lock(graphMutex_);
				resetOk = session_.resetVideo(next, error);
				if (resetOk)
					graph_.fitToCanvas(next.baseWidth, next.baseHeight);
			}
			if (resetOk || !session_.videoReady())
				outputs_.dropEncoders();
			if (previewWasActive)
				EventWriter::instance().emit("previewReset");
			if (!resetOk) {
				EventWriter::instance().reply(requestId, false, nullptr, error.c_str());
				return;
			}
		}
	}
	int audioTracks = 4;
	{
		std::lock_guard lock(graphMutex_);
		if (OBSDataAutoRelease capture = getObject(args, "capture"))
			graph_.applyCapture(parseCapture(capture));
		if (OBSDataAutoRelease audio = getObject(args, "audio"))
			graph_.applyAudio(parseAudio(audio));
		audioTracks = graph_.audioTrackCount();
	}
	if (OBSDataAutoRelease encoder = getObject(args, "encoder")) {
		EncoderConfig encoderConfig = parseEncoder(encoder);
		encoderConfig.audioTracks = audioTracks;
		if (!outputs_.configureEncoders(encoderConfig, error)) {
			EventWriter::instance().reply(requestId, false, nullptr, error.c_str());
			return;
		}
	}

	{
		std::lock_guard lock(graphMutex_);
		outputs_.nameAudioTracks(graph_.trackNames());
	}

	OBSDataAutoRelease result = obs_data_create();
	obs_data_set_string(result, "videoEncoder", outputs_.videoEncoderId().c_str());
	EventWriter::instance().reply(requestId, true, result);
}

void Engine::cmdStartReplay(long long requestId, obs_data_t *args)
{
	if (!requireStarted(requestId))
		return;
	ReplayConfig config;
	const long long seconds = getInt(args, "maxSeconds", config.maxSeconds);
	config.maxSeconds = static_cast<int>(seconds < 5 ? 5 : (seconds > 3600 ? 3600 : seconds));
	const long long megabytes = getInt(args, "maxMegabytes", config.maxMegabytes);
	config.maxMegabytes = static_cast<int>(megabytes < 64 ? 64 : (megabytes > 16384 ? 16384 : megabytes));
	config.cacheDirectory = getString(args, "cacheDirectory", pathToUtf8(dataDir_ / "replay-cache").c_str());

	std::string error;
	if (!outputs_.startReplay(config, error)) {
		EventWriter::instance().reply(requestId, false, nullptr, error.c_str());
		return;
	}
	OBSDataAutoRelease state = obs_data_create();
	obs_data_set_bool(state, "active", true);
	EventWriter::instance().emit("replayState", state);
	EventWriter::instance().reply(requestId, true);
}

void Engine::cmdStopReplay(long long requestId, obs_data_t *)
{
	if (!requireStarted(requestId))
		return;
	outputs_.stopReplay();
	EventWriter::instance().reply(requestId, true);
}

void Engine::cmdSaveReplay(long long requestId, obs_data_t *args)
{
	if (!requireStarted(requestId))
		return;
	const std::string saveId = getString(args, "saveId");
	if (saveId.empty()) {
		EventWriter::instance().reply(requestId, false, nullptr, "saveId is required.");
		return;
	}
	std::string error;
	if (!outputs_.requestSave(saveId, error)) {
		EventWriter::instance().reply(requestId, false, nullptr, error.c_str());
		return;
	}
	OBSDataAutoRelease result = obs_data_create();
	obs_data_set_double(result, "bufferedSeconds", outputs_.bufferedSeconds());
	EventWriter::instance().reply(requestId, true, result);
}

void Engine::cmdStartRecording(long long requestId, obs_data_t *args)
{
	if (!requireStarted(requestId))
		return;
	const std::string path = getString(args, "path");
	if (path.empty()) {
		EventWriter::instance().reply(requestId, false, nullptr, "path is required.");
		return;
	}
	std::error_code ec;
	std::filesystem::create_directories(utf8ToPath(path).parent_path(), ec);
	std::string error;
	if (!outputs_.startRecording(path, error)) {
		EventWriter::instance().reply(requestId, false, nullptr, error.c_str());
		return;
	}
	OBSDataAutoRelease state = obs_data_create();
	obs_data_set_bool(state, "active", true);
	obs_data_set_string(state, "path", path.c_str());
	EventWriter::instance().emit("recordingState", state);
	EventWriter::instance().reply(requestId, true);
}

void Engine::cmdStopRecording(long long requestId, obs_data_t *)
{
	if (!requireStarted(requestId))
		return;
	outputs_.stopRecording();
	EventWriter::instance().reply(requestId, true);
}

void Engine::cmdScreenshot(long long requestId, obs_data_t *args)
{
	if (!requireStarted(requestId))
		return;
	const std::string path = getString(args, "path");
	if (path.empty()) {
		EventWriter::instance().reply(requestId, false, nullptr, "path is required.");
		return;
	}
	const ImageFormat format = getString(args, "format", "png") == "jpg" ? ImageFormat::Jpeg : ImageFormat::Png;
	const int quality = static_cast<int>(getInt(args, "quality", 92));
	std::string error;
	if (!saveScreenshot(utf8ToWide(path), format, quality, error)) {
		EventWriter::instance().reply(requestId, false, nullptr, error.c_str());
		return;
	}
	OBSDataAutoRelease result = obs_data_create();
	obs_data_set_string(result, "path", path.c_str());
	EventWriter::instance().reply(requestId, true, result);
}

void Engine::cmdSetMuted(long long requestId, obs_data_t *args)
{
	if (!requireStarted(requestId))
		return;
	if (getString(args, "source") != "microphone") {
		EventWriter::instance().reply(requestId, false, nullptr, "Only the microphone can be muted this way.");
		return;
	}
	{
		std::lock_guard lock(graphMutex_);
		graph_.setMicMuted(getBool(args, "muted", false));
	}
	EventWriter::instance().reply(requestId, true);
}

// The UI tells the engine which game to take sound from (hooked game or the
// detected foreground game). Empty = no game known: use the device loopback.
void Engine::cmdSetGameAudio(long long requestId, obs_data_t *args)
{
	if (!requireStarted(requestId))
		return;
	{
		std::lock_guard lock(graphMutex_);
		graph_.setGameAudioTarget(getString(args, "window"));
	}
	EventWriter::instance().reply(requestId, true);
}

void Engine::cmdPreviewFrame(long long requestId, obs_data_t *args)
{
	if (!requireStarted(requestId))
		return;
	const std::string path = getString(args, "path");
	if (path.empty()) {
		EventWriter::instance().reply(requestId, false, nullptr, "path is required.");
		return;
	}
	const long long width = getInt(args, "width", 960);
	std::string error;
	if (!savePreviewFrame(utf8ToWide(path), static_cast<uint32_t>(width < 160 ? 160 : (width > 1920 ? 1920 : width)),
			      preview_.overlaysShown(), error)) {
		EventWriter::instance().reply(requestId, false, nullptr, error.c_str());
		return;
	}
	EventWriter::instance().reply(requestId, true);
}

// divisor 1, 2 or 4: Full, Half or Quarter on the Preview page.
void Engine::cmdStartPreview(long long requestId, obs_data_t *args)
{
	if (!requireStarted(requestId))
		return;
	const long long requested = getInt(args, "divisor", 1);
	const uint32_t divisor = requested >= 4 ? 4u : (requested >= 2 ? 2u : 1u);
	PreviewStreamInfo info;
	std::string error;
	if (!preview_.start(divisor, info, error)) {
		EventWriter::instance().reply(requestId, false, nullptr, error.c_str());
		return;
	}
	OBSDataAutoRelease result = obs_data_create();
	obs_data_set_int(result, "width", info.width);
	obs_data_set_int(result, "height", info.height);
	obs_data_set_int(result, "fps", info.fps);
	obs_data_set_int(result, "adapterLuidLow", info.adapterLuidLow);
	obs_data_set_int(result, "adapterLuidHigh", info.adapterLuidHigh);
	obs_data_set_string(result, "mapping", info.mappingName.c_str());
	obs_data_set_string(result, "frameEvent", info.frameEventName.c_str());
	OBSDataArrayAutoRelease handles = obs_data_array_create();
	for (const uint32_t handle : info.handles) {
		// obs_data arrays only hold objects, hence the wrapper.
		OBSDataAutoRelease item = obs_data_create();
		obs_data_set_int(item, "handle", handle);
		obs_data_array_push_back(handles, item);
	}
	obs_data_set_array(result, "textures", handles);
	EventWriter::instance().reply(requestId, true, result);
}

void Engine::cmdStopPreview(long long requestId, obs_data_t *)
{
	preview_.stop();
	EventWriter::instance().reply(requestId, true);
}

// Shows or hides the input overlays in the preview only, never in recordings.
void Engine::cmdSetPreviewOverlays(long long requestId, obs_data_t *args)
{
	preview_.setOverlaysShown(obs_data_get_bool(args, "shown"));
	EventWriter::instance().reply(requestId, true);
}

// Replaces every input overlay. Applied live: safe while replay or a
// recording runs, because only scene items change.
static input_overlay::PadMode padModeOf(obs_data_t *data)
{
	const std::string mode = obs_data_get_string(data, "padMode");
	return mode == "xinput"        ? input_overlay::PadMode::XInput
	       : mode == "directinput" ? input_overlay::PadMode::DirectInput
				       : input_overlay::PadMode::Automatic;
}

void Engine::cmdSetInputOverlays(long long requestId, obs_data_t *args)
{
	if (!requireStarted(requestId))
		return;
	std::vector<InputOverlayConfig> overlays;
	OBSDataArrayAutoRelease items = obs_data_get_array(args, "overlays");
	for (size_t i = 0; i < obs_data_array_count(items); ++i) {
		OBSDataAutoRelease item = obs_data_array_item(items, i);
		const auto fraction = [&](const char *name) {
			return static_cast<float>(std::clamp(obs_data_get_double(item, name), 0.0, 1.0));
		};
		InputOverlayConfig config;
		config.id = obs_data_get_string(item, "id");
		config.pictureKey = obs_data_get_string(item, "pictureKey");
		config.imagePath = obs_data_get_string(item, "image");
		config.width = static_cast<uint32_t>(std::clamp(obs_data_get_int(item, "width"), 0LL, kMaxOverlayPixels));
		config.height = static_cast<uint32_t>(std::clamp(obs_data_get_int(item, "height"), 0LL, kMaxOverlayPixels));
		OBSDataArrayAutoRelease elements = obs_data_get_array(item, "elements");
		config.elements = input_overlay::parseElements(elements);
		config.centerX = fraction("centerX");
		config.centerY = fraction("centerY");
		config.heightFraction = fraction("heightFraction");
		config.sharpPixels = obs_data_get_bool(item, "sharpPixels");
		config.usesGamepad = obs_data_get_bool(item, "usesGamepad");
		config.look.opacity = fraction("opacity");
		config.look.always = obs_data_get_bool(item, "always");
		config.look.controller = obs_data_get_string(item, "controller");
		config.look.padMode = padModeOf(item);
		config.look.mouseCounts = static_cast<float>(std::max(1LL, obs_data_get_int(item, "mouseCounts")));
		overlays.push_back(std::move(config));
	}

	std::vector<std::string> failed;
	{
		std::lock_guard lock(graphMutex_);
		failed = graph_.applyInputOverlays(overlays);
	}
	OBSDataAutoRelease result = obs_data_create();
	OBSDataArrayAutoRelease failedItems = obs_data_array_create();
	for (const std::string &id : failed) {
		OBSDataAutoRelease entry = obs_data_create();
		obs_data_set_string(entry, "id", id.c_str());
		obs_data_array_push_back(failedItems, entry);
	}
	obs_data_set_array(result, "failed", failedItems);
	EventWriter::instance().reply(requestId, true, result);
}

// Connected controllers. Empty unless an overlay that shows one is turned on,
// because controllers are only read while something needs them.
void Engine::cmdListGamepads(long long requestId, obs_data_t *args)
{
	OBSDataAutoRelease result = obs_data_create();
	OBSDataArrayAutoRelease items = obs_data_array_create();
	for (const std::string &name : input_overlay::InputHub::instance().gamepadNames(padModeOf(args))) {
		OBSDataAutoRelease entry = obs_data_create();
		obs_data_set_string(entry, "name", name.c_str());
		obs_data_array_push_back(items, entry);
	}
	obs_data_set_array(result, "gamepads", items);
	EventWriter::instance().reply(requestId, true, result);
}

// The controller save shortcut (a ClipForge button mask, 0 = off), and whether
// to report the buttons held, while the app records a new one. Works before
// init: it needs no capture.
void Engine::cmdControllerShortcut(long long requestId, obs_data_t *args)
{
	input_overlay::ControllerShortcut::instance().configure(static_cast<uint32_t>(obs_data_get_int(args, "buttons")),
							 obs_data_get_bool(args, "listen"));
	EventWriter::instance().reply(requestId, true);
}

// Enumerates a list property of a source type: monitors, windows, audio
// devices. Values are the exact strings libobs expects back in settings.
void Engine::cmdListOptions(long long requestId, obs_data_t *args)
{
	if (!requireStarted(requestId))
		return;
	const std::string sourceType = getString(args, "sourceType");
	const std::string property = getString(args, "property");

	OBSDataArrayAutoRelease items = obs_data_array_create();
	OBSProperties properties = obs_get_source_properties(sourceType.c_str());
	obs_property_t *list = properties ? obs_properties_get(properties, property.c_str()) : nullptr;
	if (list) {
		const size_t count = obs_property_list_item_count(list);
		for (size_t i = 0; i < count; ++i) {
			const char *value = obs_property_list_item_string(list, i);
			if (!value)
				continue;
			OBSDataAutoRelease item = obs_data_create();
			obs_data_set_string(item, "name", obs_property_list_item_name(list, i));
			obs_data_set_string(item, "value", value);
			obs_data_array_push_back(items, item);
		}
	}
	OBSDataAutoRelease result = obs_data_create();
	obs_data_set_array(result, "items", items);
	EventWriter::instance().reply(requestId, true, result);
}

void Engine::cmdListEncoders(long long requestId, obs_data_t *)
{
	if (!requireStarted(requestId))
		return;
	OBSDataArrayAutoRelease items = obs_data_array_create();
	for (const auto &encoder : listUsableVideoEncoders()) {
		OBSDataAutoRelease item = obs_data_create();
		obs_data_set_string(item, "id", encoder.id.c_str());
		obs_data_set_string(item, "name", encoder.displayName.c_str());
		obs_data_set_string(item, "codec", encoder.codec.c_str());
		obs_data_set_bool(item, "hardware", encoder.hardware);
		obs_data_array_push_back(items, item);
	}
	OBSDataAutoRelease result = obs_data_create();
	obs_data_set_array(result, "items", items);
	EventWriter::instance().reply(requestId, true, result);
}

void Engine::cmdStats(long long requestId, obs_data_t *)
{
	if (!requireStarted(requestId))
		return;
	OBSData stats = collectStats();
	EventWriter::instance().reply(requestId, true, stats);
}

OBSData Engine::collectStats() const
{
	std::lock_guard lock(graphMutex_); // a video reset must not free what's being read here
	OBSDataAutoRelease stats = obs_data_create();
	obs_data_set_double(stats, "fps", obs_get_active_fps());
	obs_data_set_int(stats, "targetFps", session_.video().fps);
	// Render lag = the compositor missed its frame deadline (GPU overloaded,
	// usually by the game). Encoder skips = encoder couldn't keep up.
	// Output drops = network-only for streams; ~0 for local files.
	obs_data_set_int(stats, "renderLagged", obs_get_lagged_frames());
	obs_data_set_int(stats, "renderTotal", obs_get_total_frames());
	video_t *video = obs_get_video();
	obs_data_set_int(stats, "encoderSkipped", video ? video_output_get_skipped_frames(video) : 0);
	obs_data_set_int(stats, "encoderTotal", video ? video_output_get_total_frames(video) : 0);
	obs_data_set_int(stats, "outputDropped", outputs_.droppedFrames());
	obs_data_set_double(stats, "cpuPercent", cpuInfo_ ? os_cpu_usage_info_query(cpuInfo_) : 0.0);
	obs_data_set_int(stats, "memoryMb", static_cast<long long>(os_get_proc_resident_size() / (1024 * 1024)));
	obs_data_set_bool(stats, "replayActive", outputs_.replayActive());
	obs_data_set_bool(stats, "recordingActive", outputs_.recordingActive());
	obs_data_set_double(stats, "bufferedSeconds", outputs_.bufferedSeconds());
	obs_data_set_string(stats, "videoEncoder", outputs_.videoEncoderId().c_str());
	obs_data_set_string(stats, "captureMode", captureModeName(graph_.mode()));
	obs_data_set_int(stats, "contentWidth", graph_.contentWidth());
	obs_data_set_int(stats, "contentHeight", graph_.contentHeight());
	obs_data_set_int(stats, "audioTracks", graph_.audioTrackCount());
	return OBSData(stats);
}

void Engine::statsLoop()
{
	using namespace std::chrono_literals;
	while (statsRunning_) {
		// Sleep in short slices so shutdown isn't delayed by up to a second.
		// Each slice also sends audio levels: at 10 Hz the meters in the UI
		// look live, and the event is ~100 bytes, so the cost is negligible.
		for (int slice = 0; slice < 10 && statsRunning_; ++slice) {
			std::this_thread::sleep_for(100ms);
			OBSDataAutoRelease levels = obs_data_create();
			{
				std::lock_guard lock(graphMutex_);
				graph_.collectLevels(levels);
			}
			OBSDataAutoRelease payload = obs_data_get_obj(levels, "audioLevels");
			EventWriter::instance().emit("audioLevels", payload);
		}
		if (!statsRunning_)
			break;
		outputs_.checkSaveTimeout();
		checkGraphicsDevice();
		{
			std::lock_guard lock(graphMutex_);
			graph_.syncCaptureTarget();
			graph_.refreshDefaultMic();
			graph_.checkOtherAudio();
		}
		OBSData stats = collectStats();
		EventWriter::instance().emit("stats", stats);
	}
}

// Tests only (CLIPFORGE_ENGINE_TESTS=1): a real device loss needs a driver reset.
void Engine::cmdSimulateGpuLoss(long long requestId, obs_data_t *)
{
	char *tests = nullptr;
	size_t length = 0;
	const bool allowed = _dupenv_s(&tests, &length, "CLIPFORGE_ENGINE_TESTS") == 0 && tests && std::strcmp(tests, "1") == 0;
	std::free(tests);
	if (!allowed) {
		EventWriter::instance().reply(requestId, false, nullptr, "Unknown command.");
		return;
	}
	simulatedGpuLoss_ = true;
	EventWriter::instance().reply(requestId, true);
}

// Runs on the stats thread without graphMutex_: the device check takes the
// graphics lock, and the command thread takes them in the other order.
void Engine::checkGraphicsDevice()
{
	if (gpuLostReported_)
		return;
	const long reason = simulatedGpuLoss_ ? static_cast<long>(0x887A0005L) : session_.deviceRemovedReason();
	if (reason == 0)
		return;
	gpuLostReported_ = true;
	char code[16];
	std::snprintf(code, sizeof(code), "0x%08lX", static_cast<unsigned long>(reason));
	blog(LOG_ERROR, "[clipforge] the graphics device was lost (%s); the engine has to be restarted", code);
	// The UI restarts the engine. Nothing here can bring the device back
	// (see ObsSession::deviceRemovedReason), and what the replay buffer holds
	// can't be trusted once the encoder has failed with it.
	OBSDataAutoRelease payload = obs_data_create();
	obs_data_set_string(payload, "reason", code);
	EventWriter::instance().emit("gpuLost", payload);
}

void Engine::shutdown()
{
	if (shutDown_)
		return;
	shutDown_ = true;
	// Its thread writes events; it must be gone before the writer is.
	input_overlay::ControllerShortcut::instance().stop();

	statsRunning_ = false;
	if (statsThread_.joinable())
		statsThread_.join();

	if (outputs_.recordingActive()) {
		outputs_.stopRecording();
		const auto deadline = std::chrono::steady_clock::now() + kRecordingStopTimeout;
		while (outputs_.recordingActive() && std::chrono::steady_clock::now() < deadline)
			std::this_thread::sleep_for(std::chrono::milliseconds(50));
	}
	preview_.stop();
	outputs_.teardown();
	{
		std::lock_guard lock(graphMutex_);
		graph_.teardown();
	}
	if (cpuInfo_) {
		os_cpu_usage_info_destroy(cpuInfo_);
		cpuInfo_ = nullptr;
	}
	session_.shutdown();
}

} // namespace clipforge
