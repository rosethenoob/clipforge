#include "raw_input.hpp"

#include "input_state.hpp"

#include <util/base.h>

#include <array>

namespace clipforge::input_overlay {

namespace {

constexpr wchar_t kWindowClass[] = L"ClipForgeInputOverlay";
// Input messages check the focused window themselves. The timer is for focus
// changes that come without any input.
constexpr UINT kFocusCheckMs = 100;
constexpr USHORT kRightShiftScanCode = 0x36;
constexpr USHORT kFakeVirtualKey = 0xFF;
constexpr size_t kNoKey = 0;

// Virtual key -> the key code used by input-overlay 5 presets (layout version
// 508). Those numbers are part of the file format. Presets name keys by virtual
// key, so a letter lights up where that letter is on the user's keyboard
// layout. Keypad, left/right modifiers and Enter need the extended flag too
// and are handled in keyCode().
constexpr std::array<uint8_t, 256> makeKeyTable()
{
	std::array<uint8_t, 256> table{};
	for (size_t i = 0; i < 26; ++i)
		table['A' + i] = static_cast<uint8_t>(48 + i);
	for (size_t i = 1; i <= 9; ++i) {
		table['0' + i] = static_cast<uint8_t>(32 + i);
		table[VK_NUMPAD0 + i] = static_cast<uint8_t>(112 + i);
	}
	table['0'] = 42;
	table[VK_NUMPAD0] = 122;
	for (size_t i = 0; i < 24; ++i)
		table[VK_F1 + i] = static_cast<uint8_t>(2 + i);
	table[VK_ESCAPE] = 1;
	table[VK_OEM_3] = 32; // `
	table[VK_OEM_MINUS] = 43;
	table[VK_OEM_PLUS] = 44; // =
	table[VK_BACK] = 45;
	table[VK_TAB] = 46;
	table[VK_CAPITAL] = 47;
	table[VK_OEM_4] = 74; // [
	table[VK_OEM_6] = 75; // ]
	table[VK_OEM_5] = 76; // backslash
	table[VK_OEM_1] = 77; // ;
	table[VK_OEM_7] = 78; // '
	table[VK_OEM_COMMA] = 80;
	table[VK_OEM_PERIOD] = 81;
	table[VK_OEM_2] = 82; // slash
	table[VK_SPACE] = 83;
	table[VK_OEM_102] = 84; // next to left Shift on ISO keyboards
	table[VK_SNAPSHOT] = 96;
	table[VK_SCROLL] = 97;
	table[VK_PAUSE] = 98;
	table[VK_INSERT] = 101;
	table[VK_DELETE] = 102;
	table[VK_HOME] = 103;
	table[VK_END] = 104;
	table[VK_PRIOR] = 105;
	table[VK_NEXT] = 106;
	table[VK_UP] = 107;
	table[VK_LEFT] = 108;
	table[VK_RIGHT] = 109;
	table[VK_DOWN] = 110;
	table[VK_NUMLOCK] = 112;
	table[VK_DIVIDE] = 124;
	table[VK_MULTIPLY] = 125;
	table[VK_SUBTRACT] = 126;
	table[VK_ADD] = 128;
	table[VK_DECIMAL] = 130;
	table[VK_LWIN] = 150;
	table[VK_RWIN] = 151;
	table[VK_APPS] = 152;
	return table;
}

constexpr auto kKeyTable = makeKeyTable();

size_t keyCode(const RAWKEYBOARD &keyboard)
{
	const bool extended = (keyboard.Flags & RI_KEY_E0) != 0;
	switch (keyboard.VKey) {
	case VK_SHIFT:
		return keyboard.MakeCode == kRightShiftScanCode ? 145 : 144;
	case VK_CONTROL:
		return extended ? 147 : 146;
	case VK_MENU:
		return extended ? 149 : 148;
	case VK_RETURN:
		return extended ? 129 : 79;
	}
	if (!extended) {
		// With Num Lock off the keypad sends the navigation keys. Only the
		// missing extended flag tells them apart from the real ones.
		switch (keyboard.VKey) {
		case VK_INSERT:
			return 122;
		case VK_END:
			return 113;
		case VK_DOWN:
			return 114;
		case VK_NEXT:
			return 115;
		case VK_LEFT:
			return 116;
		case VK_CLEAR:
			return 117;
		case VK_RIGHT:
			return 118;
		case VK_HOME:
			return 119;
		case VK_UP:
			return 120;
		case VK_PRIOR:
			return 121;
		case VK_DELETE:
			return 130;
		}
	}
	return keyboard.VKey < kKeyTable.size() ? kKeyTable[keyboard.VKey] : kNoKey;
}

} // namespace

RawInput::RawInput(InputHub &hub) : hub_(hub)
{
	HANDLE ready = CreateEventW(nullptr, TRUE, FALSE, nullptr);
	thread_ = std::thread([this, ready] { run(ready); });
	// The destructor posts WM_QUIT, which needs the thread's message queue to exist.
	WaitForSingleObject(ready, INFINITE);
	CloseHandle(ready);
}

RawInput::~RawInput()
{
	PostThreadMessageW(threadId_, WM_QUIT, 0, 0);
	thread_.join();
}

void RawInput::run(HANDLE ready)
{
	MSG message;
	PeekMessageW(&message, nullptr, WM_USER, WM_USER, PM_NOREMOVE); // creates the queue
	threadId_ = GetCurrentThreadId();
	SetEvent(ready);

	const HINSTANCE instance = GetModuleHandleW(nullptr);
	WNDCLASSW windowClass{};
	windowClass.lpfnWndProc = windowProc;
	windowClass.hInstance = instance;
	windowClass.lpszClassName = kWindowClass;
	RegisterClassW(&windowClass);
	HWND window = CreateWindowExW(0, kWindowClass, L"", 0, 0, 0, 0, 0, HWND_MESSAGE, nullptr, instance, nullptr);

	// INPUTSINK: deliver input while another window (the game) has the focus.
	RAWINPUTDEVICE devices[] = {
		{0x01, 0x06, RIDEV_INPUTSINK, window}, // keyboard
		{0x01, 0x02, RIDEV_INPUTSINK, window}, // mouse
	};
	constexpr UINT deviceCount = static_cast<UINT>(std::size(devices));
	if (!window || !RegisterRawInputDevices(devices, deviceCount, sizeof(devices[0]))) {
		blog(LOG_ERROR, "[clipforge] input overlay: can't read the keyboard and mouse (error %lu)", GetLastError());
	} else {
		SetWindowLongPtrW(window, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(this));
		SetTimer(window, 1, kFocusCheckMs, nullptr);
	}

	while (GetMessageW(&message, nullptr, 0, 0) > 0)
		DispatchMessageW(&message);

	for (RAWINPUTDEVICE &device : devices) {
		device.dwFlags = RIDEV_REMOVE;
		device.hwndTarget = nullptr;
	}
	RegisterRawInputDevices(devices, deviceCount, sizeof(devices[0]));
	if (window)
		DestroyWindow(window);
	UnregisterClassW(kWindowClass, instance);
}

LRESULT CALLBACK RawInput::windowProc(HWND window, UINT message, WPARAM wParam, LPARAM lParam)
{
	auto *self = reinterpret_cast<RawInput *>(GetWindowLongPtrW(window, GWLP_USERDATA));
	if (self && message == WM_INPUT)
		self->handleInput(reinterpret_cast<HRAWINPUT>(lParam));
	else if (self && message == WM_TIMER)
		self->hub_.refreshFocus();
	// WM_INPUT has to reach DefWindowProc, which frees the input data.
	return DefWindowProcW(window, message, wParam, lParam);
}

void RawInput::handleInput(HRAWINPUT handle)
{
	// Checked before the event is even read: outside the game it's dropped here.
	if (!hub_.refreshFocus())
		return;
	RAWINPUT input;
	UINT size = sizeof(input);
	if (GetRawInputData(handle, RID_INPUT, &input, &size, sizeof(RAWINPUTHEADER)) == static_cast<UINT>(-1))
		return;
	if (input.header.dwType == RIM_TYPEKEYBOARD)
		handleKeyboard(input.data.keyboard);
	else if (input.header.dwType == RIM_TYPEMOUSE)
		handleMouse(input.data.mouse);
}

void RawInput::handleKeyboard(const RAWKEYBOARD &keyboard)
{
	// Some keys come with made-up extra codes (e.g. a Shift around Print Screen).
	if (keyboard.VKey == kFakeVirtualKey)
		return;
	const size_t code = keyCode(keyboard);
	if (code != kNoKey)
		hub_.setKey(code, (keyboard.Flags & RI_KEY_BREAK) == 0);
}

void RawInput::handleMouse(const RAWMOUSE &mouse)
{
	struct ButtonFlags {
		USHORT down;
		USHORT up;
		size_t button;
	};
	static constexpr ButtonFlags kButtons[] = {
		{RI_MOUSE_LEFT_BUTTON_DOWN, RI_MOUSE_LEFT_BUTTON_UP, 1},
		{RI_MOUSE_RIGHT_BUTTON_DOWN, RI_MOUSE_RIGHT_BUTTON_UP, 2},
		{RI_MOUSE_MIDDLE_BUTTON_DOWN, RI_MOUSE_MIDDLE_BUTTON_UP, 3},
		{RI_MOUSE_BUTTON_4_DOWN, RI_MOUSE_BUTTON_4_UP, 4},
		{RI_MOUSE_BUTTON_5_DOWN, RI_MOUSE_BUTTON_5_UP, 5},
	};
	for (const ButtonFlags &flags : kButtons) {
		if (mouse.usButtonFlags & flags.down)
			hub_.setMouseButton(flags.button, true);
		if (mouse.usButtonFlags & flags.up)
			hub_.setMouseButton(flags.button, false);
	}
	if (mouse.usButtonFlags & RI_MOUSE_WHEEL)
		hub_.scrollWheel(static_cast<SHORT>(mouse.usButtonData) > 0 ? 1 : -1);

	if (mouse.usFlags & MOUSE_MOVE_ABSOLUTE) {
		// Absolute positions run from 0 to 65535 across the screen.
		const bool allScreens = (mouse.usFlags & MOUSE_VIRTUAL_DESKTOP) != 0;
		const LONG x = MulDiv(mouse.lLastX, GetSystemMetrics(allScreens ? SM_CXVIRTUALSCREEN : SM_CXSCREEN), 65535);
		const LONG y = MulDiv(mouse.lLastY, GetSystemMetrics(allScreens ? SM_CYVIRTUALSCREEN : SM_CYSCREEN), 65535);
		if (hasAbsolute_)
			hub_.moveMouse(x - absoluteX_, y - absoluteY_);
		hasAbsolute_ = true;
		absoluteX_ = x;
		absoluteY_ = y;
	} else if (mouse.lLastX || mouse.lLastY) {
		hub_.moveMouse(mouse.lLastX, mouse.lLastY);
	}
}

} // namespace clipforge::input_overlay
