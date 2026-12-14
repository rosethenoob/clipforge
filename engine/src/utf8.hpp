// utf8.hpp
//
// C++20 changed path::u8string() to return std::u8string (char8_t), while
// libobs takes UTF-8 as plain `const char *`. These helpers do the
// reinterpretation in one place instead of casts scattered around.
#pragma once

#include <filesystem>
#include <string>

namespace clipforge {

inline std::string pathToUtf8(const std::u8string &text)
{
	return std::string(text.begin(), text.end());
}

inline std::string pathToUtf8(const std::filesystem::path &path)
{
	return pathToUtf8(path.u8string());
}

inline std::filesystem::path utf8ToPath(const std::string &text)
{
	return std::filesystem::path(std::u8string(text.begin(), text.end()));
}

} // namespace clipforge
