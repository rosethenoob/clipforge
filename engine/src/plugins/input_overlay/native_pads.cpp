#include "native_pads.hpp"

#include <SDL3/SDL_gamepad.h> // button and axis numbers only
#include <util/base.h>

#include <windows.h>
#include <xinput.h>
#define DIRECTINPUT_VERSION 0x0800
#include <dinput.h>
#include <wrl/client.h>

#include <algorithm>
#include <chrono>
#include <cmath>
#include <cwctype>

namespace clipforge::input_overlay {

namespace {

using Clock = std::chrono::steady_clock;
using Microsoft::WRL::ComPtr;

constexpr auto kPollInterval = std::chrono::milliseconds(8);
// Looking for new pads is slow (asking for an empty XInput slot can take milliseconds), so it isn't done every time.
constexpr auto kSearchInterval = std::chrono::seconds(2);

float axisValue(LONG value, LONG most)
{
	return std::clamp(static_cast<float>(value) / static_cast<float>(most), -1.0f, 1.0f);
}

std::string toUtf8(const wchar_t *text)
{
	const int size = WideCharToMultiByte(CP_UTF8, 0, text, -1, nullptr, 0, nullptr, nullptr);
	std::string result(static_cast<size_t>(std::max(size, 1)) - 1, '\0');
	if (!result.empty())
		WideCharToMultiByte(CP_UTF8, 0, text, -1, result.data(), size, nullptr, nullptr);
	return result;
}

} // namespace

// ---- Common part -----------------------------------------------------------

NativePadReader::~NativePadReader() = default;

void NativePadReader::start()
{
	running_ = true;
	thread_ = std::thread([this] { run(); });
}

void NativePadReader::stop()
{
	running_ = false;
	if (thread_.joinable())
		thread_.join();
}

void NativePadReader::run()
{
	if (open()) {
		while (running_) {
			std::vector<NamedPad> now = read();
			{
				std::lock_guard lock(mutex_);
				for (const NamedPad &pad : now) {
					if (isBeingUsed(pad.state) && hasMoved(pad))
						lastUsed_ = pad.name;
				}
				pads_ = std::move(now);
			}
			std::this_thread::sleep_for(kPollInterval);
		}
	}
	close();
}

// Callers hold mutex_. Some keyboards and mice also call themselves a game controller and hold an axis at its end
// forever, so a pad only counts as used while something on it changes.
bool NativePadReader::hasMoved(const NamedPad &pad) const
{
	const auto before =
		std::find_if(pads_.begin(), pads_.end(), [&](const NamedPad &other) { return other.name == pad.name; });
	return before != pads_.end() && (before->state.buttons != pad.state.buttons || before->state.axes != pad.state.axes);
}

GamepadState NativePadReader::state(const std::string &name)
{
	std::lock_guard lock(mutex_);
	const std::string &wanted = name.empty() ? lastUsed_ : name;
	const auto found =
		std::find_if(pads_.begin(), pads_.end(), [&](const NamedPad &pad) { return pad.name == wanted; });
	if (found != pads_.end())
		return found->state;
	return name.empty() && !pads_.empty() ? pads_.front().state : GamepadState{};
}

std::vector<std::string> NativePadReader::names()
{
	std::lock_guard lock(mutex_);
	std::vector<std::string> result;
	for (const NamedPad &pad : pads_)
		result.push_back(pad.name);
	return result;
}

namespace {

// ---- XInput ----------------------------------------------------------------

class XInputReader final : public NativePadReader {
public:
	XInputReader() { start(); }
	~XInputReader() override { stop(); }

private:
	using GetState = DWORD(WINAPI *)(DWORD, XINPUT_STATE *);

