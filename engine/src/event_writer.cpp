#include "event_writer.hpp"

#include <cstdio>
#include <string>

namespace clipforge {

namespace {

// obs_data_get_json() pretty-prints with newlines; the wire format needs one
// event per line. Newlines can only appear in the pretty-printing whitespace
// (string newlines are escaped as \n by jansson), so stripping raw '\n' / '\r'
// is safe and cheaper than a re-encode.
std::string toSingleLine(const char *json)
{
	std::string line;
	if (!json)
		return line;
	for (const char *cursor = json; *cursor; ++cursor) {
		if (*cursor != '\n' && *cursor != '\r')
			line.push_back(*cursor);
	}
	return line;
}

} // namespace

EventWriter &EventWriter::instance()
{
	static EventWriter writer;
	return writer;
}

void EventWriter::emit(const char *eventName, obs_data_t *payload)
{
	OBSDataAutoRelease message = obs_data_create();
	if (payload)
		obs_data_apply(message, payload);
	obs_data_set_string(message, "event", eventName);
	writeLine(toSingleLine(obs_data_get_json(message)));
}

void EventWriter::reply(long long requestId, bool ok, obs_data_t *payload, const char *error)
{
	OBSDataAutoRelease message = obs_data_create();
	if (payload)
		obs_data_set_obj(message, "data", payload);
	obs_data_set_string(message, "event", "reply");
	obs_data_set_int(message, "requestId", requestId);
	obs_data_set_bool(message, "ok", ok);
	if (error)
		obs_data_set_string(message, "error", error);
	writeLine(toSingleLine(obs_data_get_json(message)));
}

void EventWriter::writeLine(const std::string &line)
{
	std::lock_guard lock(writeMutex_);
	std::fwrite(line.data(), 1, line.size(), stdout);
	std::fputc('\n', stdout);
	// Flush per line: the UI reacts to events (e.g. "replaySaved") in real
	// time, and stdout is fully buffered when redirected to a pipe.
	std::fflush(stdout);
}

} // namespace clipforge
