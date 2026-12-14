// native_pads.hpp
//
// Controllers read through one specific Windows interface instead of SDL, for
// the "Input mode" of an overlay. SDL decides by itself how to read a pad and
// can't be told per controller, so XInput and DirectInput are read here.
//
// Reading never takes a pad away from the game: XInput is shared by design and
// DirectInput devices are opened non-exclusively.
#pragma once

#include "input_state.hpp"

#include <thread>

namespace clipforge::input_overlay {

// A thread that fills in the state of some pads a hundred times a second.
class NativePadReader : public PadReader {
public:
	~NativePadReader() override;
	GamepadState state(const std::string &name) override;
	std::vector<std::string> names() override;

protected:
	struct NamedPad {
		std::string name;
		GamepadState state;
	};

	// Call at the end of the subclass's constructor and the start of its destructor:
	// the thread calls its functions.
	void start();
	void stop();

	// On the reading thread. open() and close() bracket everything else.
	virtual bool open() = 0;
	virtual void close() = 0;
	virtual std::vector<NamedPad> read() = 0;

private:
	void run();
	bool hasMoved(const NamedPad &pad) const;

	std::atomic<bool> running_{false};
	std::mutex mutex_;
	std::vector<NamedPad> pads_;
	std::string lastUsed_;
	std::thread thread_;
};

std::unique_ptr<PadReader> createXInputReader();
std::unique_ptr<PadReader> createDirectInputReader();

} // namespace clipforge::input_overlay
