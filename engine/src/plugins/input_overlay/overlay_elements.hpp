/*************************************************************************
 * Based on input-overlay (git.vrsal.cc/alex/input-overlay), v5.1.3
 * Copyright 2026 univrsal <uni@vrsal.cc>
 * Changed for ClipForge in December 2026: no Qt, no hooks, one drawing
 * function instead of a class per element type, smoothed mouse movement.
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, version 2 of the License.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <http://www.gnu.org/licenses/>.
 *************************************************************************/

// overlay_elements.hpp
//
// One part of an overlay picture: a key, a stick, the mouse wheel. Each is a
// rectangle in the preset's image, with the "pressed" version next to it.
#pragma once

#include "input_state.hpp"

#include <graphics/graphics.h>
#include <graphics/vec2.h>
#include <obs.hpp>

#include <vector>

namespace clipforge::input_overlay {

// Values of "type" in the layout files.
enum class ElementType {
	Texture = 0,
	Key = 1,
	GamepadButton = 2,
	MouseButton = 3,
	MouseWheel = 4,
	AnalogStick = 5,
	Trigger = 6,
	GamepadId = 7,
	Dpad = 8,
	MouseMovement = 9,
};

// "direction" of a trigger: the way it fills.
enum class FillDirection { None = 0, Up = 1, Down = 2, Left = 3, Right = 4 };

struct Element {
	ElementType type = ElementType::Texture;
	vec2 position{};
	gs_rect sprite{};
	size_t code = 0;        // key, mouse button or pad button
	bool rightSide = false; // sticks and triggers
	float radius = 0.0f;    // how far a stick or the mouse dot moves
	FillDirection direction = FillDirection::None;
	bool triggerIsButton = false;
	bool mouseArrow = false; // turns toward the movement instead of sliding
};

// The UI reads the layout file and sends its elements as flat objects, because
// libobs's JSON reader can't hold arrays of plain numbers.
std::vector<Element> parseElements(obs_data_array_t *elements);

// Mouse movement is shown over time, so it needs state between frames.
struct MouseMotion {
	bool started = false;
	int64_t lastX = 0;
	int64_t lastY = 0;
	float offsetX = 0.0f; // -1..1
	float offsetY = 0.0f;
	float angle = 0.0f;

	// `countsForFullOffset`: mouse counts per 1/60 s that push the dot to the edge.
	void update(const InputSnapshot &input, float seconds, float countsForFullOffset);
};

// Render thread, inside a gs_effect_loop of `effect` (the default effect).
void drawElement(const Element &element, gs_effect_t *effect, gs_texture_t *texture, const InputSnapshot &input,
		 const MouseMotion &motion);

} // namespace clipforge::input_overlay
