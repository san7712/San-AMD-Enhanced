-- VISE Starter Pack: World Director
-- Real-time Weather, Time, Slow-Motion, and City Blackout controller with a live
-- vise.ui.* status overlay and director studio panel.
--
-- Controls:
--   F6         : Cycle Weather preset (Extra Sunny -> Clear -> Clouds -> Rain -> Thunder -> Foggy -> Blizzard -> Dynamic)
--   F8         : Advance Game Clock by +2 hours (hold Shift + F8 to freeze/unfreeze clock)
--   F10        : Cycle Slow-Motion time scale (1.00x -> 0.50x -> 0.25x -> 0.10x)
--   F11        : Toggle City Blackout (disables far/LOD artificial lights)
--   Home       : Trigger instant Lightning Flash
--   End        : Toggle World Director HUD overlay
--
-- Cross-script Event Bus contract:
--   Listens to "vise.mods.restore_all" -> restores dynamic weather, clock, 1.0x time, and lighting

local VK_SHIFT = 0x10
local VK_END = 0x23
local VK_HOME = 0x24
local VK_F6 = 0x75
local VK_F8 = 0x77
local VK_F10 = 0x79
local VK_F11 = 0x7A

local WEATHER_PRESETS = {
    { label = "Extra Sunny", key = "EXTRASUNNY" },
    { label = "Clear", key = "CLEAR" },
    { label = "Clouds", key = "CLOUDS" },
    { label = "Overcast", key = "OVERCAST" },
    { label = "Rain", key = "RAIN" },
    { label = "Thunder", key = "THUNDER" },
    { label = "Foggy", key = "FOGGY" },
    { label = "Blizzard", key = "BLIZZARD" },
    { label = "Dynamic", key = nil },
}

local TIME_SCALES = { 1.0, 0.5, 0.25, 0.1 }

local weather_index = 1
local weather_frozen = false
local transition_sec = 2.0
local puddle_override = -1.0
local wind_override = -1.0

local time_scale_index = 1
local time_scale = 1.0
local clock_paused = false
local blackout = false
local show_hud = true

-- Live telemetry sampled on script tick
local clock_hours = 12
local clock_minutes = 0
local live_rain = 0.0
local live_wind = 0.0
local has_telemetry = false

-- Queued UI actions (applied safely inside vise.on_tick)
local pending_weather_idx: number? = nil
local pending_weather_freeze_sync = false
local pending_clock_hour: number? = nil
local pending_clock_pause_sync = false
local pending_time_scale: number? = nil
local pending_blackout_sync = false
local pending_puddle_sync = false
local pending_wind_sync = false
local pending_lightning = false
local pending_restore = false

local key_down: { [number]: boolean } = {}

local function key_pressed(vk: number): boolean
    local down = vise.input.is_key_down(vk)
    local was_down = key_down[vk] == true
    key_down[vk] = down
    return down and not was_down
end

local function apply_weather(idx: number)
    weather_index = idx
    local preset = WEATHER_PRESETS[weather_index]
    if preset.key == nil then
        pcall(vise.native.call, "MISC::CLEAR_OVERRIDE_WEATHER", "->")
        pcall(vise.native.call, "MISC::CLEAR_WEATHER_TYPE_PERSIST", "->")
        pcall(vise.native.call, "MISC::_SET_WEATHER_TYPE_FROZEN", "b->", false)
        weather_frozen = false
        vise.log("world_director: weather -> Dynamic (overrides cleared)")
        return
    end

    local hash = vise.joaat(preset.key)
    local ok: boolean, err: any
    if transition_sec <= 0.0 then
        ok, err = pcall(
            vise.native.call,
            "MISC::SET_WEATHER_TYPE",
            "u32,b,b,b,f32,b,b->",
            hash,
            true,
            true,
            false,
            0.0,
            false,
            false
        )
    else
        ok, err = pcall(
            vise.native.call,
            "MISC::SET_WEATHER_TYPE",
            "u32,b,b,b,f32,b,b->",
            hash,
            false,
            false,
            true,
            transition_sec,
            false,
            false
        )
    end
    if ok then
        vise.log("world_director: weather -> " .. preset.label)
    else
        vise.log("world_director: weather failed (" .. tostring(err) .. ")")
    end