	bool open() override
	{
		module_ = LoadLibraryExW(L"xinput1_4.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
		if (module_)
			getState_ = reinterpret_cast<GetState>(GetProcAddress(module_, "XInputGetState"));
		if (!getState_)
			blog(LOG_WARNING, "[clipforge] input overlay: XInput isn't available");
		return getState_ != nullptr;
	}

	void close() override
	{
		getState_ = nullptr;
		if (module_)
			FreeLibrary(module_);
		module_ = nullptr;
	}

	std::vector<NamedPad> read() override
	{
		const auto now = Clock::now();
		const bool search = now >= nextSearch_;
		if (search)
			nextSearch_ = now + kSearchInterval;
		std::vector<NamedPad> pads;
		for (DWORD slot = 0; slot < XUSER_MAX_COUNT; ++slot) {
			if (!present_[slot] && !search)
				continue;
			XINPUT_STATE state{};
			present_[slot] = getState_(slot, &state) == ERROR_SUCCESS;
			// XInput has no names, only the four slots.
			if (present_[slot])
				pads.push_back({"XInput controller " + std::to_string(slot + 1), convert(state.Gamepad, slot)});
		}
		return pads;
	}

	static GamepadState convert(const XINPUT_GAMEPAD &pad, DWORD slot)
	{
		static constexpr std::pair<WORD, SDL_GamepadButton> kButtons[] = {
			{XINPUT_GAMEPAD_A, SDL_GAMEPAD_BUTTON_SOUTH},
			{XINPUT_GAMEPAD_B, SDL_GAMEPAD_BUTTON_EAST},
			{XINPUT_GAMEPAD_X, SDL_GAMEPAD_BUTTON_WEST},
			{XINPUT_GAMEPAD_Y, SDL_GAMEPAD_BUTTON_NORTH},
			{XINPUT_GAMEPAD_BACK, SDL_GAMEPAD_BUTTON_BACK},
			{XINPUT_GAMEPAD_START, SDL_GAMEPAD_BUTTON_START},
			{XINPUT_GAMEPAD_LEFT_THUMB, SDL_GAMEPAD_BUTTON_LEFT_STICK},
			{XINPUT_GAMEPAD_RIGHT_THUMB, SDL_GAMEPAD_BUTTON_RIGHT_STICK},
			{XINPUT_GAMEPAD_LEFT_SHOULDER, SDL_GAMEPAD_BUTTON_LEFT_SHOULDER},
			{XINPUT_GAMEPAD_RIGHT_SHOULDER, SDL_GAMEPAD_BUTTON_RIGHT_SHOULDER},
			{XINPUT_GAMEPAD_DPAD_UP, SDL_GAMEPAD_BUTTON_DPAD_UP},
			{XINPUT_GAMEPAD_DPAD_DOWN, SDL_GAMEPAD_BUTTON_DPAD_DOWN},
			{XINPUT_GAMEPAD_DPAD_LEFT, SDL_GAMEPAD_BUTTON_DPAD_LEFT},
			{XINPUT_GAMEPAD_DPAD_RIGHT, SDL_GAMEPAD_BUTTON_DPAD_RIGHT},
		};
		GamepadState state;
		state.connected = true;
		state.playerIndex = static_cast<int>(slot);
		for (const auto &[bit, button] : kButtons)
			state.buttons[button] = (pad.wButtons & bit) != 0;
		// Up is positive in XInput and negative everywhere else here.
		state.axes[SDL_GAMEPAD_AXIS_LEFTX] = axisValue(pad.sThumbLX, 32767);
		state.axes[SDL_GAMEPAD_AXIS_LEFTY] = -axisValue(pad.sThumbLY, 32767);
		state.axes[SDL_GAMEPAD_AXIS_RIGHTX] = axisValue(pad.sThumbRX, 32767);
		state.axes[SDL_GAMEPAD_AXIS_RIGHTY] = -axisValue(pad.sThumbRY, 32767);
		state.axes[SDL_GAMEPAD_AXIS_LEFT_TRIGGER] = axisValue(pad.bLeftTrigger, 255);
		state.axes[SDL_GAMEPAD_AXIS_RIGHT_TRIGGER] = axisValue(pad.bRightTrigger, 255);
		return state;
	}

	HMODULE module_ = nullptr;
	GetState getState_ = nullptr;
	std::array<bool, XUSER_MAX_COUNT> present_{};
	Clock::time_point nextSearch_{};
};

// ---- DirectInput -----------------------------------------------------------

// DirectInput only numbers the buttons; what they're called is up to the pad. Nearly all of them follow one of two
// orders: the one PlayStation pads and "D" switch positions use, and the one Windows gives to Xbox pads.
constexpr SDL_GamepadButton kCommonOrder[] = {
	SDL_GAMEPAD_BUTTON_WEST,          SDL_GAMEPAD_BUTTON_SOUTH,          SDL_GAMEPAD_BUTTON_EAST,
	SDL_GAMEPAD_BUTTON_NORTH,         SDL_GAMEPAD_BUTTON_LEFT_SHOULDER,  SDL_GAMEPAD_BUTTON_RIGHT_SHOULDER,
	SDL_GAMEPAD_BUTTON_INVALID,       SDL_GAMEPAD_BUTTON_INVALID, // 6 and 7 are the triggers
	SDL_GAMEPAD_BUTTON_BACK,          SDL_GAMEPAD_BUTTON_START,          SDL_GAMEPAD_BUTTON_LEFT_STICK,
	SDL_GAMEPAD_BUTTON_RIGHT_STICK,   SDL_GAMEPAD_BUTTON_GUIDE,          SDL_GAMEPAD_BUTTON_TOUCHPAD,
};
constexpr SDL_GamepadButton kXboxOrder[] = {
	SDL_GAMEPAD_BUTTON_SOUTH,      SDL_GAMEPAD_BUTTON_EAST,       SDL_GAMEPAD_BUTTON_WEST,
	SDL_GAMEPAD_BUTTON_NORTH,      SDL_GAMEPAD_BUTTON_LEFT_SHOULDER, SDL_GAMEPAD_BUTTON_RIGHT_SHOULDER,
	SDL_GAMEPAD_BUTTON_BACK,       SDL_GAMEPAD_BUTTON_START,      SDL_GAMEPAD_BUTTON_LEFT_STICK,
	SDL_GAMEPAD_BUTTON_RIGHT_STICK, SDL_GAMEPAD_BUTTON_GUIDE,
};
constexpr size_t kLeftTriggerButton = 6;
constexpr LONG kAxisRange = 32767;

class DirectInputReader final : public NativePadReader {
public:
	DirectInputReader() { start(); }
	~DirectInputReader() override { stop(); }

private:
	struct Device {
		ComPtr<IDirectInputDevice8W> handle;
		GUID id{};
		std::string name;
		bool xboxOrder = false;
		bool hasRightZ = false;       // right stick on Z and Rz
		bool hasAnalogTriggers = false; // on Rx and Ry
	};

