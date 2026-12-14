// overlay_source.hpp
//
// The libobs source that draws an input overlay into the recording. It's part
// of the engine instead of the original plugin DLL, because that DLL needs
// OBS Studio's window and Qt, and this engine has neither.
#pragma once

#include "overlay_elements.hpp"

#include <graphics/image-file.h>

#include <memory>
#include <string>

namespace clipforge::input_overlay {

constexpr const char *kSourceId = "clipforge_input_overlay";

// A preset ready to draw. Loaded once and shared while position and opacity
// change, because decoding the image takes far longer than a frame.
class OverlayPicture {
public:
	// Decodes on the calling thread; only the upload holds the graphics lock.
	OverlayPicture(const std::string &imagePath, uint32_t width, uint32_t height, std::vector<Element> elements);
	~OverlayPicture();
	OverlayPicture(const OverlayPicture &) = delete;
	OverlayPicture &operator=(const OverlayPicture &) = delete;

	bool loaded() const { return image_.loaded && image_.texture; }
	gs_texture_t *texture() const { return image_.texture; }
	uint32_t width() const { return width_; }
	uint32_t height() const { return height_; }
	const std::vector<Element> &elements() const { return elements_; }

private:
	gs_image_file_ex_t image_{};
	uint32_t width_;
	uint32_t height_;
	std::vector<Element> elements_;
};

struct OverlayLook {
	float opacity = 1.0f;
	// False: drawn only while a game is recorded, and reacting only while it's focused.
	bool always = false;
	std::string controller;
	PadMode padMode = PadMode::Automatic;
	float mouseCounts = 50.0f;
};

// Once, after obs_startup.
void registerSource();

// Swaps what a source draws from the next frame on. Any thread.
void setContent(obs_source_t *source, std::shared_ptr<const OverlayPicture> picture, const OverlayLook &look);

} // namespace clipforge::input_overlay
