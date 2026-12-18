// controller_shortcut.hpp
//
// The "save a clip" controller shortcut. Controllers are read through SDL3, the
// same reader the overlays use, so PlayStation, Switch and DirectInput pads
// work without Steam Input, and an Xbox pad is only ever read one way (it
// can't fire twice).
//
// Buttons travel to the app as a bit mask in ClipForge's own layout (the
// XInput bit values, see ControllerButtons in ClipForge.Core), so the app can
// store and show the shortcut without knowing SDL.
//
// PRIVACY: only "which buttons are down right now" is looked at. While the app
// is recording a shortcut in Settings, every change is sent to it; otherwise
// nothing is, except the moment the shortcut is pressed.
#pragma once

#include <atomic>
#include <cstdint>
#include <thread>

namespace clipforge::input_overlay {

class ControllerShortcut {
public:
	static ControllerShortcut &instance();

	// Command thread. buttons = 0 turns the shortcut off. listen = report every
	// change of the buttons held, for recording a new shortcut.
	void configure(uint32_t buttons, bool listen);
	void stop() { configure(0, false); }

private:
	ControllerShortcut() = default;
	~ControllerShortcut();
	void run();

	std::atomic<uint32_t> buttons_{0};
	std::atomic<bool> listen_{false};
	std::atomic<bool> running_{false};
	std::thread thread_;
};

} // namespace clipforge::input_overlay