	bool open() override
	{
		CoInitializeEx(nullptr, COINIT_MULTITHREADED);
		// DirectInput wants a window of this process, even though nothing is ever shown or sent to it.
		window_ = CreateWindowExW(0, L"STATIC", L"ClipForge controllers", 0, 0, 0, 0, 0, HWND_MESSAGE, nullptr,
					  GetModuleHandleW(nullptr), nullptr);
		const HRESULT result = DirectInput8Create(GetModuleHandleW(nullptr), DIRECTINPUT_VERSION, IID_IDirectInput8W,
							  reinterpret_cast<void **>(input_.GetAddressOf()), nullptr);
		if (FAILED(result) || !window_)
			blog(LOG_WARNING, "[clipforge] input overlay: DirectInput isn't available (0x%08lX)", result);
		return SUCCEEDED(result) && window_;
	}

	void close() override
	{
		devices_.clear();
		input_.Reset();
		if (window_)
			DestroyWindow(window_);
		window_ = nullptr;
		CoUninitialize();
	}

	std::vector<NamedPad> read() override
	{
		// The window belongs to this thread, and Windows expects its messages to be taken.
		MSG message;
		while (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE))
			DispatchMessageW(&message);

		const auto now = Clock::now();
		if (now >= nextSearch_) {
			nextSearch_ = now + kSearchInterval;
			// Listing the pads takes long enough to see in the overlay, so only do it when something was plugged in or out.
			UINT count = 0;
			GetRawInputDeviceList(nullptr, &count, sizeof(RAWINPUTDEVICELIST));
			if (count != inputDevices_) {
				inputDevices_ = count;
				findDevices();
			}
		}

