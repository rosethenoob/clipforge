#include "screenshot.hpp"

#include "capture_graph.hpp"

#include <obs.h>

#include <wincodec.h>
#include <windows.h>
#include <wrl/client.h>

#include <cstring>
#include <filesystem>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace clipforge {

namespace {

struct Frame {
	uint32_t width = 0;
	uint32_t height = 0;
	std::vector<uint8_t> bgra; // tightly packed, width * 4 bytes per row
};

// Renders the main view into an off-screen BGRA target and reads it back.
// Same approach as OBS Studio's own screenshot feature, minus Qt.
// `maxWidth` > 0 renders a smaller target: the projection still spans the
// whole canvas, so the GPU does the downscale and the readback stays small
// (a 960 px preview is ~2 MB instead of ~15 MB at 1440p).
// THREADING: obs_enter_graphics takes the graphics mutex, so this serialises
// with the render thread for the duration of one readback.
bool readMainFrame(Frame &frame, uint32_t maxWidth = 0, bool withOverlays = true)
{
	obs_video_info info{};
	if (!obs_get_video_info(&info))
		return false;
	frame.width = info.base_width;
	frame.height = info.base_height;
	if (maxWidth > 0 && frame.width > maxWidth) {
		frame.height = static_cast<uint32_t>(static_cast<uint64_t>(frame.height) * maxWidth / frame.width) & ~1u;
		frame.width = maxWidth;
	}
	const float canvasWidth = static_cast<float>(info.base_width);
	const float canvasHeight = static_cast<float>(info.base_height);

	bool ok = false;
	obs_enter_graphics();
	gs_texrender_t *texrender = gs_texrender_create(GS_BGRA, GS_ZS_NONE);
	gs_stagesurf_t *stage = gs_stagesurface_create(frame.width, frame.height, GS_BGRA);

	if (texrender && stage && gs_texrender_begin(texrender, frame.width, frame.height)) {
		vec4 clearColor{};
		vec4_zero(&clearColor);
		gs_clear(GS_CLEAR_COLOR, &clearColor, 0.0f, 0);
		gs_ortho(0.0f, canvasWidth, 0.0f, canvasHeight, -100.0f, 100.0f);
		if (withOverlays) {
			gs_blend_state_push();
			gs_blend_function(GS_BLEND_ONE, GS_BLEND_ZERO);
			obs_render_main_texture();
			gs_blend_state_pop();
		} else {
			drawCaptureOnly();
		}
		gs_texrender_end(texrender);

		gs_stage_texture(stage, gs_texrender_get_texture(texrender));
		uint8_t *data = nullptr;
		uint32_t linesize = 0;
		if (gs_stagesurface_map(stage, &data, &linesize)) {
			const size_t rowBytes = static_cast<size_t>(frame.width) * 4;
			frame.bgra.resize(rowBytes * frame.height);
			for (uint32_t y = 0; y < frame.height; ++y)
				std::memcpy(frame.bgra.data() + y * rowBytes, data + static_cast<size_t>(y) * linesize,
					    rowBytes);
			gs_stagesurface_unmap(stage);
			ok = true;
		}
	}
	gs_stagesurface_destroy(stage);
	gs_texrender_destroy(texrender);
	obs_leave_graphics();

	// Letterbox bars and some capture paths leave alpha at 0; screenshots
	// must be opaque or viewers show a checkerboard.
	for (size_t i = 3; i < frame.bgra.size(); i += 4)
		frame.bgra[i] = 0xFF;
	return ok;
}

bool encodeWithWic(const Frame &frame, const std::wstring &path, ImageFormat format, int jpegQuality,
		   std::string &error)
{
	// The command thread may not have COM initialised yet; S_FALSE just means
	// it already was. Balanced with CoUninitialize below.
	const HRESULT comInit = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
	bool ok = false;
	do {
		ComPtr<IWICImagingFactory> factory;
		if (FAILED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER,
					    IID_PPV_ARGS(&factory)))) {
			error = "Windows Imaging Component is unavailable.";
			break;
		}
		ComPtr<IWICBitmap> bitmap;
		if (FAILED(factory->CreateBitmapFromMemory(frame.width, frame.height, GUID_WICPixelFormat32bppBGRA,
							  frame.width * 4, static_cast<UINT>(frame.bgra.size()),
							  const_cast<BYTE *>(frame.bgra.data()), &bitmap))) {
			error = "Couldn't prepare the screenshot image.";
			break;
		}

