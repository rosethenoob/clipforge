#include "app_audio_source.hpp"
#include "../process_loopback/process_loopback.hpp"

#include <util/base.h>
#include <util/bmem.h>
#include <util/windows/window-helpers.h>

#include <windows.h>
#include <audiopolicy.h>
#include <avrt.h>
#include <mmdeviceapi.h>
#include <tlhelp32.h>
#include <wrl/client.h>

#include <algorithm>
#include <atomic>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>

namespace clipforge::app_audio {

namespace {

using process_loopback::Capture;
using process_loopback::UniqueEvent;

constexpr ULONGLONG kProcessCheckMs = 1000;
// Bounds the wait if Windows doesn't signal a stream (see other_audio).
constexpr DWORD kPacketWaitMs = 50;
// WaitForMultipleObjects takes 64 handles; nobody runs this many copies of an app.
constexpr size_t kMaxCopies = 8;
// A copy that sent nothing for this long is quiet, and the others don't wait for it.
constexpr ULONGLONG kQuietAfterMs = 200;
// Sound held back while waiting for the other copies, at most.
constexpr uint32_t kMaxPendingSeconds = 2;

std::string exeFromSpec(const std::string &spec)
{
	char *windowClass = nullptr;
	char *title = nullptr;
	char *executable = nullptr;
	ms_build_window_strings(spec.c_str(), &windowClass, &title, &executable);
	std::string exe = executable ? executable : "";
	bfree(windowClass);
	bfree(title);
	bfree(executable);
	return exe;
}

// The copies of exe that weren't started by another copy of it. Recording a copy
// includes the programs it started, so Discord's or Chrome's helper processes
// (same .exe, started by the main one) aren't recorded twice.
std::vector<DWORD> findCopies(const std::string &exe)
{
	std::vector<DWORD> copies;
	if (exe.empty())
		return copies;
	std::wstring wanted(exe.size(), L'\0');
	wanted.resize(MultiByteToWideChar(CP_UTF8, 0, exe.data(), static_cast<int>(exe.size()), wanted.data(),
					  static_cast<int>(wanted.size())));

	const HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
	if (snapshot == INVALID_HANDLE_VALUE)
		return copies;
	std::unordered_map<DWORD, DWORD> parentOf; // matching process -> its parent
	PROCESSENTRY32W entry{};
	entry.dwSize = sizeof(entry);
	for (BOOL more = Process32FirstW(snapshot, &entry); more; more = Process32NextW(snapshot, &entry)) {
		if (entry.th32ProcessID != GetCurrentProcessId() && _wcsicmp(entry.szExeFile, wanted.c_str()) == 0)
			parentOf[entry.th32ProcessID] = entry.th32ParentProcessID;
	}
	CloseHandle(snapshot);

	for (const auto &[process, parent] : parentOf) {
		if (!parentOf.contains(parent))
			copies.push_back(process);
	}
	std::sort(copies.begin(), copies.end());
	if (copies.size() > kMaxCopies)
		copies.resize(kMaxCopies);
	return copies;
}

// The .exe names of programs with sound open on any active output device,
// whether or not they have a window. Windows' own system sounds are left out.
std::set<std::string> appsWithSound()
{
	using Microsoft::WRL::ComPtr;
	std::set<std::string> apps;
	// The engine's command thread may or may not have COM yet; balance only our own call.
	const HRESULT com = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
	{
		ComPtr<IMMDeviceEnumerator> enumerator;
		ComPtr<IMMDeviceCollection> devices;
		UINT deviceCount = 0;
		if (SUCCEEDED(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&enumerator))) &&
		    SUCCEEDED(enumerator->EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, &devices)) &&
		    SUCCEEDED(devices->GetCount(&deviceCount))) {
			for (UINT d = 0; d < deviceCount; ++d) {
				ComPtr<IMMDevice> device;
				ComPtr<IAudioSessionManager2> manager;
				ComPtr<IAudioSessionEnumerator> sessions;
				int sessionCount = 0;
				if (FAILED(devices->Item(d, &device)) ||
				    FAILED(device->Activate(__uuidof(IAudioSessionManager2), CLSCTX_ALL, nullptr, &manager)) ||
				    FAILED(manager->GetSessionEnumerator(&sessions)) || FAILED(sessions->GetCount(&sessionCount)))
					continue;
				for (int s = 0; s < sessionCount; ++s) {
					ComPtr<IAudioSessionControl> control;
					ComPtr<IAudioSessionControl2> control2;
					DWORD processId = 0;
					if (FAILED(sessions->GetSession(s, &control)) || FAILED(control.As(&control2)) ||
					    control2->IsSystemSoundsSession() == S_OK || FAILED(control2->GetProcessId(&processId)) ||
					    processId == 0 || processId == GetCurrentProcessId())
						continue;
					const HANDLE process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, processId);
					if (!process)
						continue;
					wchar_t path[MAX_PATH];
					DWORD length = MAX_PATH;
					if (QueryFullProcessImageNameW(process, 0, path, &length)) {
						const wchar_t *name = wcsrchr(path, L'\\');
						name = name ? name + 1 : path;
						char utf8[MAX_PATH * 3];
						if (WideCharToMultiByte(CP_UTF8, 0, name, -1, utf8, sizeof(utf8), nullptr, nullptr) > 0)
							apps.insert(utf8);
					}
					CloseHandle(process);
				}
			}
		}
	}
	if (SUCCEEDED(com))
		CoUninitialize();
	return apps;
}

