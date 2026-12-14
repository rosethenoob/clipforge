// module_loader.hpp
//
// Loads exactly the OBS plugins ClipForge needs.
//
// WHY not obs_load_core_modules(): in OBS 33 it walks a list of every module
// that was enabled at build time (including Qt UI plugins such as
// frontend-tools) and aborts at the first one it cannot find. A headless
// engine has no use for UI plugins, so we open our own allow-list with the
// public obs_open_module/obs_init_module API instead.
#pragma once

#include <filesystem>
#include <string>
#include <vector>

namespace clipforge {

struct ModuleLoadResult {
	std::vector<std::string> loaded;
	std::vector<std::string> missingOptional; // e.g. obs-qsv11 not shipped
	std::string fatalError;                   // non-empty if a required module failed
};

// `runtimeRoot` is the folder that contains bin\64bit, data and core.
ModuleLoadResult loadEngineModules(const std::filesystem::path &runtimeRoot);

} // namespace clipforge
