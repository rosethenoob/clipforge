// event_writer.hpp
//
// Thread-safe writer for the engine -> UI protocol (newline-delimited JSON on
// stdout).
//
// WHY stdout and not a named pipe: the UI launches the engine as a child
// process with redirected stdio. That channel is private to the two processes
// (no pipe name to squat, no ACLs to get wrong, nothing reachable from the
// network) and the engine sees EOF on stdin the moment the UI dies, so capture
// never outlives its owner.
//
// THREADING: events are produced from the command thread, the stats thread
// and from libobs signal callbacks (encoder / mux threads). A single mutex
// serialises whole lines so two events can never interleave on the wire.
#pragma once

#include <obs.hpp>

#include <mutex>
#include <string>

namespace clipforge {

class EventWriter {
public:
	static EventWriter &instance();

	// Serialises `payload` as one compact JSON line and adds "event": name.
	// Takes ownership of nothing; payload may be null for an empty event.
	void emit(const char *eventName, obs_data_t *payload = nullptr);

	// Reply to a command. Every command carries a numeric "requestId" so the
	// UI can match replies even though events are interleaved.
	void reply(long long requestId, bool ok, obs_data_t *payload = nullptr, const char *error = nullptr);

private:
	EventWriter() = default;
	void writeLine(const std::string &line);

	std::mutex writeMutex_;
};

} // namespace clipforge
