#include "overlay_source.hpp"

#include <util/base.h>
#include <util/platform.h>

namespace clipforge::input_overlay {

namespace {

// The picture is premultiplied, so opacity scales all four channels.
constexpr const char *kOpacityEffect = R"(
uniform float4x4 ViewProj;
uniform texture2d image;
uniform float opacity;

sampler_state pixelSampler {
	Filter   = Point;
	AddressU = Clamp;
	AddressV = Clamp;
};

struct VertData {
	float4 pos : POSITION;
	float2 uv  : TEXCOORD0;
};

VertData VSDefault(VertData v_in)
{
	VertData vert_out;
	vert_out.pos = mul(float4(v_in.pos.xyz, 1.0), ViewProj);
	vert_out.uv = v_in.uv;
	return vert_out;
}

float4 PSOpacity(VertData v_in) : TARGET
{
	return image.Sample(pixelSampler, v_in.uv) * opacity;
}

technique Draw
{
	pass
	{
		vertex_shader = VSDefault(v_in);
		pixel_shader  = PSOpacity(v_in);
	}
}
)";

class OverlaySource {
public:
	~OverlaySource()
	{
		obs_enter_graphics();
		gs_texrender_destroy(composed_);
		gs_effect_destroy(opacityEffect_);
		obs_leave_graphics();
	}

	void setContent(std::shared_ptr<const OverlayPicture> picture, const OverlayLook &look)
	{
		// `picture` takes the old one out and is released after the lock:
		// freeing a texture waits for the graphics lock, which the render
		// thread holds while it wants this mutex.
		std::lock_guard lock(mutex_);
		picture_.swap(picture);
		look_ = look;
	}

	uint32_t width()
	{
		const auto picture = current();
		return picture ? picture->width() : 0;
	}

	uint32_t height()
	{
		const auto picture = current();
		return picture ? picture->height() : 0;
	}

	void tick(float seconds)
	{
		OverlayLook look;
		{
			std::lock_guard lock(mutex_);
			look = look_;
		}
		InputHub &hub = InputHub::instance();
		visible_ = look.always || hub.gameActive();
		if (!visible_)
			return;
		opacity_ = look.opacity;
		// "Only in games" also means not reacting while the player is on the
		// desktop, even if another overlay is set to "Always".
		if (look.always || hub.gameFocused()) {
			input_ = hub.snapshot(look.padMode, look.controller);
			motion_.update(input_, seconds, look.mouseCounts);
		} else {
			input_ = InputSnapshot{};
			motion_ = MouseMotion{};
		}
	}

	// Blends in linear light, like every OBS source. In plain sRGB values,
	// soft edges and faded overlays come out too dark.
	void render()
	{
		const auto picture = current();
		if (!visible_ || !picture || !picture->loaded() || opacity_ <= 0.0f)
			return;
		const bool previous = gs_framebuffer_srgb_enabled();
		gs_enable_framebuffer_srgb(true);
		draw(*picture);
		gs_enable_framebuffer_srgb(previous);
	}

private:
	void draw(const OverlayPicture &picture)
	{
		if (opacity_ >= 1.0f) {
			drawElements(picture);
			return;
		}
		// Elements overlap (keys on a background, a cap on a stick). Fading
		// them one by one would let the lower ones show through, so the whole
		// overlay is put together first and faded as one picture.
		if (!composed_)
			composed_ = gs_texrender_create(GS_RGBA, GS_ZS_NONE);
		if (!opacityEffect_)
			opacityEffect_ = gs_effect_create(kOpacityEffect, "clipforge opacity", nullptr);
		gs_texrender_reset(composed_);
		if (!opacityEffect_ || !gs_texrender_begin(composed_, picture.width(), picture.height()))
			return;
		vec4 transparent{};
		gs_clear(GS_CLEAR_COLOR, &transparent, 0.0f, 0);
		gs_ortho(0.0f, static_cast<float>(picture.width()), 0.0f, static_cast<float>(picture.height()), -100.0f,
			 100.0f);
		drawElements(picture);
		gs_texrender_end(composed_);

		gs_texture_t *texture = gs_texrender_get_texture(composed_);
		gs_effect_set_texture_srgb(gs_effect_get_param_by_name(opacityEffect_, "image"), texture);
		gs_effect_set_float(gs_effect_get_param_by_name(opacityEffect_, "opacity"), opacity_);
		gs_blend_state_push();
		gs_enable_blending(true);
		gs_blend_function(GS_BLEND_ONE, GS_BLEND_INVSRCALPHA);
		while (gs_effect_loop(opacityEffect_, "Draw"))
			gs_draw_sprite(texture, 0, 0, 0);
		gs_blend_state_pop();
	}