// OBS's list of windows, plus apps playing sound that have none (closed to the
// tray), so those can be picked too. Values are the same "title:class:exe" specs.
obs_properties_t *properties(void *)
{
	obs_properties_t *props = obs_properties_create();
	obs_property_t *list = obs_properties_add_list(props, "window", "App", OBS_COMBO_TYPE_LIST, OBS_COMBO_FORMAT_STRING);
	std::set<std::string> listed;
	if (obs_properties_t *windows = obs_get_source_properties("wasapi_process_output_capture")) {
		if (obs_property_t *source = obs_properties_get(windows, "window")) {
			for (size_t i = 0; i < obs_property_list_item_count(source); ++i) {
				const char *value = obs_property_list_item_string(source, i);
				if (!value)
					continue;
				obs_property_list_add_string(list, obs_property_list_item_name(source, i), value);
				listed.insert(exeFromSpec(value));
			}
		}
		obs_properties_destroy(windows);
	}
	for (const std::string &app : appsWithSound()) {
		const bool alreadyListed = std::any_of(listed.begin(), listed.end(), [&](const std::string &exe) {
			return _stricmp(exe.c_str(), app.c_str()) == 0;
		});
		if (!alreadyListed)
			obs_property_list_add_string(list, ("[" + app + "]: playing in the background").c_str(),
						     ("::" + app).c_str());
	}
	return props;
}

// One copy's capture and the sound read from it but not yet sent on.
struct Stream {
	DWORD processId = 0;
	UniqueEvent packetReady;
	Capture capture;
	std::vector<float> pending; // interleaved
	uint64_t pendingStartNs = 0;  // libobs clock time of pending[0]
	ULONGLONG lastPacketMs = 0;
};

// Owns the capture thread. Settings arrive from any thread; everything else
// happens on that one thread, so the COM objects need no locking.
class AppAudioSource {
public:
	AppAudioSource(obs_data_t *settings, obs_source_t *source)
		: source_(source), exe_(exeFromSpec(obs_data_get_string(settings, "window")))
	{
		thread_ = std::thread([this] { run(); });
	}

	~AppAudioSource()
	{
		stopping_ = true;
		wake_.set();
		thread_.join();
	}

