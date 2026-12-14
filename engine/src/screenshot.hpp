// screenshot.hpp
//
// Captures the composited output frame (exactly what goes into clips: the
// game/window/monitor source, never the desktop behind it) and encodes it
// with the Windows Imaging Component. No extra image libraries needed.
#pragma once

#include <cstdint>
#include <string>

namespace clipforge {

enum class ImageFormat { Png, Jpeg };

// Blocks the calling thread for one GPU readback (a few ms at 1440p).
// `jpegQuality` is 0..100 and ignored for PNG.
bool saveScreenshot(const std::wstring &path, ImageFormat format, int jpegQuality, std::string &error);

// Writes a downscaled JPEG of the current output frame for the UI's Preview
// page. Called a few times a second only while that page is open.
// `withOverlays` false leaves the input overlays out.
bool savePreviewFrame(const std::wstring &path, uint32_t maxWidth, bool withOverlays, std::string &error);

} // namespace clipforge
