-- VISE custom GUI & HUD example (Neon Dusk Telemetry).
-- Demonstrates BOTH:
--   1. A custom-styled floating menu window inside vise.ui.on_menu (neon-dusk palette,
--      checkbox, float/int sliders, buttons, separator, same_line).
--   2. An always-on screen-space HUD telemetry box inside vise.ui.on_hud (draw_rect,
--      draw_line, draw_text showing live game clock and player coordinates).
--
-- Threading pattern:
--   UI callbacks run on the DX12 render thread where vise.native.call is unavailable.
--   Read live native telemetry and apply queued UI actions inside vise.on_tick instead.

local show_hud = true
local show_crosshair = false
local hud_opacity = 0.85
local target_hour = 20

local pending_apply_clock = false
local pending_nudge_up = false

local clock_text = "00:00"
local pos_x = 0.0
local pos_y = 0.0
local pos_z = 0.0
local has_live_telemetry = false

vise.on_tick(function()
    if not vise.native.available() then
        return
    end

    if pending_apply_clock then
        pending_apply_clock = false
        local ok, err = pcall(vise.native.call, "CLOCK::SET_CLOCK_TIME", "i32,i32,i32,b->", target_hour, 0, 0, false)
        if ok then
            vise.log(string.format("custom_hud: clock set to %02d:00", target_hour))
        else
            vise.log("custom_hud: clock set failed (" .. tostring(err) .. ")")
        end
    end

    if pending_nudge_up then
        pending_nudge_up = false
        local ok_ped, ped = pcall(vise.native.call, "PLAYER::PLAYER_PED_ID", "->h")
        if ok_ped and vise.native.handle_valid(ped) then
            local ok_pos, x, y, z = pcall(vise.native.call, "ENTITY::GET_ENTITY_COORDS", "h,b->v3", ped, true)
            if ok_pos then
                pcall(
                    vise.native.call,
                    "ENTITY::SET_ENTITY_COORDS",
                    "h,v3,b,b,b,f32->",
                    ped,
                    x,
                    y,
                    z + 3.0,
                    false,
                    false,
                    false,
                    0.0
                )
                vise.log(string.format("custom_hud: nudged to (%.1f, %.1f, %.1f)", x, y, z + 3.0))
            end
        end
    end

    local ok_h, hours = pcall(vise.native.call, "CLOCK::GET_CLOCK_HOURS", "->i32")
    local ok_m, minutes = pcall(vise.native.call, "CLOCK::GET_CLOCK_MINUTES", "->i32")
    if ok_h and ok_m then
        clock_text = string.format("%02d:%02d", hours, minutes)
        has_live_telemetry = true
    end

    local ok_ped, ped = pcall(vise.native.call, "PLAYER::PLAYER_PED_ID", "->h")
    if ok_ped and vise.native.handle_valid(ped) then
        local ok_pos, x, y, z = pcall(vise.native.call, "ENTITY::GET_ENTITY_COORDS", "h,b->v3", ped, true)
        if ok_pos then
            pos_x = x
            pos_y = y
            pos_z = z
            has_live_telemetry = true
        end
    end
end)

vise.ui.on_menu(function()
    -- Custom neon-dusk palette applied to our standalone floating window.
    vise.ui.push_color("title_bg", 0.24, 0.08, 0.34, 0.96)
    vise.ui.push_color("border", 0.95, 0.28, 0.68, 0.85)
    vise.ui.push_color("text", 0.96, 0.93, 1.00, 1.00)
    vise.ui.push_color("button", 0.36, 0.12, 0.48, 0.92)
    vise.ui.push_color("button_hover", 0.92, 0.24, 0.62, 0.96)

    vise.ui.window("Neon Dusk Telemetry", function()
        vise.ui.text("Clock: " .. clock_text)
        vise.ui.text(string.format("Coords: %.2f, %.2f, %.2f", pos_x, pos_y, pos_z))
        vise.ui.separator()

        show_hud = vise.ui.checkbox("Show Telemetry HUD", show_hud)
        show_crosshair = vise.ui.checkbox("Show Center Crosshair", show_crosshair)
        hud_opacity = vise.ui.slider_float("HUD Opacity", hud_opacity, 0.20, 1.00)
        target_hour = vise.ui.slider_int("Clock Hour", target_hour, 0, 23)

        if vise.ui.button("Apply Clock") then
            pending_apply_clock = true
        end
        vise.ui.same_line()
        if vise.ui.button("Nudge +3m") then
            pending_nudge_up = true
        end
    end, {
        x = 48,
        y = 48,
        w = 320,
        h = 230,
        bg = { 0.08, 0.05, 0.14, 0.92 },
    })

    vise.ui.pop_color(5)
end)

vise.ui.on_hud(function()
    if show_hud then
        local x = 24
        local y = 24
        local w = 264
        local h = 74

        -- Translucent neon-dusk backdrop + magenta accent strip.
        vise.ui.draw_rect(x, y, w, h, 0.07, 0.05, 0.13, hud_opacity, 8.0)
        vise.ui.draw_rect(x, y, 4, h, 0.95, 0.28, 0.68, 0.95, 2.0)
        vise.ui.draw_line(x + 12, y + 26, x + w - 12, y + 26, 0.30, 0.85, 0.98, 0.45, 1.0)

        local header = if has_live_telemetry then "VISE TELEMETRY  " .. clock_text else "VISE TELEMETRY  OFFLINE"
        vise.ui.draw_text(x + 14, y + 7, header, 0.98, 0.56, 0.84, 1.0)
        vise.ui.draw_text(
            x + 14,
            y + 34,
            string.format("X %.2f   Y %.2f", pos_x, pos_y),
            0.94,
            0.96,
            1.00,
            1.0
        )
        vise.ui.draw_text(
            x + 14,
            y + 52,
            string.format("Z %.2f", pos_z),
            0.55,
            0.88,
            0.98,
            1.0
        )
    end

    if show_crosshair then
        local cx = 960
        local cy = 540
        vise.ui.draw_line(cx - 8, cy, cx + 8, cy, 0.30, 0.95, 0.85, 0.9, 1.5)
        vise.ui.draw_line(cx, cy - 8, cx, cy + 8, 0.30, 0.95, 0.85, 0.9, 1.5)
    end
end)
