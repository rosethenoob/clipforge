#include "gamepad_input.hpp"

#include <SDL3/SDL.h>
#include <util/base.h>

#include <windows.h>

#include <algorithm>

namespace clipforge::input_overlay {

namespace {

// About twice per frame at 60 FPS, so the overlay is never more than a frame late.
constexpr Uint32 kPollIntervalMs = 8;

static_assert(kPadButtonCount >= SDL_GAMEPAD_BUTTON_COUNT);
static_assert(kPadAxisCount == SDL_GAMEPAD_AXIS_COUNT);

} // namespace

GamepadInput::GamepadInput() : thread_([this] { run(); }) {}

GamepadInput::~GamepadInput()
{
	running_ = false;
	thread_.join();
}

void GamepadInput::run()
{
	// Checked first because a missing delay-loaded DLL raises an exception on the first call.
	// System32 too: SDL3's own dependencies (hid.dll, setupapi.dll and more) are searched with the same flags, and
	// with the engine's folder alone they aren't found (error 126).
	if (!LoadLibraryExW(L"SDL3.dll", nullptr, LOAD_LIBRARY_SEARCH_APPLICATION_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32)) {
		blog(LOG_WARNING, "[clipforge] input overlay: SDL3.dll couldn't be loaded (error %lu), controllers won't be read",
		     GetLastError());
		return;
	}
	SDL_SetHint(SDL_HINT_JOYSTICK_ALLOW_BACKGROUND_EVENTS, "1"); // the game has the focus, not us
	SDL_SetHint(SDL_HINT_JOYSTICK_THREAD, "1");                  // notices new pads without a window
	SDL_SetHint(SDL_HINT_NO_SIGNAL_HANDLERS, "1");
	if (!SDL_Init(SDL_INIT_GAMEPAD)) {
		blog(LOG_WARNING, "[clipforge] input overlay: controllers unavailable: %s", SDL_GetError());
		return;
	}

	while (running_) {
		SDL_Event event;
		while (SDL_PollEvent(&event)) {
			if (event.type == SDL_EVENT_GAMEPAD_ADDED) {
				addPad(event.gdevice.which);
			} else if (event.type == SDL_EVENT_GAMEPAD_REMOVED) {
				std::lock_guard lock(mutex_);
				const auto found = pads_.find(event.gdevice.which);
				if (found != pads_.end()) {
					SDL_CloseGamepad(found->second.handle);
					pads_.erase(found);
				}
			}
		}
		{
			std::lock_guard lock(mutex_);
			for (auto &[id, pad] : pads_)
				readPad(id, pad);
		}
		SDL_Delay(kPollIntervalMs);
	}

	std::lock_guard lock(mutex_);
	for (auto &[id, pad] : pads_)
		SDL_CloseGamepad(pad.handle);
	pads_.clear();
	SDL_Quit();
}

void GamepadInput::addPad(uint32_t id)
{
	SDL_Gamepad *handle = SDL_OpenGamepad(id);
	if (!handle)
		return;
	const char *name = SDL_GetGamepadName(handle);
	Pad pad;
	pad.handle = handle;
	pad.name = name ? name : "Controller";
	std::lock_guard lock(mutex_);
	if (const auto found = pads_.find(id); found != pads_.end())
		SDL_CloseGamepad(found->second.handle);
	pads_[id] = std::move(pad);
}

void GamepadInput::readPad(uint32_t id, Pad &pad)
{
	pad.state.connected = true;
	pad.state.playerIndex = std::clamp(SDL_GetGamepadPlayerIndex(pad.handle), 0, 3);
	const SDL_GamepadType type = SDL_GetGamepadType(pad.handle);
	pad.state.playStation = type == SDL_GAMEPAD_TYPE_PS3 || type == SDL_GAMEPAD_TYPE_PS4 || type == SDL_GAMEPAD_TYPE_PS5;
	for (int i = 0; i < SDL_GAMEPAD_BUTTON_COUNT; ++i)
		pad.state.buttons[static_cast<size_t>(i)] =
			SDL_GetGamepadButton(pad.handle, static_cast<SDL_GamepadButton>(i));
	for (int i = 0; i < SDL_GAMEPAD_AXIS_COUNT; ++i)
		pad.state.axes[static_cast<size_t>(i)] =
			static_cast<float>(SDL_GetGamepadAxis(pad.handle, static_cast<SDL_GamepadAxis>(i))) /
			static_cast<float>(SDL_JOYSTICK_AXIS_MAX);
	if (isBeingUsed(pad.state))
		lastUsed_ = id;
}

GamepadState GamepadInput::state(const std::string &name)
{
	std::lock_guard lock(mutex_);
	if (!name.empty()) {
		for (const auto &[id, pad] : pads_) {
			if (pad.name == name)
				return pad.state;
		}
		return {};
	}
	if (const auto found = pads_.find(lastUsed_); found != pads_.end())
		return found->second.state;
	return pads_.empty() ? GamepadState{} : pads_.begin()->second.state;
}

std::vector<std::string> GamepadInput::names()
{
	std::lock_guard lock(mutex_);
	std::vector<std::string> result;
	for (const auto &[id, pad] : pads_)
		result.push_back(pad.name);
	return result;
}

} // namespace clipforge::input_overlay
