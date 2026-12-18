#include "controller_shortcut.hpp"

#include "input_state.hpp"
#include "../../event_writer.hpp"

#include <SDL3/SDL_gamepad.h> // button and axis numbers only

#include <obs.hpp>

#include <chrono>
#include <utility>

namespace clipforge::input_overlay {

namespace {

// 100 times a second: a quick tap of a button is never missed.
constexpr auto kPollInterval = std::chrono::milliseconds(10);
// Past halfway, like the app's own reading of triggers.
constexpr float kTriggerPressed = 0.5f;

// SDL's standard layout to ClipForge's bits. South is A on Xbox and Cross on PlayStation, and so on: the app names
// them for the pad in use.
constexpr std::pair<SDL_GamepadButton, uint32_t> kButtons[] = {
	{SDL_GAMEPAD_BUTTON_DPAD_UP, 0x0001},        {SDL_GAMEPAD_BUTTON_DPAD_DOWN, 0x0002},
	{SDL_GAMEPAD_BUTTON_DPAD_LEFT, 0x0004},      {SDL_GAMEPAD_BUTTON_DPAD_RIGHT, 0x0008},
	{SDL_GAMEPAD_BUTTON_START, 0x0010},          {SDL_GAMEPAD_BUTTON_BACK, 0x0020},
	{SDL_GAMEPAD_BUTTON_LEFT_STICK, 0x0040},     {SDL_GAMEPAD_BUTTON_RIGHT_STICK, 0x0080},
	{SDL_GAMEPAD_BUTTON_LEFT_SHOULDER, 0x0100},  {SDL_GAMEPAD_BUTTON_RIGHT_SHOULDER, 0x0200},
	{SDL_GAMEPAD_BUTTON_SOUTH, 0x1000},          {SDL_GAMEPAD_BUTTON_EAST, 0x2000},
	{SDL_GAMEPAD_BUTTON_WEST, 0x4000},           {SDL_GAMEPAD_BUTTON_NORTH, 0x8000},
	{SDL_GAMEPAD_BUTTON_TOUCHPAD, 0x40000},
};
constexpr uint32_t kLeftTrigger = 0x10000;
constexpr uint32_t kRightTrigger = 0x20000;

uint32_t maskOf(const GamepadState &pad)
{
	uint32_t mask = 0;
	for (const auto &[button, bit] : kButtons) {
		if (pad.buttons[static_cast<size_t>(button)])
			mask |= bit;
	}
	if (pad.axes[SDL_GAMEPAD_AXIS_LEFT_TRIGGER] >= kTriggerPressed)
		mask |= kLeftTrigger;
	if (pad.axes[SDL_GAMEPAD_AXIS_RIGHT_TRIGGER] >= kTriggerPressed)
		mask |= kRightTrigger;
	return mask;
}

} // namespace

ControllerShortcut &ControllerShortcut::instance()
{
	static ControllerShortcut shortcut;
	return shortcut;
}

ControllerShortcut::~ControllerShortcut()
{
	running_ = false;
	if (thread_.joinable())
		thread_.join();
}

void ControllerShortcut::configure(uint32_t buttons, bool listen)
{
	buttons_ = buttons;
	listen_ = listen;
	const bool wanted = buttons != 0 || listen;
	// Controllers are only read while something needs them.
	InputHub::instance().wantShortcutPads(wanted);
	if (wanted && !running_) {
		if (thread_.joinable())
			thread_.join();
		running_ = true;
		thread_ = std::thread([this] { run(); });
	} else if (!wanted && running_) {
		running_ = false;
		thread_.join();
	}
}

void ControllerShortcut::run()
{
	bool wasDown = false;
	uint32_t lastHeld = 0;
	bool lastPlayStation = false;
	while (running_) {
		// "" = the pad used last, which is the one in the player's hands.
		const GamepadState pad = InputHub::instance().snapshot(PadMode::Automatic, "").gamepad;
		const uint32_t held = pad.connected ? maskOf(pad) : 0;

		// Fires when the last button of the shortcut goes down, once per press. Other buttons may be held too:
		// someone holding the trigger to shoot must still be able to save.
		const uint32_t shortcut = buttons_;
		const bool down = shortcut != 0 && (held & shortcut) == shortcut;
		if (down && !wasDown && !listen_)
			EventWriter::instance().emit("controllerSave", nullptr);
		wasDown = down;

		if (listen_ && (held != lastHeld || pad.playStation != lastPlayStation)) {
			OBSDataAutoRelease payload = obs_data_create();
			obs_data_set_int(payload, "buttons", held);
			obs_data_set_bool(payload, "playStation", pad.playStation);
			EventWriter::instance().emit("controllerButtons", payload);
		}
		lastHeld = held;
		lastPlayStation = pad.playStation;
		std::this_thread::sleep_for(kPollInterval);
	}
}

} // namespace clipforge::input_overlay
