#include "other_audio_source.hpp"

#include <util/base.h>
#include <util/bmem.h>
#include <util/windows/window-helpers.h>

#include <windows.h>
#include <audioclient.h>
#include <audioclientactivationparams.h>
#include <avrt.h>
#include <ks.h>
#include <ksmedia.h>
#include <mmdeviceapi.h>
#include <wrl/client.h>
#include <wrl/implements.h>

#include <atomic>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace clipforge::other_audio {

namespace {

using Microsoft::WRL::ComPtr;

constexpr int kAttemptsBeforeGivingUp = 3;
constexpr DWORD kRetryMs = 1000;
constexpr ULONGLONG kWindowCheckMs = 1000;
// The event normally wakes the thread every 10 ms. This only bounds the wait
// if Windows doesn't signal it, which loopback streams have been known to do.
constexpr DWORD kPacketWaitMs = 50;
constexpr REFERENCE_TIME kBufferDuration = 5 * 10000000; // 5 s in 100 ns, as win-wasapi uses

class UniqueEvent {
public:
	UniqueEvent() : handle_(CreateEventW(nullptr, FALSE, FALSE, nullptr)) {}
	~UniqueEvent() { CloseHandle(handle_); }
	UniqueEvent(const UniqueEvent &) = delete;
	UniqueEvent &operator=(const UniqueEvent &) = delete;
	operator HANDLE() const { return handle_; }
	void set() const { SetEvent(handle_); }

private:
	HANDLE handle_;
};

// Windows calls this on a thread of its own, so it has to be free-threaded.
class ActivationHandler
	: public Microsoft::WRL::RuntimeClass<Microsoft::WRL::RuntimeClassFlags<Microsoft::WRL::ClassicCom>,
					      Microsoft::WRL::FtmBase, IActivateAudioInterfaceCompletionHandler> {
public:
	STDMETHOD(ActivateCompleted)(IActivateAudioInterfaceAsyncOperation *) override
	{
		done_.set();
		return S_OK;
	}
	void wait() const { WaitForSingleObject(done_, INFINITE); }

private:
	UniqueEvent done_;
};

struct Capture {
	ComPtr<IAudioClient> client;
	ComPtr<IAudioCaptureClient> packets;
	speaker_layout speakers = SPEAKERS_STEREO;
	uint32_t sampleRate = 48000;
	uint32_t channels = 2;
};

DWORD channelMask(speaker_layout layout)
{
	switch (layout) {
	case SPEAKERS_MONO:
		return KSAUDIO_SPEAKER_MONO;
	case SPEAKERS_2POINT1:
		return KSAUDIO_SPEAKER_2POINT1;
	case SPEAKERS_4POINT0:
		return KSAUDIO_SPEAKER_SURROUND;
	case SPEAKERS_5POINT1:
		return KSAUDIO_SPEAKER_5POINT1_SURROUND;
	case SPEAKERS_7POINT1:
		return KSAUDIO_SPEAKER_7POINT1_SURROUND;
	default:
		return KSAUDIO_SPEAKER_STEREO;
	}
}

// Opens the capture of everything except processId and the programs it started.
HRESULT openCapture(DWORD processId, HANDLE packetReady, Capture &capture)
{
	obs_audio_info mix{};
	if (!obs_get_audio_info(&mix))
		return E_FAIL;

	// Process loopback has no format of its own: it converts to what it's
	// asked for, so ask for the mix format and libobs needn't resample.
	capture.speakers = mix.speakers;
	capture.sampleRate = mix.samples_per_sec;
	capture.channels = get_audio_channels(mix.speakers);
	WAVEFORMATEXTENSIBLE format{};
	format.Format.wFormatTag = WAVE_FORMAT_EXTENSIBLE;
	format.Format.nChannels = static_cast<WORD>(capture.channels);
	format.Format.nSamplesPerSec = capture.sampleRate;
	format.Format.wBitsPerSample = 32;
	format.Format.nBlockAlign = static_cast<WORD>(capture.channels * sizeof(float));
	format.Format.nAvgBytesPerSec = capture.sampleRate * format.Format.nBlockAlign;
	format.Format.cbSize = sizeof(format) - sizeof(format.Format);
	format.Samples.wValidBitsPerSample = 32;
	format.dwChannelMask = channelMask(mix.speakers);
	format.SubFormat = KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;

	AUDIOCLIENT_ACTIVATION_PARAMS parameters{};
	parameters.ActivationType = AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK;
	parameters.ProcessLoopbackParams.TargetProcessId = processId;
	parameters.ProcessLoopbackParams.ProcessLoopbackMode = PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE;
	PROPVARIANT activation{};
	activation.vt = VT_BLOB;
	activation.blob.cbSize = sizeof(parameters);
	activation.blob.pBlobData = reinterpret_cast<BYTE *>(&parameters);

	auto handler = Microsoft::WRL::Make<ActivationHandler>();
	ComPtr<IActivateAudioInterfaceAsyncOperation> operation;
	HRESULT result = ActivateAudioInterfaceAsync(VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK, __uuidof(IAudioClient),
						     &activation, handler.Get(), &operation);
	if (FAILED(result))
		return result;
	handler->wait();
	HRESULT activated = E_FAIL;
	ComPtr<IUnknown> unknown;
	result = operation->GetActivateResult(&activated, &unknown);
	if (FAILED(result) || FAILED(activated))
		return FAILED(result) ? result : activated;
	if (FAILED(result = unknown.As(&capture.client)))
		return result;

	result = capture.client->Initialize(AUDCLNT_SHAREMODE_SHARED,
					    AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
					    kBufferDuration, 0, &format.Format, nullptr);
	if (FAILED(result) || FAILED(result = capture.client->SetEventHandle(packetReady)) ||
	    FAILED(result = capture.client->GetService(IID_PPV_ARGS(&capture.packets))))
		return result;
	return capture.client->Start();
}

// The window the game track's capture would pick for the same spec: both must
// agree on the program, or its sound would land on both tracks or on neither.
HWND findWindow(const std::string &spec)
{
	char *windowClass = nullptr;
	char *title = nullptr;
	char *executable = nullptr;
	ms_build_window_strings(spec.c_str(), &windowClass, &title, &executable);
	const HWND window = executable && *executable
				    ? ms_find_window(INCLUDE_MINIMIZED, WINDOW_PRIORITY_EXE,
						     windowClass ? windowClass : "", title ? title : "", executable)
				    : nullptr;
	bfree(windowClass);
	bfree(title);
	bfree(executable);
	return window;
}

// Owns the capture thread. Settings arrive from any thread; everything else
// happens on that one thread, so the COM objects need no locking.
class OtherAudioSource {
public:
	OtherAudioSource(obs_data_t *settings, obs_source_t *source)
		: source_(source), window_(obs_data_get_string(settings, "window"))
	{
		thread_ = std::thread([this] { run(); });
	}

