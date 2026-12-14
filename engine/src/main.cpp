// clipforge-engine: headless libobs capture engine for ClipForge.
//
// Launched by the ClipForge UI with redirected stdio:
//   stdin  <- one JSON command per line   {"requestId":1,"cmd":"init",...}
//   stdout -> one JSON event per line     {"event":"reply","requestId":1,...}
//   stderr -> warnings/errors (mirrors the log file)
//
// Usage: clipforge-engine.exe --data-dir "<%LOCALAPPDATA%\ClipForge>"
//
// LIFETIME: the engine exits when stdin closes. That happens automatically
// when the UI exits or crashes, so capture (and the game hook) can never be
// left running headless without an owner.
#include "engine.hpp"
#include "event_writer.hpp"
#include "obs_session.hpp"
#include "utf8.hpp"

#include <util/base.h>

#include <fcntl.h>
#include <io.h>
#include <objbase.h>
#include <windows.h>

#include <cstdio>
#include <filesystem>
#include <iostream>
#include <string>

namespace {

std::filesystem::path executableDirectory()
{
	wchar_t buffer[MAX_PATH * 4];
	const DWORD length = GetModuleFileNameW(nullptr, buffer, static_cast<DWORD>(std::size(buffer)));
	return std::filesystem::path(std::wstring(buffer, length)).parent_path();
}

std::filesystem::path parseDataDir(int argc, wchar_t **argv)
{
	for (int i = 1; i + 1 < argc; ++i) {
		if (std::wstring_view(argv[i]) == L"--data-dir")
			return std::filesystem::path(argv[i + 1]);
	}
	wchar_t localAppData[MAX_PATH];
	const DWORD length = GetEnvironmentVariableW(L"LOCALAPPDATA", localAppData, MAX_PATH);
	return length ? std::filesystem::path(localAppData) / L"ClipForge" : executableDirectory() / L"data";
}

// libobs' crash handler runs on the faulting thread. Emitting a final event
// lets the UI show "the capture engine crashed" instead of a generic exit.
void crashHandler(const char *format, va_list args, void *)
{
	char message[4096];
	std::vsnprintf(message, sizeof(message), format, args);
	blog(LOG_ERROR, "[clipforge] CRASH: %s", message);
	OBSDataAutoRelease payload = obs_data_create();
	obs_data_set_string(payload, "message", message);
	clipforge::EventWriter::instance().emit("engineCrashed", payload);
	std::_Exit(3);
}

// Keeps COM initialised on the main thread for the engine's whole life.
//
// WHY: win-wasapi creates its WASAPINotify (IMMDeviceEnumerator +
// RegisterEndpointNotificationCallback) inside obs_module_load, on whatever
// thread loads modules: ours. OBS Studio's own main thread already has COM
// from Qt; ours didn't, so CoCreateInstance failed silently, no endpoint
// notifications were registered, and a "default" output source never followed
// Windows switching the default device (it looped on "invalidated. Retrying"
// for the unplugged device instead). MTA, because the notifications arrive on
// RPC worker threads and nothing on this thread pumps messages.
//
// Declared before the Engine so it's destroyed after it: module unload
// (obs_shutdown) unregisters the callback and still needs COM.
struct ComApartment {
	HRESULT result = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
	ComApartment() = default;
	ComApartment(const ComApartment &) = delete;
	ComApartment &operator=(const ComApartment &) = delete;
	~ComApartment()
	{
		if (SUCCEEDED(result))
			CoUninitialize();
	}
};

} // namespace

int wmain(int argc, wchar_t **argv)
{
	// Binary mode: no CRLF translation, and no surprises with UTF-8 paths in
	// the JSON payloads. The UI splits on '\n'.
	_setmode(_fileno(stdout), _O_BINARY);
	_setmode(_fileno(stdin), _O_BINARY);

	// Don't let Windows show "abort/retry" dialogs from a headless process.
	SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);

	const std::filesystem::path exeDir = executableDirectory();
	// libobs resolves "../../data/libobs" against the working directory.
	SetCurrentDirectoryW(exeDir.c_str());
	const std::filesystem::path runtimeRoot = exeDir.parent_path().parent_path();
	const std::filesystem::path dataDir = parseDataDir(argc, argv);

	const ComApartment com;
	clipforge::installFileLogger(dataDir / L"logs");
	base_set_crash_handler(crashHandler, nullptr);
	blog(LOG_INFO, "[clipforge] engine starting, runtime root: %s", clipforge::pathToUtf8(runtimeRoot).c_str());
	if (FAILED(com.result))
		blog(LOG_WARNING, "[clipforge] COM init failed (0x%08lX): default audio devices won't follow Windows",
		     static_cast<unsigned long>(com.result));

	clipforge::Engine engine(runtimeRoot, dataDir);
	clipforge::EventWriter::instance().emit("engineReady");

	std::string line;
	while (std::getline(std::cin, line)) {
		if (line.empty() || line == "\r")
			continue;
		OBSDataAutoRelease command = obs_data_create_from_json(line.c_str());
		if (!command) {
			blog(LOG_WARNING, "[clipforge] ignoring malformed command line");
			continue;
		}
		if (!engine.handle(command))
			break;
	}

	blog(LOG_INFO, "[clipforge] engine exiting");
	engine.shutdown();
	return 0;
}