end

local function apply_clock(hour: number, minute: number)
    local h = hour % 24
    local m = minute % 60
    local ok, err = pcall(vise.native.call, "CLOCK::SET_CLOCK_TIME", "i32,i32,i32,b->", h, m, 0, false)
    if ok then
        clock_hours = h
        clock_minutes = m
        vise.log(string.format("world_director: clock -> %02d:%02d", h, m))
    else
        vise.log("world_director: clock failed (" .. tostring(err) .. ")")
    end
end

local function apply_time_scale(scale: number)
    -- Clamp to (0.0, 1.0] in GTA VI 1.0.2.1 to avoid the 0.0 g_TimeScaleLocked trap.
    local safe_scale = if scale < 0.01 then 0.01 elseif scale > 1.0 then 1.0 else scale
    local ok, err = pcall(vise.native.call, "MISC::SET_TIME_SCALE", "f32->", safe_scale)
    if ok then
        time_scale = safe_scale
        vise.log(string.format("world_director: time_scale -> %.2fx", safe_scale))
    else
        vise.log("world_director: time_scale failed (" .. tostring(err) .. ")")
    end
end

local function apply_blackout(enabled: boolean)
    local ok, err = pcall(vise.native.call, "GRAPHICS::DISABLE_LODLIGHTS", "b->", enabled)
    if ok then
        blackout = enabled
        vise.log("world_director: blackout -> " .. (if blackout then "ON" else "OFF"))
    else
        vise.log("world_director: blackout failed (" .. tostring(err) .. ")")
    end
end

local function restore_all(reason: string)
    weather_index = #WEATHER_PRESETS
    weather_frozen = false
    puddle_override = -1.0
    wind_override = -1.0
    time_scale_index = 1
    time_scale = 1.0
    clock_paused = false
    blackout = false
    pending_weather_idx = nil
    pending_weather_freeze_sync = false
    pending_clock_hour = nil
    pending_clock_pause_sync = false
    pending_time_scale = nil
    pending_blackout_sync = false
    pending_puddle_sync = false
    pending_wind_sync = false
    pending_lightning = false

    if vise.native.available() then
        pcall(vise.native.call, "MISC::CLEAR_OVERRIDE_WEATHER", "->")
        pcall(vise.native.call, "MISC::CLEAR_WEATHER_TYPE_PERSIST", "->")
        pcall(vise.native.call, "MISC::_SET_WEATHER_TYPE_FROZEN", "b->", false)
        pcall(vise.native.call, "MISC::_CLEAR_PUDDLE_LEVEL_OVERRIDE", "->")
        pcall(vise.native.call, "MISC::SET_WIND_SPEED", "f32->", -1.0)
        pcall(vise.native.call, "MISC::SET_TIME_SCALE", "f32->", 1.0)
        pcall(vise.native.call, "CLOCK::PAUSE_CLOCK", "b->", false)
        pcall(vise.native.call, "GRAPHICS::DISABLE_LODLIGHTS", "b->", false)
    end

    vise.log("world_director: restored default weather, clock, time scale, and lighting (" .. reason .. ")")
end

vise.events.on("vise.mods.restore_all", function()
    pending_restore = true
end)

if type(vise.on_unload) == "function" then
    pcall(vise.on_unload, function(reason: string?)
        pending_restore = false
        table.clear(key_down)
        restore_all(reason or "unload")
    end)
end

if not vise.native.available() then
    vise.log("world_director: loaded in offline mode (natives unavailable)")
else
    vise.log("world_director: ready (F6 Weather | F8 Time | F10 Slow-Mo | F11 Blackout)")
end

