// input_state.hpp
//
// What the keyboard, mouse and controllers are doing right now, for overlays.
//
// PRIVACY: this only ever holds "is this key down at this moment". Nothing is
// written to a file, the log or the UI process, and no history is kept. Input
// is read only while an overlay needs it, and unless the user picked "Always"
// for one, only while the recorded game is the focused window.
//
// THREADING: raw_input and gamepad_input write from their own threads, the
// render thread reads a copy once per frame. One mutex covers the snapshot;
// it's held for a few hundred bytes of copying.
#pragma once

#include <array>
#include <atomic>
#include <cstdint>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

namespace clipforge::input_overlay {

constexpr size_t kKeyCount = 256;       // preset key codes, see raw_input.cpp
constexpr size_t kMouseButtonCount = 6; // 1 left, 2 right, 3 middle, 4 and 5 side
constexpr size_t kPadButtonCount = 32;  // SDL_GamepadButton
constexpr size_t kPadAxisCount = 6;     // SDL_GamepadAxis

struct GamepadState {
	bool connected = false;
	int playerIndex = 0; // 0 = player 1
	bool playStation = false; // for naming buttons Cross, L1 and so on (SDL reader only)
	std::array<bool, kPadButtonCount> buttons{};
	std::array<float, kPadAxisCount> axes{}; // sticks -1..1, triggers 0..1
};

// Stick or trigger movement that counts as "this pad is being used". Worn sticks drift well below this.
constexpr float kActivityThreshold = 0.35f;
bool isBeingUsed(const GamepadState &state);

// How controllers are read. Automatic is SDL3, which knows most pads.
enum class PadMode { Automatic, XInput, DirectInput };
constexpr size_t kPadModeCount = 3;
using PadModes = std::array<bool, kPadModeCount>;

// Controllers read one way, on a thread of their own.
class PadReader {
public:
	virtual ~PadReader() = default;
	// "" = the controller used last, so people with a wheel or a second pad
	// plugged in see the one in their hands.
	virtual GamepadState state(const std::string &name) = 0;
	virtual std::vector<std::string> names() = 0;
};

struct InputSnapshot {
	std::array<bool, kKeyCount> keys{};
	std::array<bool, kMouseButtonCount> mouse{};
	int wheelDirection = 0;   // 1 up, -1 down
	uint64_t wheelTimeNs = 0; // os_gettime_ns of the last notch
	// Total distance moved since start. Every overlay keeps its own last
	// value, so several can follow the mouse without stealing each other's
	// movement.
	int64_t mouseX = 0;
	int64_t mouseY = 0;
	GamepadState gamepad{};
};

class RawInput;

class InputHub {
public:
	static InputHub &instance();

	// Starts or stops the reading threads. Command thread only.
	void configure(bool keyboardOrMouse, const PadModes &pads, bool readOutsideGames);
	void stop() { configure(false, {}, false); }
	// The controller shortcut needs the SDL reader whether or not an overlay does. Command thread only.
	void wantShortcutPads(bool wanted);

	// The executable being recorded ("game.exe"), or "" when there is none.
	void setGame(const std::string &executable);
	bool gameActive() const { return gameActive_; }
	bool gameFocused() const { return gameFocused_; }

	// `controller` is a name from gamepadNames(); "" follows the last one used.
	InputSnapshot snapshot(PadMode mode, const std::string &controller);
	// Empty unless an overlay that's on uses this mode.
	std::vector<std::string> gamepadNames(PadMode mode);

	// For the input thread ----------------------------------------------------
	// Looks at the focused window again. False means "don't record input now";
	// everything held is released when the focus moves.
	bool refreshFocus();
	void setKey(size_t code, bool down);
	void setMouseButton(size_t button, bool down);
	void scrollWheel(int direction);
	void moveMouse(int dx, int dy);

private:
	InputHub();
	~InputHub();
	void releaseAll();

	std::mutex mutex_;
	InputSnapshot state_{};
	std::string game_; // lower case
	std::atomic<bool> gameActive_{false};
	std::atomic<bool> gameFocused_{false};
	std::atomic<bool> readOutsideGames_{false};
	void *focusedWindow_ = nullptr;

	std::unique_ptr<RawInput> raw_;
	std::array<std::unique_ptr<PadReader>, kPadModeCount> pads_; // by PadMode
	// What the overlays last asked for, so the shortcut can be added to it and taken away again.
	bool overlayKeys_ = false;
	PadModes overlayPads_{};
	bool shortcutPads_ = false;
};

} // namespace clipforge::input_overlay