	~OtherAudioSource()
	{
		stopping_ = true;
		wake_.set();
		thread_.join();
	}

	void update(obs_data_t *settings)
	{
		{
			std::lock_guard lock(mutex_);
			window_ = obs_data_get_string(settings, "window");
		}
		wake_.set();
	}

	State state() const { return state_; }

private:
	void run()
	{
		SetThreadDescription(GetCurrentThread(), L"clipforge: other audio");
		const HRESULT com = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
		DWORD taskIndex = 0;
		const HANDLE priority = AvSetMmThreadCharacteristicsW(L"Audio", &taskIndex);

		int failures = 0;
		while (!stopping_) {
			const DWORD excluded = processToExclude();
			Capture capture;
			const HRESULT opened = openCapture(excluded, packetReady_, capture);
			if (SUCCEEDED(opened)) {
				failures = 0;
				state_ = State::Running;
				blog(LOG_INFO, "[clipforge] recording all sound except process %lu", excluded);
				captureUntilChanged(capture, excluded);
				capture.client->Stop();
				continue;
			}
			if (failures == 0)
				blog(LOG_WARNING, "[clipforge] could not record the other sound: 0x%08lX", opened);
			if (++failures >= kAttemptsBeforeGivingUp)
				state_ = State::Failed;
			WaitForSingleObject(wake_, kRetryMs);
		}

		if (priority)
			AvRevertMmThreadCharacteristics(priority);
		if (SUCCEEDED(com))
			CoUninitialize();
	}