	void update(obs_data_t *settings)
	{
		{
			std::lock_guard lock(mutex_);
			exe_ = exeFromSpec(obs_data_get_string(settings, "window"));
		}
		wake_.set();
	}

private:
	std::string exe() const
	{
		std::lock_guard lock(mutex_);
		return exe_;
	}

	void run()
	{
		SetThreadDescription(GetCurrentThread(), L"clipforge: app audio");
		const HRESULT com = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
		DWORD taskIndex = 0;
		const HANDLE priority = AvSetMmThreadCharacteristicsW(L"Audio", &taskIndex);

		std::set<DWORD> refused; // copies Windows wouldn't record, logged once each
		while (!stopping_) {
			const std::string app = exe();
			const std::vector<DWORD> copies = findCopies(app);
			std::vector<std::unique_ptr<Stream>> streams;
			for (const DWORD copy : copies) {
				auto stream = std::make_unique<Stream>();
				stream->processId = copy;
				const HRESULT opened = process_loopback::open(
					copy, PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE, stream->packetReady,
					stream->capture);
				if (SUCCEEDED(opened)) {
					streams.push_back(std::move(stream));
				} else if (refused.insert(copy).second) {
					blog(LOG_WARNING, "[clipforge] could not record %s (process %lu): 0x%08lX",
					     app.c_str(), copy, opened);
				}
			}
			if (!copies.empty())
				blog(LOG_INFO, "[clipforge] app track: %s, recording %zu of %zu copies", app.c_str(),
				     streams.size(), copies.size());

			captureUntilChanged(streams, copies);
			for (const auto &stream : streams)
				stream->capture.client->Stop();
		}

		if (priority)
			AvRevertMmThreadCharacteristics(priority);
		if (SUCCEEDED(com))
			CoUninitialize();
	}

	// Returns when the copies running changed, a stream broke, the app changed
	// or the source is going away. With no streams it just waits for a change.
	void captureUntilChanged(std::vector<std::unique_ptr<Stream>> &streams, const std::vector<DWORD> &copies)
	{
		const std::string app = exe();
		std::vector<HANDLE> signals{wake_};
		for (const auto &stream : streams)
			signals.push_back(stream->packetReady);

		ULONGLONG lastCheck = GetTickCount64();
		while (!stopping_) {
			const DWORD signal = WaitForMultipleObjects(static_cast<DWORD>(signals.size()), signals.data(),
								    FALSE, streams.empty() ? kProcessCheckMs : kPacketWaitMs);
			if (stopping_)
				return;
			const ULONGLONG now = GetTickCount64();
			if (signal == WAIT_OBJECT_0 || now - lastCheck >= kProcessCheckMs) {
				lastCheck = now;
				// An app that restarts, or a second copy, means other processes.
				if (exe() != app || findCopies(app) != copies)
					return;
			}
			for (const auto &stream : streams) {
				if (!readPackets(*stream, now))
					return;
			}
			mixAndSend(streams, now);
		}
	}

	static bool readPackets(Stream &stream, ULONGLONG now)
	{
		const Capture &capture = stream.capture;
		UINT32 waiting = 0;
		HRESULT result = capture.packets->GetNextPacketSize(&waiting);
		while (SUCCEEDED(result) && waiting > 0) {
			BYTE *samples = nullptr;
			UINT32 frames = 0;
			DWORD flags = 0;
			UINT64 timestamp = 0;
			result = capture.packets->GetBuffer(&samples, &frames, &flags, nullptr, &timestamp);
			if (FAILED(result))
				break;
			if (stream.pending.empty())
				stream.pendingStartNs = timestamp * 100; // 100 ns units, as other_audio
			const size_t values = size_t{frames} * capture.channels;
			if (flags & AUDCLNT_BUFFERFLAGS_SILENT) // the content is undefined then
				stream.pending.insert(stream.pending.end(), values, 0.0f);
			else {
				const auto *floats = reinterpret_cast<const float *>(samples);
				stream.pending.insert(stream.pending.end(), floats, floats + values);
			}
			capture.packets->ReleaseBuffer(frames);
			stream.lastPacketMs = now;
			result = capture.packets->GetNextPacketSize(&waiting);
		}

		// Nobody took it (no other copy is sending): keep only the newest part.
		const size_t limit = size_t{capture.sampleRate} * capture.channels * kMaxPendingSeconds;
		if (stream.pending.size() > limit) {
			const size_t drop = stream.pending.size() - limit;
			stream.pending.erase(stream.pending.begin(), stream.pending.begin() + drop);
			stream.pendingStartNs += framesToNs(capture, drop / capture.channels);
		}
		return SUCCEEDED(result);
	}

