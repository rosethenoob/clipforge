#include "preview_stream.hpp"

#include "capture_graph.hpp"

#include <d3d11.h>
#include <wrl/client.h>

#include <algorithm>

using Microsoft::WRL::ComPtr;

namespace clipforge {

namespace {

constexpr uint32_t kMinimumPreviewSize = 2;

// The UI may only open the textures on the adapter that owns them. On hybrid
// PCs the window can sit on the other GPU, so it compares this value first.
bool readAdapterLuid(PreviewStreamInfo &info)
{
	auto *device = static_cast<ID3D11Device *>(gs_get_device_obj());
	ComPtr<IDXGIDevice> dxgiDevice;
	ComPtr<IDXGIAdapter> adapter;
	DXGI_ADAPTER_DESC description{};
	if (!device || FAILED(device->QueryInterface(IID_PPV_ARGS(&dxgiDevice))) ||
	    FAILED(dxgiDevice->GetAdapter(&adapter)) || FAILED(adapter->GetDesc(&description)))
		return false;
	info.adapterLuidLow = description.AdapterLuid.LowPart;
	info.adapterLuidHigh = description.AdapterLuid.HighPart;
	return true;
}

} // namespace

PreviewStream::~PreviewStream()
{
	stop();
}

bool PreviewStream::start(uint32_t divisor, PreviewStreamInfo &info, std::string &error)
{
	stop();

	obs_video_info video{};
	if (!obs_get_video_info(&video)) {
		error = "Video isn't running yet.";
		return false;
	}
	divisor_ = std::max(divisor, 1u);
	// Output size, not canvas size: the preview shows what a clip will contain.
	width_ = std::max((video.output_width / divisor_) & ~1u, kMinimumPreviewSize);
	height_ = std::max((video.output_height / divisor_) & ~1u, kMinimumPreviewSize);
	info.width = width_;
	info.height = height_;
	info.fps = video.fps_num / (video.fps_den * divisor_);

	if (!createResources(info, error)) {
		destroyResources();
		return false;
	}

	// Show the very next frame instead of waiting out the divisor.
	skippedFrames_ = divisor_ - 1;
	shownFrames_ = 0;
	nextTexture_ = 0;
	pendingTexture_ = -1;
	obs_add_main_rendered_callback(onFrameRendered, this);
	active_ = true;
	return true;
}

void PreviewStream::stop()
{
	if (!active_)
		return;
	active_ = false;
	// Takes the same mutex the render thread holds while running callbacks, so
	// once this returns renderFrame() can't be running. Don't hold the graphics
	// lock here: the render thread takes graphics first and the mutex second.
	obs_remove_main_rendered_callback(onFrameRendered, this);
	destroyResources();
}

bool PreviewStream::createResources(PreviewStreamInfo &info, std::string &error)
{
	info.mappingName = "Local\\ClipForgePreview-" + std::to_string(GetCurrentProcessId());
	mapping_ = CreateFileMappingA(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, sizeof(uint64_t),
				      info.mappingName.c_str());
	void *view = mapping_ ? MapViewOfFile(mapping_, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(uint64_t)) : nullptr;
	info.frameEventName = "Local\\ClipForgePreviewFrame-" + std::to_string(GetCurrentProcessId());
	frameEvent_ = CreateEventA(nullptr, FALSE, FALSE, info.frameEventName.c_str());
	if (!view || !frameEvent_) {
		if (view)
			UnmapViewOfFile(view);
		error = "Couldn't set up the live preview.";
		return false;
	}
	static_assert(std::atomic<uint64_t>::is_always_lock_free, "the UI process reads this value directly");
	published_ = static_cast<std::atomic<uint64_t> *>(view);
	published_->store(0);

	bool ok = false;
	obs_enter_graphics();
	// The draw needs GS_BGRA: libobs writes it through an sRGB view, which a
	// plain UNORM texture doesn't have, and the picture would come out dark.
	scaled_ = gs_texrender_create(GS_BGRA, GS_ZS_NONE);
	ok = scaled_ && readAdapterLuid(info);
	for (size_t i = 0; ok && i < shared_.size(); ++i) {
		// The shared copy needs GS_BGRA_UNORM: GS_BGRA is a typeless DXGI
		// format, and Direct3D 9 (which WPF is built on) refuses to open it.
		shared_[i] = gs_texture_create(width_, height_, GS_BGRA_UNORM, 1, nullptr,
					       GS_RENDER_TARGET | GS_SHARED_TEX);
		info.handles[i] = shared_[i] ? gs_texture_get_shared_handle(shared_[i]) : GS_INVALID_HANDLE;
		ok = shared_[i] && info.handles[i] != GS_INVALID_HANDLE;
	}
	obs_leave_graphics();
	if (!ok)
		error = "This graphics card can't share the live preview.";
	return ok;
}

void PreviewStream::destroyResources()
{
	obs_enter_graphics();
	for (auto &texture : shared_) {
		gs_texture_destroy(texture);
		texture = nullptr;
	}
	gs_texrender_destroy(scaled_);
	scaled_ = nullptr;
	obs_leave_graphics();

	if (published_)
		UnmapViewOfFile(published_);
	published_ = nullptr;
	if (mapping_)
		CloseHandle(mapping_);
	mapping_ = nullptr;
	if (frameEvent_)
		CloseHandle(frameEvent_);
	frameEvent_ = nullptr;
}

// Render thread, right after the scene was drawn and before it is encoded.
// Anything slow in here delays the recording itself.
void PreviewStream::onFrameRendered(void *param)
{
	static_cast<PreviewStream *>(param)->renderFrame();
}

void PreviewStream::renderFrame()
{
	if (++skippedFrames_ < divisor_)
		return;
	skippedFrames_ = 0;

	// Announce the previous picture only now. Plain shared textures have no
	// fence, so the one-frame wait is what lets the GPU finish it first. The
	// cost is one shown frame of delay, which a preview can afford.
	if (pendingTexture_ >= 0) {
		published_->store((++shownFrames_ << 2) | static_cast<uint64_t>(pendingTexture_),
				  std::memory_order_release);
		SetEvent(frameEvent_);
	}

	obs_video_info video{};
	if (!obs_get_video_info(&video))
		return;
	gs_texrender_reset(scaled_);
	if (!gs_texrender_begin(scaled_, width_, height_))
		return;
	vec4 black{};
	vec4_set(&black, 0.0f, 0.0f, 0.0f, 1.0f);
	gs_clear(GS_CLEAR_COLOR, &black, 0.0f, 0);
	gs_ortho(0.0f, static_cast<float>(video.base_width), 0.0f, static_cast<float>(video.base_height), -100.0f,
		 100.0f);
	if (overlaysShown_)
		obs_render_main_texture();
	else
		drawCaptureOnly();
	gs_texrender_end(scaled_);

	gs_copy_texture(shared_[nextTexture_], gs_texrender_get_texture(scaled_));
	gs_flush(); // other processes only see submitted work
	pendingTexture_ = static_cast<int>(nextTexture_);
	nextTexture_ = (nextTexture_ + 1) % shared_.size();
}

} // namespace clipforge