	std::shared_ptr<const OverlayPicture> current()
	{
		std::lock_guard lock(mutex_);
		return picture_;
	}

	void drawElements(const OverlayPicture &picture)
	{
		const uint64_t now = os_gettime_ns();
		gs_effect_t *effect = obs_get_base_effect(OBS_EFFECT_DEFAULT);
		gs_blend_state_push();
		gs_enable_blending(true);
		gs_blend_function(GS_BLEND_ONE, GS_BLEND_INVSRCALPHA); // premultiplied image
		while (gs_effect_loop(effect, "Draw")) {
			for (const Element &element : picture.elements())
				drawPieces(piecesFor(element, input_, motion_, now), effect, picture.texture());
		}
		gs_blend_state_pop();
	}

	std::mutex mutex_; // guards picture_ and look_
	std::shared_ptr<const OverlayPicture> picture_;
	OverlayLook look_;

	// Render thread only.
	bool visible_ = false;
	float opacity_ = 1.0f;
	InputSnapshot input_{};
	MouseMotion motion_{};
	gs_texrender_t *composed_ = nullptr;
	gs_effect_t *opacityEffect_ = nullptr;
};

} // namespace

OverlayPicture::OverlayPicture(const std::string &imagePath, uint32_t width, uint32_t height,
			       std::vector<Element> elements)
	: width_(width),
	  height_(height),
	  elements_(std::move(elements))
{
	gs_image_file_ex_init(&image_, imagePath.c_str(), GS_IMAGE_ALPHA_PREMULTIPLY_SRGB);
	obs_enter_graphics();
	gs_image_file_ex_init_texture(&image_);
	obs_leave_graphics();
}

OverlayPicture::~OverlayPicture()
{
	obs_enter_graphics();
	gs_image_file_ex_free(&image_);
	obs_leave_graphics();
}

void registerSource()
{
	obs_source_info info{};
	info.id = kSourceId;
	info.type = OBS_SOURCE_TYPE_INPUT;
	info.output_flags = OBS_SOURCE_VIDEO | OBS_SOURCE_CUSTOM_DRAW | OBS_SOURCE_SRGB;
	info.get_name = [](void *) { return "ClipForge Input Overlay"; };
	info.create = [](obs_data_t *, obs_source_t *) -> void * { return new OverlaySource; };
	info.destroy = [](void *data) { delete static_cast<OverlaySource *>(data); };
	info.get_width = [](void *data) { return static_cast<OverlaySource *>(data)->width(); };
	info.get_height = [](void *data) { return static_cast<OverlaySource *>(data)->height(); };
	info.video_tick = [](void *data, float seconds) { static_cast<OverlaySource *>(data)->tick(seconds); };
	info.video_render = [](void *data, gs_effect_t *) { static_cast<OverlaySource *>(data)->render(); };
	obs_register_source(&info);
}

void setContent(obs_source_t *source, std::shared_ptr<const OverlayPicture> picture, const OverlayLook &look)
{
	if (auto *overlay = static_cast<OverlaySource *>(obs_obj_get_data(source)))
		overlay->setContent(std::move(picture), look);
}

} // namespace clipforge::input_overlay
