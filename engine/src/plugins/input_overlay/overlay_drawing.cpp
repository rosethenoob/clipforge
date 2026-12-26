#include "overlay_drawing.hpp"

#include <algorithm>
#include <cmath>

namespace clipforge::input_overlay {

namespace {

// Pictures of one element are this many pixels apart in the image.
constexpr int kSheetGap = 3;

// A wheel notch has no "released" event, so it's shown for a moment.
constexpr uint64_t kWheelShownNs = 150'000'000;

// Triggers rarely rest at exactly 0.
constexpr float kTriggerPressed = 0.1f;

// Counts in one frame. Below this it's sensor noise, which would make the arrow twitch.
constexpr float kLeastTurningMove = 2.0f;

// How fast the dot follows: it covers 63% of the way in this time. Long
// enough to hide the uneven spacing of mouse reports.
constexpr float kDotFollowSeconds = 0.0411f;
constexpr float kReferenceFrameSeconds = 1.0f / 60.0f;

// SDL_GamepadButton and SDL_GamepadAxis values, which every pad reader uses.
constexpr size_t kGuideButton = 5;
constexpr size_t kLeftStickButton = 7;
constexpr size_t kRightStickButton = 8;
constexpr size_t kDpadUp = 11;
constexpr size_t kDpadDown = 12;
constexpr size_t kDpadLeft = 13;
constexpr size_t kDpadRight = 14;
constexpr size_t kLeftStickAxis = 0; // followed by its Y axis
constexpr size_t kRightStickAxis = 2;
constexpr size_t kLeftTriggerAxis = 4;
constexpr size_t kRightTriggerAxis = 5;

// Order of the wheel's pictures in the image.
constexpr int kWheelPressedPicture = 1;
constexpr int kWheelUpPicture = 2;
constexpr int kWheelDownPicture = 3;

// The normal picture, then one for each of players 1 to 3, then the glow of a
// held Guide button. Player 4 and later share player 3's.
constexpr int kLastPlayerPicture = 3;
constexpr int kGuideGlowPicture = 4;

template<size_t N> bool isDown(const std::array<bool, N> &states, int code)
{
	return code >= 0 && static_cast<size_t>(code) < N && states[static_cast<size_t>(code)];
}

Piece normalPicture(const Element &element)
{
	return {element.sheetX, element.sheetY, element.width, element.height, element.x, element.y};
}

// The picture `index` places to the right of the normal one.
Piece besideNormal(const Element &element, int index)
{
	Piece piece = normalPicture(element);
	piece.sheetX += index * (element.width + kSheetGap);
	return piece;
}

// Pressed pictures are below the normal one.
Piece pressable(const Element &element, bool pressed)
{
	Piece piece = normalPicture(element);
	if (pressed)
		piece.sheetY += element.height + kSheetGap;
	return piece;
}

// The scroll pictures are only arrows in many presets, so the wheel itself is drawn below them.
void addWheel(Pieces &pieces, const Element &element, const InputSnapshot &input, uint64_t now)
{
	constexpr int kMiddleButton = 3;
	pieces.add(besideNormal(element, isDown(input.mouse, kMiddleButton) ? kWheelPressedPicture : 0));
	if (input.wheelDirection != 0 && now - input.wheelTimeNs < kWheelShownNs)
		pieces.add(besideNormal(element, input.wheelDirection > 0 ? kWheelUpPicture : kWheelDownPicture));
}

void addPlayerNumber(Pieces &pieces, const Element &element, const GamepadState &pad)
{
	if (!pad.connected)
		return;
	if (pad.buttons[kGuideButton])
		pieces.add(besideNormal(element, kGuideGlowPicture));
	pieces.add(besideNormal(element, std::clamp(pad.playerIndex + 1, 0, kLastPlayerPicture)));
}

int dpadPicture(const GamepadState &pad)
{
	// By row (neither, up, down) and column (neither, left, right).
	constexpr int kPictures[3][3] = {{0, 1, 2}, {3, 5, 6}, {4, 7, 8}};
	// Opposite directions together only happen on worn or modified pads. Up and right win.
	const int row = pad.buttons[kDpadUp] ? 1 : pad.buttons[kDpadDown] ? 2 : 0;
	const bool diagonal = row != 0;
	const bool left = pad.buttons[kDpadLeft];
	const bool right = pad.buttons[kDpadRight];
	const int column = right && !(diagonal && left) ? 2 : left ? 1 : 0;
	return kPictures[row][column];
}

Piece stick(const Element &element, const GamepadState &pad)
{
	const size_t axis = element.rightSide ? kRightStickAxis : kLeftStickAxis;
	Piece piece = pressable(element, pad.buttons[element.rightSide ? kRightStickButton : kLeftStickButton]);
	piece.x += pad.axes[axis] * element.reach;
	piece.y += pad.axes[axis + 1] * element.reach;
	return piece;
}

// The part of the pressed picture that a trigger pulled this far uncovers, in
// whole pixels so the two pictures stay lined up. Width or height can be 0.
Piece pulledPart(const Element &element, float pull)
{
	Piece part = pressable(element, true);
	const bool vertical = element.fill == FillDirection::Up || element.fill == FillDirection::Down;
	int &length = vertical ? part.height : part.width;
	const int full = length;
	length = std::clamp(static_cast<int>(static_cast<float>(full) * pull), 0, full);
	const int hidden = full - length;
	if (element.fill == FillDirection::Up) {
		part.sheetY += hidden;
		part.y += static_cast<float>(hidden);
	} else if (element.fill == FillDirection::Left) {
		part.sheetX += hidden;
		part.x += static_cast<float>(hidden);
	}
	return part;
}

void addTrigger(Pieces &pieces, const Element &element, const GamepadState &pad)
{
	const float pull = pad.axes[element.rightSide ? kRightTriggerAxis : kLeftTriggerAxis];
	if (element.triggerIsButton) {
		pieces.add(pressable(element, pull >= kTriggerPressed));
		return;
	}
	pieces.add(normalPicture(element));
	if (element.fill == FillDirection::None)
		return;
	const Piece part = pulledPart(element, pull);
	if (part.width > 0 && part.height > 0)
		pieces.add(part);
}

Piece mouseMovement(const Element &element, const MouseMotion &motion)
{
	Piece piece = normalPicture(element);
	if (element.pointsAtMovement) {
		// A layout gives an arrow's top right corner. Everything else gives the top left one.
		piece.x -= static_cast<float>(element.width);
		piece.turn = motion.heading();
	} else {
		piece.x += motion.x() * element.reach;
		piece.y += motion.y() * element.reach;
	}
	return piece;
}

FillDirection fillFrom(long long value)
{
	return value >= 1 && value <= 4 ? static_cast<FillDirection>(value) : FillDirection::None;
}

} // namespace

void MouseMotion::update(const InputSnapshot &input, float seconds, float countsForFullReach)
{
	const float dx = started_ ? static_cast<float>(input.mouseX - lastX_) : 0.0f;
	const float dy = started_ ? static_cast<float>(input.mouseY - lastY_) : 0.0f;
	started_ = true;
	lastX_ = input.mouseX;
	lastY_ = input.mouseY;

	const float distance = std::hypot(dx, dy);
	if (distance >= kLeastTurningMove)
		heading_ = std::atan2(dx, -dy);
	if (seconds <= 0.0f || countsForFullReach <= 0.0f)
		return;

	// Speed instead of distance, so the dot moves equally far at any frame rate.
	const float perCount = kReferenceFrameSeconds / seconds / countsForFullReach;
	const float scale = distance * perCount > 1.0f ? 1.0f / distance : perCount;
	const float follow = 1.0f - std::exp(-seconds / kDotFollowSeconds);
	x_ += (dx * scale - x_) * follow;
	y_ += (dy * scale - y_) * follow;
}

std::vector<Element> readElements(obs_data_array_t *entries)
{
	std::vector<Element> elements;
	const size_t count = obs_data_array_count(entries);
	elements.reserve(count);
	for (size_t i = 0; i < count; ++i) {
		obs_data_t *entry = obs_data_array_item(entries, i);
		const auto number = [entry](const char *name) { return static_cast<int>(obs_data_get_int(entry, name)); };
		const int kind = number("type");
		if (kind >= static_cast<int>(ElementKind::Picture) && kind <= static_cast<int>(ElementKind::MouseMovement)) {
			Element element;
			element.kind = static_cast<ElementKind>(kind);
			element.x = static_cast<float>(obs_data_get_double(entry, "x"));
			element.y = static_cast<float>(obs_data_get_double(entry, "y"));
			element.sheetX = number("u");
			element.sheetY = number("v");
			element.width = number("w");
			element.height = number("h");
			element.code = number("code");
			element.rightSide = number("side") == 1;
			element.reach = static_cast<float>(number("radius"));
			element.fill = fillFrom(number("direction"));
			element.triggerIsButton = obs_data_get_bool(entry, "triggerIsButton");
			element.pointsAtMovement = obs_data_get_bool(entry, "mouseArrow");
			elements.push_back(element);
		}
		obs_data_release(entry);
	}
	return elements;
}

Pieces piecesFor(const Element &element, const InputSnapshot &input, const MouseMotion &motion, uint64_t now)
{
	const GamepadState &pad = input.gamepad;
	Pieces pieces;
	switch (element.kind) {
	case ElementKind::Picture:
		pieces.add(normalPicture(element));
		break;
	case ElementKind::Key:
		pieces.add(pressable(element, isDown(input.keys, element.code)));
		break;
	case ElementKind::PadButton:
		pieces.add(pressable(element, isDown(pad.buttons, element.code)));
		break;
	case ElementKind::MouseButton:
		pieces.add(pressable(element, isDown(input.mouse, element.code)));
		break;
	case ElementKind::Wheel:
		addWheel(pieces, element, input, now);
		break;
	case ElementKind::Stick:
		pieces.add(stick(element, pad));
		break;
	case ElementKind::Trigger:
		addTrigger(pieces, element, pad);
		break;
	case ElementKind::PlayerNumber:
		addPlayerNumber(pieces, element, pad);
		break;
	case ElementKind::Dpad:
		pieces.add(besideNormal(element, dpadPicture(pad)));
		break;
	case ElementKind::MouseMovement:
		pieces.add(mouseMovement(element, motion));
		break;
	}
	return pieces;
}

void drawPieces(const Pieces &pieces, gs_effect_t *effect, gs_texture_t *image)
{
	gs_effect_set_texture_srgb(gs_effect_get_param_by_name(effect, "image"), image);
	for (size_t i = 0; i < pieces.count; ++i) {
		const Piece &piece = pieces.items[i];
		const float middleX = static_cast<float>(piece.width) / 2.0f;
		const float middleY = static_cast<float>(piece.height) / 2.0f;
		gs_matrix_push();
		gs_matrix_translate3f(piece.x + middleX, piece.y + middleY, 0.0f);
		gs_matrix_rotaa4f(0.0f, 0.0f, 1.0f, piece.turn);
		gs_matrix_translate3f(-middleX, -middleY, 0.0f);
		gs_draw_sprite_subregion(image, 0, static_cast<uint32_t>(piece.sheetX), static_cast<uint32_t>(piece.sheetY),
					 static_cast<uint32_t>(piece.width), static_cast<uint32_t>(piece.height));
		gs_matrix_pop();
	}
}

} // namespace clipforge::input_overlay