	static uint64_t framesToNs(const Capture &capture, size_t frames)
	{
		return static_cast<uint64_t>(frames) * 1000000000ull / capture.sampleRate;
	}

	// Sends as much as every copy that's sending has, added together. All the
	// streams come from the same audio engine clock in the same format, so
	// adding frame by frame keeps them in step. A quiet copy (nothing for
	// kQuietAfterMs) doesn't hold the others back; what it has is still added.
	void mixAndSend(std::vector<std::unique_ptr<Stream>> &streams, ULONGLONG now)
	{
		Stream *first = nullptr;
		size_t frames = SIZE_MAX;
		for (const auto &stream : streams) {
			if (now - stream->lastPacketMs > kQuietAfterMs)
				continue;
			frames = std::min(frames, stream->pending.size() / stream->capture.channels);
			if (!first)
				first = stream.get();
		}
		if (!first || frames == 0 || frames == SIZE_MAX)
			return;

		const uint32_t channels = first->capture.channels;
		const uint64_t startNs = first->pendingStartNs;
		const float *out = first->pending.data();
		if (streams.size() > 1) {
			mix_.assign(frames * channels, 0.0f);
			for (const auto &stream : streams) {
				const size_t take = std::min(mix_.size(), stream->pending.size());
				for (size_t i = 0; i < take; ++i)
					mix_[i] += stream->pending[i];
			}
			out = mix_.data();
		}

		obs_source_audio audio{};
		audio.data[0] = reinterpret_cast<const uint8_t *>(out);
		audio.frames = static_cast<uint32_t>(frames);
		audio.speakers = first->capture.speakers;
		audio.format = AUDIO_FORMAT_FLOAT;
		audio.samples_per_sec = first->capture.sampleRate;
		audio.timestamp = startNs;
		obs_source_output_audio(source_, &audio);

		for (const auto &stream : streams) {
			const size_t take = std::min(frames * channels, stream->pending.size());
			stream->pending.erase(stream->pending.begin(), stream->pending.begin() + take);
			stream->pendingStartNs += framesToNs(stream->capture, take / channels);
		}
	}

	obs_source_t *const source_;
	mutable std::mutex mutex_;
	std::string exe_;
	std::atomic<bool> stopping_ = false;
	UniqueEvent wake_;
	std::vector<float> mix_;
	std::thread thread_; // last, so it starts with everything above ready
};

} // namespace

void registerSource()
{
	obs_source_info info{};
	info.id = kSourceId;
	info.type = OBS_SOURCE_TYPE_INPUT;
	info.output_flags = OBS_SOURCE_AUDIO | OBS_SOURCE_DO_NOT_DUPLICATE;
	info.get_name = [](void *) { return "ClipForge App Audio"; };
	info.create = [](obs_data_t *settings, obs_source_t *source) -> void * {
		return new AppAudioSource(settings, source);
	};
	info.destroy = [](void *data) { delete static_cast<AppAudioSource *>(data); };
	info.get_properties = properties;
	info.update = [](void *data, obs_data_t *settings) { static_cast<AppAudioSource *>(data)->update(settings); };
	obs_register_source(&info);
}

} // namespace clipforge::app_audio
