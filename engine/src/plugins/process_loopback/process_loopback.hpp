// process_loopback.hpp
//
// Windows' process loopback (Windows 10 2004+): the sound of one program and the
// programs it started, or of everything except them. Shared by ClipForge's own
// audio sources (other_audio, app_audio). OBS's win-wasapi uses the same API.
#pragma once

#include <obs.h>

#include <windows.h>
#include <audioclient.h>
#include <audioclientactivationparams.h>
#include <wrl/client.h>

#include <cstdint>

namespace clipforge::process_loopback {

// An auto-reset event, closed with its owner.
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

struct Capture {
	Microsoft::WRL::ComPtr<IAudioClient> client;
	Microsoft::WRL::ComPtr<IAudioCaptureClient> packets;
	speaker_layout speakers = SPEAKERS_STEREO;
	uint32_t sampleRate = 48000;
	uint32_t channels = 2;
};

// Opens and starts a capture in libobs' mix format (float, interleaved), so
// libobs needn't resample. packetReady is signaled when there's sound to read.
// Call on a COM (MTA) thread; the capture must be used on that thread.
HRESULT open(DWORD processId, PROCESS_LOOPBACK_MODE mode, HANDLE packetReady, Capture &capture);

} // namespace clipforge::process_loopback
