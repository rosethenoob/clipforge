#include "input_state.hpp"

#include "gamepad_input.hpp"
#include "native_pads.hpp"
#include "raw_input.hpp"

#include <util/platform.h>

#include <windows.h>

#include <algorithm>
#include <cctype>
#include <cmath>

namespace clipforge::input_overlay {

namespace {

std::string lowerCase(std::string text)
{
	std::transform(text.begin(), text.end(), text.begin(),
		       [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
	return text;
}

// Lower-case file name of the program that owns a window, "" if Windows won't say.
std::string executableOf(HWND window)
{
	DWORD processId = 0;
	GetWindowThreadProcessId(window, &processId);
	HANDLE process = processId ? OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, processId) : nullptr;
	if (!process)
		return {};
	wchar_t path[1024];
	DWORD length = static_cast<DWORD>(std::size(path));
	std::string name;
	if (QueryFullProcessImageNameW(process, 0, path, &length)) {
		const std::wstring full(path, length);
		const std::wstring file = full.substr(full.find_last_of(L'\\') + 1);
		const int fileLength = static_cast<int>(file.size());
		const int size = WideCharToMultiByte(CP_UTF8, 0, file.c_str(), fileLength, nullptr, 0, nullptr, nullptr);
		name.resize(static_cast<size_t>(size));
		WideCharToMultiByte(CP_UTF8, 0, file.c_str(), fileLength, name.data(), size, nullptr, nullptr);
	}
	CloseHandle(process);
	return lowerCase(name);
}

} // namespace

InputHub &InputHub::instance()
{
	static InputHub hub;
	return hub;
}

bool isBeingUsed(const GamepadState &state)
{
	return std::any_of(state.buttons.begin(), state.buttons.end(), [](bool down) { return down; }) ||
	       std::any_of(state.axes.begin(), state.axes.end(),
			   [](float value) { return std::fabs(value) > kActivityThreshold; });
}

static std::unique_ptr<PadReader> createReader(PadMode mode)
{
	switch (mode) {
	case PadMode::XInput:
		return createXInputReader();
	case PadMode::DirectInput:
		return createDirectInputReader();
	default:
		return std::make_unique<GamepadInput>();
	}
}

InputHub::InputHub() = default;
InputHub::~InputHub() = default;

void InputHub::wantShortcutPads(bool wanted)
{
	if (wanted == shortcutPads_)
		return;
	shortcutPads_ = wanted;
	configure(overlayKeys_, overlayPads_, readOutsideGames_);
}

void InputHub::configure(bool keyboardOrMouse, const PadModes &overlayPads, bool readOutsideGames)
{
	overlayKeys_ = keyboardOrMouse;
	overlayPads_ = overlayPads;
	PadModes pads = overlayPads;
	if (shortcutPads_)
		pads[static_cast<size_t>(PadMode::Automatic)] = true;
	readOutsideGames_ = readOutsideGames;
	if (keyboardOrMouse && !raw_)
		raw_ = std::make_unique<RawInput>(*this);
	else if (!keyboardOrMouse)
		raw_.reset();

	// snapshot() reads pads_ on the render thread, so the pointer is
	// swapped under the lock. Starting and stopping the thread takes a while
	// and stays outside it.
	std::array<std::unique_ptr<PadReader>, kPadModeCount> created;
	std::array<std::unique_ptr<PadReader>, kPadModeCount> retired;
	for (size_t i = 0; i < kPadModeCount; ++i) {
		if (pads[i] && !pads_[i])
			created[i] = createReader(static_cast<PadMode>(i));
	}
	std::lock_guard lock(mutex_);
	for (size_t i = 0; i < kPadModeCount; ++i) {
		if (created[i])
			pads_[i] = std::move(created[i]);
		else if (!pads[i])
			retired[i] = std::move(pads_[i]);
	}
	if (!keyboardOrMouse)
		releaseAll();
}

void InputHub::setGame(const std::string &executable)
{
	std::lock_guard lock(mutex_);
	std::string game = lowerCase(executable);
	if (game == game_)
		return;
	game_ = std::move(game);
	gameActive_ = !game_.empty();
	focusedWindow_ = nullptr; // compare again
}

bool InputHub::refreshFocus()
{
	HWND window = GetForegroundWindow();
	std::lock_guard lock(mutex_);
	if (window != focusedWindow_ || !window) {
		focusedWindow_ = window;
		gameFocused_ = window && !game_.empty() && executableOf(window) == game_;
		// A key released while another window has the focus may never be
		// reported (elevated programs, the lock screen), and would stay lit.
		releaseAll();
	}
	return gameFocused_ || readOutsideGames_;
}

// Callers hold mutex_.
void InputHub::releaseAll()
{
	state_.keys.fill(false);
	state_.mouse.fill(false);
}

void InputHub::setKey(size_t code, bool down)
{
	std::lock_guard lock(mutex_);
	if (code < state_.keys.size())
		state_.keys[code] = down;
}

void InputHub::setMouseButton(size_t button, bool down)
{
	std::lock_guard lock(mutex_);
	if (button < state_.mouse.size())
		state_.mouse[button] = down;
}

void InputHub::scrollWheel(int direction)
{
	std::lock_guard lock(mutex_);
	state_.wheelDirection = direction;
	state_.wheelTimeNs = os_gettime_ns();
}

void InputHub::moveMouse(int dx, int dy)
{
	std::lock_guard lock(mutex_);
	state_.mouseX += dx;
	state_.mouseY += dy;
}

InputSnapshot InputHub::snapshot(PadMode mode, const std::string &controller)
{
	std::lock_guard lock(mutex_);
	InputSnapshot copy = state_;
	if (PadReader *reader = pads_[static_cast<size_t>(mode)].get())
		copy.gamepad = reader->state(controller);
	return copy;
}

std::vector<std::string> InputHub::gamepadNames(PadMode mode)
{
	std::lock_guard lock(mutex_);
	PadReader *reader = pads_[static_cast<size_t>(mode)].get();
	return reader ? reader->names() : std::vector<std::string>{};
}

} // namespace clipforge::input_overlay
