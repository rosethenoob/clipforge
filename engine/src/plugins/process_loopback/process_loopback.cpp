#include "process_loopback.hpp"

#include <ks.h>
#include <ksmedia.h>
#include <mmdeviceapi.h>
#include <wrl/implements.h>

namespace clipforge::process_loopback {

namespace {

using Microsoft::WRL::ComPtr;

constexpr REFERENCE_TIME kBufferDuration = 5 * 10000000; // 5 s in 100 ns, as win-wasapi uses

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

} // namespace

HRESULT open(DWORD processId, PROCESS_LOOPBACK_MODE mode, HANDLE packetReady, Capture &capture)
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
	parameters.ProcessLoopbackParams.ProcessLoopbackMode = mode;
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

} // namespace clipforge::process_loopback
