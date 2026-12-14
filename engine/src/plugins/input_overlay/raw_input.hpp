// raw_input.hpp
//
// Keyboard and mouse for overlays, through the Windows Raw Input API.
//
// WHY not a low-level hook like the original plugin: Windows calls a hook
// for every key press and mouse move BEFORE the game gets it, so a slow hook
// adds input delay to the game. Raw Input delivers a copy, adds no delay and
// can't block or change input.
//
// LIMIT: Windows doesn't send input to us while a program running as
// administrator has the focus, unless ClipForge runs as administrator too.
#pragma once

#include <windows.h>

#include <thread>

namespace clipforge::input_overlay {

class InputHub;

class RawInput {
public:
	explicit RawInput(InputHub &hub); // starts the thread
	~RawInput();                      // stops and joins it
	RawInput(const RawInput &) = delete;
	RawInput &operator=(const RawInput &) = delete;

private:
	void run(HANDLE ready);
	void handleInput(HRAWINPUT handle);
	void handleKeyboard(const RAWKEYBOARD &keyboard);
	void handleMouse(const RAWMOUSE &mouse);
	static LRESULT CALLBACK windowProc(HWND window, UINT message, WPARAM wParam, LPARAM lParam);

	InputHub &hub_;
	DWORD threadId_ = 0;
	// Last position of devices that report absolute coordinates (tablets, remote desktop).
	bool hasAbsolute_ = false;
	LONG absoluteX_ = 0;
	LONG absoluteY_ = 0;
	std::thread thread_; // last: it uses the members above
};

} // namespace clipforge::input_overlay
