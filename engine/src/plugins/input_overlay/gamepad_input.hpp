// gamepad_input.hpp
//
// Controllers for overlays, through SDL3, which knows the button layout of
// nearly every pad. SDL3.dll is loaded on demand (delay-load): without it,
// controller overlays stay still and everything else works.
#pragma once

#include "input_state.hpp"

#include <map>
#include <thread>

struct SDL_Gamepad;

namespace clipforge::input_overlay {

class GamepadInput final : public PadReader {
public:
	GamepadInput();
	~GamepadInput() override;
	GamepadInput(const GamepadInput &) = delete;
	GamepadInput &operator=(const GamepadInput &) = delete;

	GamepadState state(const std::string &name) override;
	std::vector<std::string> names() override;

private:
	struct Pad {
		SDL_Gamepad *handle = nullptr;
		std::string name;
		GamepadState state;
	};

	// SDL has to be started, polled and shut down on one and the same thread.
	void run();
	void addPad(uint32_t id);
	void readPad(uint32_t id, Pad &pad);

	std::atomic<bool> running_{true};
	std::mutex mutex_;
	std::map<uint32_t, Pad> pads_;
	uint32_t lastUsed_ = 0;
	std::thread thread_; // last: it uses the members above
};

} // namespace clipforge::input_overlay