		std::vector<NamedPad> pads;
		for (size_t i = 0; i < devices_.size(); ++i) {
			DIJOYSTATE2 raw{};
			if (readDevice(devices_[i], raw))
				pads.push_back({devices_[i].name, convert(devices_[i], raw, static_cast<int>(std::min<size_t>(i, 3)))});
		}
		return pads;
	}

	static bool readDevice(const Device &device, DIJOYSTATE2 &raw)
	{
		if (FAILED(device.handle->Poll())) {
			// Lost after sleep or a reconnect. If it's really gone, the next search drops it.
			if (FAILED(device.handle->Acquire()))
				return false;
			device.handle->Poll();
		}
		return SUCCEEDED(device.handle->GetDeviceState(sizeof(raw), &raw));
	}

	void findDevices()
	{
		std::vector<DIDEVICEINSTANCEW> found;
		input_->EnumDevices(
			DI8DEVCLASS_GAMECTRL,
			[](const DIDEVICEINSTANCEW *instance, void *list) -> BOOL {
				static_cast<std::vector<DIDEVICEINSTANCEW> *>(list)->push_back(*instance);
				return DIENUM_CONTINUE;
			},
			&found, DIEDFL_ATTACHEDONLY);

		std::vector<Device> next;
		for (const DIDEVICEINSTANCEW &instance : found) {
			const auto known = std::find_if(devices_.begin(), devices_.end(),
							[&](const Device &device) { return device.id == instance.guidInstance; });
			Device device = known != devices_.end() ? *known : openDevice(instance);
			if (!device.handle)
				continue;
			// Two of the same pad need different names to be told apart.
			std::string product = toUtf8(instance.tszProductName);
			product.erase(product.find_last_not_of(' ') + 1); // some devices pad their name with spaces
			device.name = product;
			for (int number = 2; std::any_of(next.begin(), next.end(), [&](const Device &other) {
				     return other.name == device.name;
			     });
			     ++number)
				device.name = product + " (" + std::to_string(number) + ")";
			next.push_back(std::move(device));
		}
		devices_ = std::move(next);
	}

	Device openDevice(const DIDEVICEINSTANCEW &instance)
	{
		Device device;
		device.id = instance.guidInstance;
		ComPtr<IDirectInputDevice8W> handle;
		if (FAILED(input_->CreateDevice(instance.guidInstance, handle.GetAddressOf(), nullptr)) ||
		    FAILED(handle->SetDataFormat(&c_dfDIJoystick2)) ||
		    FAILED(handle->SetCooperativeLevel(window_, DISCL_BACKGROUND | DISCL_NONEXCLUSIVE)))
			return device;

		DIPROPRANGE range{};
		range.diph.dwSize = sizeof(range);
		range.diph.dwHeaderSize = sizeof(DIPROPHEADER);
		range.diph.dwHow = DIPH_DEVICE;
		range.lMin = -kAxisRange;
		range.lMax = kAxisRange;
		handle->SetProperty(DIPROP_RANGE, &range.diph);

		// Windows puts "IG_" in the path of every pad that also answers to XInput.
		DIPROPGUIDANDPATH path{};
		path.diph.dwSize = sizeof(path);
		path.diph.dwHeaderSize = sizeof(DIPROPHEADER);
		path.diph.dwHow = DIPH_DEVICE;
		if (SUCCEEDED(handle->GetProperty(DIPROP_GUIDANDPATH, &path.diph))) {
			std::wstring text = path.wszPath;
			std::transform(text.begin(), text.end(), text.begin(), [](wchar_t c) { return static_cast<wchar_t>(std::towlower(c)); });
			device.xboxOrder = text.find(L"ig_") != std::wstring::npos;
		}
		const auto has = [&](DWORD offset) {
			DIDEVICEOBJECTINSTANCEW object{};
			object.dwSize = sizeof(object);
			return SUCCEEDED(handle->GetObjectInfo(&object, offset, DIPH_BYOFFSET));
		};
		const bool hasRx = has(DIJOFS_RX) && has(DIJOFS_RY);
		device.hasRightZ = has(DIJOFS_Z) && has(DIJOFS_RZ);
		device.hasAnalogTriggers = device.hasRightZ && hasRx;
		handle->Acquire();
		device.handle = handle;
		return device;
	}

