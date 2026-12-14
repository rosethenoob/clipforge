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

#include "overlay_elements.hpp"

#include <SDL3/SDL_gamepad.h> // button and axis numbers only
#include <util/platform.h>

#include <algorithm>
#include <cmath>

namespace clipforge::input_overlay {

namespace {

// Gap between the pictures of one element in the preset image.
constexpr int kSpriteGap = 3;
constexpr uint64_t kWheelShownNs = 150'000'000;
constexpr float kTriggerPressed = 0.1f;
constexpr float kPi = 3.14159265f;
constexpr float kReferenceFrameSeconds = 1.0f / 60.0f;
// How fast the mouse dot follows, as the share covered per 1/60 s. Raw mouse
// movement jumps around from frame to frame and looks like flicker without it.
constexpr float kDotFollow = 0.35f;
constexpr float kArrowMinimumCounts = 2.0f;

void drawPart(gs_texture_t *texture, const gs_rect &sprite)
{
	gs_draw_sprite_subregion(texture, 0, static_cast<uint32_t>(sprite.x), static_cast<uint32_t>(sprite.y),
				 static_cast<uint32_t>(sprite.cx), static_cast<uint32_t>(sprite.cy));
}

void drawSprite(gs_effect_t *effect, gs_texture_t *texture, const gs_rect &sprite, float x, float y)
{
	if (sprite.cx <= 0 || sprite.cy <= 0)
		return;
	gs_effect_set_texture_srgb(gs_effect_get_param_by_name(effect, "image"), texture);
	gs_matrix_push();
	gs_matrix_translate3f(x, y, 0.0f);
	drawPart(texture, sprite);
	gs_matrix_pop();
}

void drawRotated(gs_effect_t *effect, gs_texture_t *texture, const gs_rect &sprite, float x, float y, float angle)
{
	const float halfWidth = static_cast<float>(sprite.cx) / 2.0f;
	const float halfHeight = static_cast<float>(sprite.cy) / 2.0f;
	gs_effect_set_texture_srgb(gs_effect_get_param_by_name(effect, "image"), texture);
	gs_matrix_push();
	// Same turning point as the original plugin, so presets line up.
	gs_matrix_translate3f(x - halfWidth, y + halfHeight, 0.0f);
	gs_matrix_rotaa4f(0.0f, 0.0f, 1.0f, angle);
	gs_matrix_translate3f(-halfWidth, -halfHeight, 0.0f);
	drawPart(texture, sprite);
	gs_matrix_pop();
}

gs_rect below(gs_rect sprite)
{
	sprite.y += sprite.cy + kSpriteGap;
	return sprite;
}

gs_rect toTheRight(gs_rect sprite, int steps)
{
	sprite.x += steps * (sprite.cx + kSpriteGap);
	return sprite;
}

// 0 = centered, otherwise the picture's place to the right of the first one.
int dpadPicture(const GamepadState &pad)
{
	const bool up = pad.buttons[SDL_GAMEPAD_BUTTON_DPAD_UP];
	const bool down = pad.buttons[SDL_GAMEPAD_BUTTON_DPAD_DOWN];
	const bool left = pad.buttons[SDL_GAMEPAD_BUTTON_DPAD_LEFT];
	const bool right = pad.buttons[SDL_GAMEPAD_BUTTON_DPAD_RIGHT];
	if (up)
		return left ? 5 : (right ? 6 : 3);
	if (down)
		return left ? 7 : (right ? 8 : 4);
	if (right)
		return 2;
	return left ? 1 : 0;
}

void drawTrigger(const Element &element, gs_effect_t *effect, gs_texture_t *texture, const GamepadState &pad)
{
	const auto axis = element.rightSide ? SDL_GAMEPAD_AXIS_RIGHT_TRIGGER : SDL_GAMEPAD_AXIS_LEFT_TRIGGER;
	const float progress = std::clamp(pad.axes[axis], 0.0f, 1.0f);
	const gs_rect pressed = below(element.sprite);
	float x = element.position.x;
	float y = element.position.y;
	if (element.triggerIsButton) {
		drawSprite(effect, texture, progress >= kTriggerPressed ? pressed : element.sprite, x, y);
		return;
	}

	drawSprite(effect, texture, element.sprite, x, y);
	gs_rect filled = pressed;
	const int width = static_cast<int>(static_cast<float>(pressed.cx) * progress);
	const int height = static_cast<int>(static_cast<float>(pressed.cy) * progress);
	switch (element.direction) {
	case FillDirection::Up:
		filled.cy = height;
		filled.y += pressed.cy - height;
		y += static_cast<float>(pressed.cy - height);
		break;
	case FillDirection::Down:
		filled.cy = height;
		break;
	case FillDirection::Left:
		filled.cx = width;
		filled.x += pressed.cx - width;
		x += static_cast<float>(pressed.cx - width);
		break;
	case FillDirection::Right:
		filled.cx = width;
		break;
	case FillDirection::None:
		return;
	}
	drawSprite(effect, texture, filled, x, y);
}

void drawWheel(const Element &element, gs_effect_t *effect, gs_texture_t *texture, const InputSnapshot &input)
{
	const float x = element.position.x;
	const float y = element.position.y;
	drawSprite(effect, texture, input.mouse[3] ? toTheRight(element.sprite, 1) : element.sprite, x, y);
	if (input.wheelTimeNs && os_gettime_ns() - input.wheelTimeNs < kWheelShownNs)
		drawSprite(effect, texture, toTheRight(element.sprite, input.wheelDirection > 0 ? 2 : 3), x, y);
}

// Layout files can hold codes this build doesn't know. Those never light up.
template<size_t Count> bool isDown(const std::array<bool, Count> &buttons, size_t code)
{
	return code < Count && buttons[code];
}

int numberOf(obs_data_t *item, const char *name)
{
	return static_cast<int>(obs_data_get_int(item, name));
}

} // namespace

std::vector<Element> parseElements(obs_data_array_t *elements)
{
	std::vector<Element> result;
	const size_t count = obs_data_array_count(elements);
	result.reserve(count);
	for (size_t i = 0; i < count; ++i) {
		OBSDataAutoRelease item = obs_data_array_item(elements, i);
		const int type = numberOf(item, "type");
		if (type < 0 || type > static_cast<int>(ElementType::MouseMovement))
			continue;
		Element element;
		element.type = static_cast<ElementType>(type);
		vec2_set(&element.position, static_cast<float>(obs_data_get_double(item, "x")),
			 static_cast<float>(obs_data_get_double(item, "y")));
		element.sprite = {numberOf(item, "u"), numberOf(item, "v"), numberOf(item, "w"), numberOf(item, "h")};
		element.code = static_cast<size_t>(std::max(0, numberOf(item, "code")));
		element.rightSide = numberOf(item, "side") == 1;
		element.radius = static_cast<float>(numberOf(item, "radius"));
		element.direction = static_cast<FillDirection>(std::clamp(numberOf(item, "direction"), 0, 4));
		element.triggerIsButton = obs_data_get_bool(item, "triggerIsButton");
		element.mouseArrow = obs_data_get_bool(item, "mouseArrow");
		result.push_back(element);
	}
	return result;
}

void MouseMotion::update(const InputSnapshot &input, float seconds, float countsForFullOffset)
{
	if (!started) {
		started = true;
		lastX = input.mouseX;
		lastY = input.mouseY;
	}
	const auto dx = static_cast<float>(input.mouseX - lastX);
	const auto dy = static_cast<float>(input.mouseY - lastY);
	lastX = input.mouseX;
	lastY = input.mouseY;

	// Normalized to 1/60 s so the dot moves the same at 30 and 120 FPS.
	const float frames = std::max(seconds / kReferenceFrameSeconds, 0.01f);
	const float follow = 1.0f - std::pow(1.0f - kDotFollow, frames);
	const float targetX = std::clamp(dx / frames / countsForFullOffset, -1.0f, 1.0f);
	const float targetY = std::clamp(dy / frames / countsForFullOffset, -1.0f, 1.0f);
	offsetX += (targetX - offsetX) * follow;
	offsetY += (targetY - offsetY) * follow;
	// Tiny movements have no clear direction and would make the arrow twitch.
	if (std::hypot(dx, dy) >= kArrowMinimumCounts)
		angle = kPi / 2.0f + std::atan2(dy, dx);
}

void drawElement(const Element &element, gs_effect_t *effect, gs_texture_t *texture, const InputSnapshot &input,
		 const MouseMotion &motion)
{
	const float x = element.position.x;
	const float y = element.position.y;
	const GamepadState &pad = input.gamepad;
	const auto drawPressable = [&](bool pressed) {
		drawSprite(effect, texture, pressed ? below(element.sprite) : element.sprite, x, y);
	};

	switch (element.type) {
	case ElementType::Texture:
		drawSprite(effect, texture, element.sprite, x, y);
		break;
	case ElementType::Key:
		drawPressable(isDown(input.keys, element.code));
		break;
	case ElementType::GamepadButton:
		drawPressable(isDown(pad.buttons, element.code));
		break;
	case ElementType::MouseButton:
		drawPressable(isDown(input.mouse, element.code));
		break;
	case ElementType::MouseWheel:
		drawWheel(element, effect, texture, input);
		break;
	case ElementType::AnalogStick: {
		const float axisX = pad.axes[element.rightSide ? SDL_GAMEPAD_AXIS_RIGHTX : SDL_GAMEPAD_AXIS_LEFTX];
		const float axisY = pad.axes[element.rightSide ? SDL_GAMEPAD_AXIS_RIGHTY : SDL_GAMEPAD_AXIS_LEFTY];
		const bool pressed =
			pad.buttons[element.rightSide ? SDL_GAMEPAD_BUTTON_RIGHT_STICK : SDL_GAMEPAD_BUTTON_LEFT_STICK];
		drawSprite(effect, texture, pressed ? below(element.sprite) : element.sprite, x + axisX * element.radius,
			   y + axisY * element.radius);
		break;
	}
	case ElementType::Trigger:
		drawTrigger(element, effect, texture, pad);
		break;
	case ElementType::GamepadId:
		// The pictures to the right are players 1 to 3, then the pressed middle button.
		if (!pad.connected)
			break;
		if (pad.buttons[SDL_GAMEPAD_BUTTON_GUIDE])
			drawSprite(effect, texture, toTheRight(element.sprite, 4), x, y);
		drawSprite(effect, texture, toTheRight(element.sprite, 1 + std::min(pad.playerIndex, 2)), x, y);
		break;
	case ElementType::Dpad:
		drawSprite(effect, texture, toTheRight(element.sprite, dpadPicture(pad)), x, y);
		break;
	case ElementType::MouseMovement:
		if (element.mouseArrow)
			drawRotated(effect, texture, element.sprite, x, y, motion.angle);
		else
			drawSprite(effect, texture, element.sprite, x + motion.offsetX * element.radius,
				   y + motion.offsetY * element.radius);
		break;
	}
}

} // namespace clipforge::input_overlay
