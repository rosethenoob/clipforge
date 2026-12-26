// overlay_drawing.hpp
//
// Turns a preset's elements and the current input into pieces of the preset's
// image, and draws them.
//
// Written from the layout file format and from what overlays look like on
// screen, without using the Input Overlay plugin's source code.
#pragma once

#include "input_state.hpp"

#include <obs.h>

#include <array>
#include <vector>

namespace clipforge::input_overlay {

// The numbers are the "type" values of the layout files.
enum class ElementKind {
	Picture = 0,
	Key = 1,
	PadButton = 2,
	MouseButton = 3,
	Wheel = 4,
	Stick = 5,
	Trigger = 6,
	PlayerNumber = 7,
	Dpad = 8,
	MouseMovement = 9,
};

// Which way a trigger's pressed picture grows. Values from the layout files; anything else draws no fill.
enum class FillDirection { None = 0, Up = 1, Down = 2, Left = 3, Right = 4 };

// One entry of a layout. `sheet*` is the rectangle of its normal picture; the
// pictures for other states sit next to it in the image, see besideNormal().
struct Element {
	ElementKind kind = ElementKind::Picture;
	float x = 0.0f;
	float y = 0.0f;
	int sheetX = 0;
	int sheetY = 0;
	int width = 0;
	int height = 0;
	int code = 0;         // key, mouse button or controller button
	bool rightSide = false; // sticks and triggers
	float reach = 0.0f;   // how far a stick or the mouse dot travels, in pixels
	FillDirection fill = FillDirection::None;
	bool triggerIsButton = false;
	bool pointsAtMovement = false; // an arrow that turns, instead of a dot that moves
};

// The mouse's recent movement. One per overlay, render thread only.
class MouseMotion {
public:
	// `countsForFullReach`: mouse counts per 60th of a second that push the dot all the way out.
	void update(const InputSnapshot &input, float seconds, float countsForFullReach);

	// Where the dot is, from -1 to 1 on each axis and never outside a circle of radius 1.
	float x() const { return x_; }
	float y() const { return y_; }
	// Radians clockwise from "up". Keeps the last direction while the mouse rests.
	float heading() const { return heading_; }

private:
	bool started_ = false;
	int64_t lastX_ = 0;
	int64_t lastY_ = 0;
	float x_ = 0.0f;
	float y_ = 0.0f;
	float heading_ = 0.0f;
};

// A rectangle of the image and where it goes.
struct Piece {
	int sheetX = 0;
	int sheetY = 0;
	int width = 0;
	int height = 0;
	float x = 0.0f;
	float y = 0.0f;
	float turn = 0.0f; // radians clockwise, around the piece's middle
};

// Back to front. No element needs more than two.
struct Pieces {
	std::array<Piece, 2> items{};
	size_t count = 0;
	void add(const Piece &piece) { items[count++] = piece; }
};

// Skips entries of unknown kinds.
std::vector<Element> readElements(obs_data_array_t *entries);

// `now` is os_gettime_ns. Touches no graphics state.
Pieces piecesFor(const Element &element, const InputSnapshot &input, const MouseMotion &motion, uint64_t now);

// Inside a gs_effect_loop of `effect`, with the graphics lock held.
void drawPieces(const Pieces &pieces, gs_effect_t *effect, gs_texture_t *image);

} // namespace clipforge::input_overlay