	// With no window to go by (the game is still starting, or just closed),
	// leaving out this engine, which never plays anything, records it all.
	DWORD processToExclude() const
	{
		std::string window;
		{
			std::lock_guard lock(mutex_);
			window = window_;
		}
		DWORD processId = 0;
		if (const HWND found = findWindow(window))
			GetWindowThreadProcessId(found, &processId);
		return processId ? processId : GetCurrentProcessId();
	}

	// Returns when the program to leave out changed, the stream broke or the
	// source is going away.
	void captureUntilChanged(const Capture &capture, DWORD excluded)
	{
		const HANDLE signals[] = {wake_, packetReady_};
		ULONGLONG lastCheck = GetTickCount64();
		while (!stopping_) {
			const DWORD signal = WaitForMultipleObjects(2, signals, FALSE, kPacketWaitMs);
			if (stopping_)
				return;
			// A game that restarts keeps its name but gets a new process.
			const ULONGLONG now = GetTickCount64();
			if (signal == WAIT_OBJECT_0 || now - lastCheck >= kWindowCheckMs) {
				lastCheck = now;
				if (processToExclude() != excluded)
					return;
			}
			if (!forwardPackets(capture))
				return;
		}
	}

	bool forwardPackets(const Capture &capture)
	{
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
			if (flags & AUDCLNT_BUFFERFLAGS_SILENT) {
				// The buffer's content is undefined then.
				const size_t bytes = size_t{frames} * capture.channels * sizeof(float);
				if (silence_.size() < bytes)
					silence_.resize(bytes);
				samples = silence_.data();
			}
			obs_source_audio audio{};
			audio.data[0] = samples;
			audio.frames = frames;
			audio.speakers = capture.speakers;
			audio.format = AUDIO_FORMAT_FLOAT;
			audio.samples_per_sec = capture.sampleRate;
			// 100 ns units on the clock libobs uses, like the game track's
			// capture, so the two tracks stay in step.
			audio.timestamp = timestamp * 100;
			obs_source_output_audio(source_, &audio);
			capture.packets->ReleaseBuffer(frames);
			result = capture.packets->GetNextPacketSize(&waiting);
		}
		return SUCCEEDED(result);
	}

	obs_source_t *const source_;
	mutable std::mutex mutex_;
	std::string window_;
	std::atomic<bool> stopping_ = false;
	std::atomic<State> state_ = State::Starting;
	UniqueEvent wake_;
	UniqueEvent packetReady_;
	std::vector<BYTE> silence_;
	std::thread thread_; // last, so it starts with everything above ready
};

} // namespace

void registerSource()
{
	obs_source_info info{};
	info.id = kSourceId;
	info.type = OBS_SOURCE_TYPE_INPUT;
	info.output_flags = OBS_SOURCE_AUDIO | OBS_SOURCE_DO_NOT_DUPLICATE;
	info.get_name = [](void *) { return "ClipForge Other Audio"; };
	info.create = [](obs_data_t *settings, obs_source_t *source) -> void * {
		return new OtherAudioSource(settings, source);
	};
	info.destroy = [](void *data) { delete static_cast<OtherAudioSource *>(data); };
	info.update = [](void *data, obs_data_t *settings) { static_cast<OtherAudioSource *>(data)->update(settings); };
	obs_register_source(&info);
}

State state(obs_source_t *source)
{
	const auto *other = static_cast<const OtherAudioSource *>(obs_obj_get_data(source));
	return other ? other->state() : State::Failed;
}

} // namespace clipforge::other_audio