	static GamepadState convert(const Device &device, const DIJOYSTATE2 &raw, int player)
	{
		GamepadState state;
		state.connected = true;
		state.playerIndex = player;
		const auto down = [&](size_t button) { return (raw.rgbButtons[button] & 0x80) != 0; };
		const auto mapButtons = [&](const auto &order) {
			for (size_t i = 0; i < std::size(order); ++i) {
				if (order[i] != SDL_GAMEPAD_BUTTON_INVALID)
					state.buttons[order[i]] = down(i);
			}
		};

		state.axes[SDL_GAMEPAD_AXIS_LEFTX] = axisValue(raw.lX, kAxisRange);
		state.axes[SDL_GAMEPAD_AXIS_LEFTY] = axisValue(raw.lY, kAxisRange);
		const bool rightOnZ = device.hasRightZ && !device.xboxOrder;
		state.axes[SDL_GAMEPAD_AXIS_RIGHTX] = axisValue(rightOnZ ? raw.lZ : raw.lRx, kAxisRange);
		state.axes[SDL_GAMEPAD_AXIS_RIGHTY] = axisValue(rightOnZ ? raw.lRz : raw.lRy, kAxisRange);

		float &left = state.axes[SDL_GAMEPAD_AXIS_LEFT_TRIGGER];
		float &right = state.axes[SDL_GAMEPAD_AXIS_RIGHT_TRIGGER];
		if (device.xboxOrder) {
			mapButtons(kXboxOrder);
			// DirectInput shows an Xbox pad's triggers as one axis. Both held at once cancel out, for games too.
			const float both = axisValue(raw.lZ, kAxisRange);
			left = std::max(both, 0.0f);
			right = std::max(-both, 0.0f);
		} else {
			mapButtons(kCommonOrder);
			const auto trigger = [&](LONG axis, size_t button) {
				// Exactly 0 is an axis that hasn't reported yet. It would look half pressed.
				const float pulled = device.hasAnalogTriggers && axis != 0 ? (axisValue(axis, kAxisRange) + 1) / 2 : 0.0f;
				return down(button) && pulled < 0.05f ? 1.0f : pulled;
			};
			left = trigger(raw.lRx, kLeftTriggerButton);
			right = trigger(raw.lRy, kLeftTriggerButton + 1);
		}

		// Hundredths of a degree, clockwise from up. A low word of 65535 means it's not pressed.
		const DWORD hat = raw.rgdwPOV[0];
		if (LOWORD(hat) != 0xFFFF) {
			state.buttons[SDL_GAMEPAD_BUTTON_DPAD_UP] = hat > 27000 || hat < 9000;
			state.buttons[SDL_GAMEPAD_BUTTON_DPAD_RIGHT] = hat > 0 && hat < 18000;
			state.buttons[SDL_GAMEPAD_BUTTON_DPAD_DOWN] = hat > 9000 && hat < 27000;
			state.buttons[SDL_GAMEPAD_BUTTON_DPAD_LEFT] = hat > 18000 && hat < 36000;
		}
		return state;
	}

	HWND window_ = nullptr;
	ComPtr<IDirectInput8W> input_;
	std::vector<Device> devices_;
	UINT inputDevices_ = UINT_MAX;
	Clock::time_point nextSearch_{};
};

} // namespace

std::unique_ptr<PadReader> createXInputReader()
{
	return std::make_unique<XInputReader>();
}

std::unique_ptr<PadReader> createDirectInputReader()
{
	return std::make_unique<DirectInputReader>();
}

} // namespace clipforge::input_overlay