		// Write to "<path>.tmp" then rename: a crash mid-encode never leaves a
		// truncated image under the final name.
		const std::wstring tempPath = path + L".tmp";
		ComPtr<IWICStream> stream;
		factory->CreateStream(&stream);
		if (!stream || FAILED(stream->InitializeFromFilename(tempPath.c_str(), GENERIC_WRITE))) {
			error = "Couldn't write to the screenshot folder.";
			break;
		}

		ComPtr<IWICBitmapEncoder> encoder;
		const GUID container = format == ImageFormat::Png ? GUID_ContainerFormatPng : GUID_ContainerFormatJpeg;
		factory->CreateEncoder(container, nullptr, &encoder);
		encoder->Initialize(stream.Get(), WICBitmapEncoderNoCache);

		ComPtr<IWICBitmapFrameEncode> frameEncode;
		ComPtr<IPropertyBag2> options;
		encoder->CreateNewFrame(&frameEncode, &options);
		if (format == ImageFormat::Jpeg && options) {
			PROPBAG2 option{};
			option.pstrName = const_cast<LPOLESTR>(L"ImageQuality");
			VARIANT value;
			VariantInit(&value);
			value.vt = VT_R4;
			value.fltVal = static_cast<float>(jpegQuality < 1 ? 90 : (jpegQuality > 100 ? 100 : jpegQuality)) / 100.0f;
			options->Write(1, &option, &value);
		}
		frameEncode->Initialize(options.Get());
		frameEncode->SetSize(frame.width, frame.height);

		// PNG accepts BGRA directly; JPEG needs 24bpp BGR, so convert.
		ComPtr<IWICBitmapSource> source = bitmap;
		if (format == ImageFormat::Jpeg) {
			ComPtr<IWICFormatConverter> converter;
			factory->CreateFormatConverter(&converter);
			converter->Initialize(bitmap.Get(), GUID_WICPixelFormat24bppBGR, WICBitmapDitherTypeNone, nullptr,
					      0.0, WICBitmapPaletteTypeCustom);
			source = converter;
		}
		WICPixelFormatGUID pixelFormat = format == ImageFormat::Png ? GUID_WICPixelFormat32bppBGRA
									    : GUID_WICPixelFormat24bppBGR;
		frameEncode->SetPixelFormat(&pixelFormat);
		if (FAILED(frameEncode->WriteSource(source.Get(), nullptr)) || FAILED(frameEncode->Commit()) ||
		    FAILED(encoder->Commit())) {
			error = "Encoding the screenshot failed.";
			break;
		}
		// The encoder objects hold references to the stream, which owns the
		// file handle. All of them must be released or the rename fails with
		// a sharing violation.
		source.Reset();
		frameEncode.Reset();
		encoder.Reset();
		stream.Reset();
		if (!MoveFileExW(tempPath.c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING)) {
			DeleteFileW(tempPath.c_str());
			error = "Couldn't finish saving the screenshot.";
			break;
		}
		ok = true;
	} while (false);

	if (SUCCEEDED(comInit))
		CoUninitialize();
	return ok;
}

} // namespace

bool saveScreenshot(const std::wstring &path, ImageFormat format, int jpegQuality, std::string &error)
{
	Frame frame;
	if (!readMainFrame(frame) || frame.bgra.empty()) {
		error = "Couldn't read the current frame from the GPU.";
		return false;
	}
	std::error_code ec;
	std::filesystem::create_directories(std::filesystem::path(path).parent_path(), ec);
	return encodeWithWic(frame, path, format, jpegQuality, error);
}

bool savePreviewFrame(const std::wstring &path, uint32_t maxWidth, bool withOverlays, std::string &error)
{
	Frame frame;
	if (!readMainFrame(frame, maxWidth, withOverlays) || frame.bgra.empty()) {
		error = "Couldn't read the current frame from the GPU.";
		return false;
	}
	std::error_code ec;
	std::filesystem::create_directories(std::filesystem::path(path).parent_path(), ec);
	return encodeWithWic(frame, path, ImageFormat::Jpeg, 80, error);
}

} // namespace clipforge