vise.on_tick(function()
    if pending_restore then
        pending_restore = false
        restore_all("restore_all")
    end

    if not vise.native.available() then
        return
    end

    -- Hotkey actions
    if key_pressed(VK_F6) then
        apply_weather((weather_index % #WEATHER_PRESETS) + 1)
    end

    if key_pressed(VK_F8) then
        if vise.input.is_key_down(VK_SHIFT) then
            clock_paused = not clock_paused
            pcall(vise.native.call, "CLOCK::PAUSE_CLOCK", "b->", clock_paused)
            vise.log("world_director: clock_paused -> " .. (if clock_paused then "ON" else "OFF"))
        else
            apply_clock(clock_hours + 2, clock_minutes)
        end
    end

    if key_pressed(VK_F10) then
        time_scale_index = (time_scale_index % #TIME_SCALES) + 1
        apply_time_scale(TIME_SCALES[time_scale_index])
    end

    if key_pressed(VK_F11) then
        apply_blackout(not blackout)
    end

    if key_pressed(VK_HOME) or pending_lightning then
        pending_lightning = false
        pcall(vise.native.call, "MISC::FORCE_LIGHTNING_FLASH", "->")
        vise.log("world_director: lightning flash")
    end

    if key_pressed(VK_END) then
        show_hud = not show_hud
    end

    -- Flush queued UI mutations
    if pending_weather_idx ~= nil then
        local idx = pending_weather_idx
        pending_weather_idx = nil
        apply_weather(idx)
    end

    if pending_weather_freeze_sync then
        pending_weather_freeze_sync = false
        pcall(vise.native.call, "MISC::_SET_WEATHER_TYPE_FROZEN", "b->", weather_frozen)
    end

    if pending_clock_hour ~= nil then
        local h = pending_clock_hour
        pending_clock_hour = nil
        apply_clock(h, 0)
    end

    if pending_clock_pause_sync then
        pending_clock_pause_sync = false
        pcall(vise.native.call, "CLOCK::PAUSE_CLOCK", "b->", clock_paused)
    end

    if pending_time_scale ~= nil then
        local s = pending_time_scale
        pending_time_scale = nil
        apply_time_scale(s)
    end

    if pending_blackout_sync then
        pending_blackout_sync = false
        apply_blackout(blackout)
    end

    if pending_puddle_sync then
        pending_puddle_sync = false
        if puddle_override < 0.0 then
            pcall(vise.native.call, "MISC::_CLEAR_PUDDLE_LEVEL_OVERRIDE", "->")
        else
            pcall(vise.native.call, "MISC::_SET_PUDDLE_LEVEL_OVERRIDE", "f32->", puddle_override)
        end
    end

    if pending_wind_sync then
        pending_wind_sync = false
        pcall(vise.native.call, "MISC::SET_WIND_SPEED", "f32->", wind_override)
    end

    -- Sample live world telemetry
    local ok_h, h = pcall(vise.native.call, "CLOCK::GET_CLOCK_HOURS", "->i32")
    local ok_m, m = pcall(vise.native.call, "CLOCK::GET_CLOCK_MINUTES", "->i32")
    if ok_h and ok_m then
        clock_hours = h
        clock_minutes = m
        has_telemetry = true
    end

    local ok_r, r = pcall(vise.native.call, "MISC::GET_RAIN_LEVEL", "->f32")
    if ok_r then
        live_rain = r
    end

    local ok_w, w = pcall(vise.native.call, "MISC::GET_WIND_SPEED", "->f32")
    if ok_w then
        live_wind = w
    end
end)

vise.ui.on_menu(function()
    vise.ui.push_color("title_bg", 0.24, 0.14, 0.06, 0.96)
    vise.ui.push_color("border", 0.98, 0.68, 0.22, 0.85)
    vise.ui.push_color("button", 0.34, 0.20, 0.08, 0.92)
    vise.ui.push_color("button_hover", 0.94, 0.56, 0.16, 0.96)

    vise.ui.window("World Director", function()
        vise.ui.text(
            string.format(
                "Clock: %02d:%02d%s  |  Weather: %s",
                clock_hours,
                clock_minutes,
                if clock_paused then " [PAUSED]" else "",
                WEATHER_PRESETS[weather_index].label
            )
        )
        vise.ui.text(string.format("Rain: %.2f  |  Wind: %.1f m/s  |  Scale: %.2fx", live_rain, live_wind, time_scale))
        vise.ui.separator()

        -- Time presets
        if vise.ui.button("Dawn 06:00") then
            pending_clock_hour = 6
        end
        vise.ui.same_line()
        if vise.ui.button("Noon 12:00") then
            pending_clock_hour = 12
        end
        vise.ui.same_line()
        if vise.ui.button("Sunset 19:00") then
            pending_clock_hour = 19
        end
        vise.ui.same_line()
        if vise.ui.button("Night 23:00") then
            pending_clock_hour = 23
        end

        -- Weather quick buttons
        if vise.ui.button("Sunny") then
            pending_weather_idx = 1
        end
        vise.ui.same_line()
        if vise.ui.button("Rain") then
            pending_weather_idx = 5
        end
        vise.ui.same_line()
        if vise.ui.button("Thunder") then
            pending_weather_idx = 6
        end
        vise.ui.same_line()
        if vise.ui.button("Foggy") then
            pending_weather_idx = 7
        end
        vise.ui.same_line()
        if vise.ui.button("Lightning") then
            pending_lightning = true
        end

        local next_scale, scale_changed = vise.ui.slider_float("Time Scale", time_scale, 0.10, 1.00)
        if scale_changed then
            pending_time_scale = next_scale
        end

        local next_puddle, puddle_changed = vise.ui.slider_float("Puddle Override (-1 auto)", puddle_override, -1.0, 1.0)
        if puddle_changed then
            puddle_override = next_puddle
            pending_puddle_sync = true
        end

        local next_wind, wind_changed = vise.ui.slider_float("Wind Floor m/s (-1 auto)", wind_override, -1.0, 20.0)
        if wind_changed then
            wind_override = next_wind
            pending_wind_sync = true
        end

        local next_pause, pause_changed = vise.ui.checkbox("Freeze Clock (Shift+F8)", clock_paused)
        if pause_changed then
            clock_paused = next_pause
            pending_clock_pause_sync = true
        end

        local next_wf, wf_changed = vise.ui.checkbox("Freeze Weather", weather_frozen)
        if wf_changed then
            weather_frozen = next_wf
            pending_weather_freeze_sync = true
        end

        local next_bo, bo_changed = vise.ui.checkbox("City Blackout (F11)", blackout)
        if bo_changed then
            blackout = next_bo
            pending_blackout_sync = true
        end

        show_hud = vise.ui.checkbox("Show Status Overlay (End)", show_hud)
    end, {
        x = 52,
        y = 342,
        w = 390,
        h = 340,
        bg = { 0.10, 0.07, 0.04, 0.92 },
    })

    vise.ui.pop_color(4)
end)

vise.ui.on_hud(function()
    if not show_hud then
        return
    end

    local x = 24
    local y = 282
    local w = 312
    local h = 72

    vise.ui.draw_rect(x, y, w, h, 0.08, 0.06, 0.04, 0.82, 8.0)
    vise.ui.draw_rect(x, y, 4, h, 0.98, 0.68, 0.22, 0.96, 2.0)
    vise.ui.draw_line(x + 12, y + 26, x + w - 12, y + 26, 0.98, 0.68, 0.22, 0.40, 1.0)

    local header = if has_telemetry
        then string.format("WORLD DIRECTOR  |  %02d:%02d%s", clock_hours, clock_minutes, if clock_paused then " *" else "")
        else "WORLD DIRECTOR  |  OFFLINE"
    vise.ui.draw_text(x + 14, y + 7, header, 1.00, 0.78, 0.36, 1.0)
    vise.ui.draw_text(
        x + 14,
        y + 32,
        string.format(
            "%s  |  %.2fx  |  Blackout %s",
            WEATHER_PRESETS[weather_index].label,
            time_scale,
            if blackout then "ON" else "OFF"
        ),
        0.95,
        0.96,
        0.98,
        1.0
    )
    vise.ui.draw_text(
        x + 14,
        y + 51,
        "F6 Weather | F8 +2h | F10 SlowMo | F11 Blackout",
        0.78,
        0.74,
        0.68,
        0.92
    )
end)
