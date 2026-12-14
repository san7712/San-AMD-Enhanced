-- VISE Showcase Mod: Vice Coast Storm & Ocean Wave Director
-- Smoothly cycles Leonida weather across Sunny, Clouds, Rain, Thunder, and Hurricane
-- using binary-verified GTA VI 1.0.2.1 MISC::SET_CURR_WEATHER_STATE (0x5E2192A205C1C357),
-- coupling ocean wave height via WATER::_OVERRIDE_OCEAN_BEAUFORT_SCALE (0..12),
-- MISC::_SET_PUDDLE_LEVEL_OVERRIDE, MISC::SET_WIND_SPEED (minimum floor), and
-- periodic MISC::FORCE_LIGHTNING_FLASH. (Note: MISC::SET_RAIN is orphaned/write-only
-- in 1.0.2.1; precipitation is driven directly by the weather state & cloud sim.)
-- Features clean world restore on disable/reset/unload and cross-script vise.events integration.
--
-- Controls:
--   . (PERIOD) : Advance to next storm stage (Sunny -> Clouds -> Rain -> Thunder -> Hurricane)
--   , (COMMA)  : Step to previous storm stage
--   / (SLASH)  : Toggle Auto-Cycle Storm Front progression ON / OFF
--   = (EQUALS) : Trigger instant Lightning Flash
--   - (MINUS)  : Clean Restore natural weather & ocean waves (resets all overrides)
--
-- Cross-script Event Bus contract:
--   Emits      "storm_director:stage_changed" -> { index, name, beaufort, rain, wind, auto_cycle }
--   Emits      "vise.telemetry.event"         -> { source, kind, detail, x, y, z }
--   Listens to "storm_director:set_stage"     -> number (1..5) or string stage name or { index?, name? }
--   Listens to "storm_director:lightning"     -> triggers an immediate lightning flash
--   Listens to "storm_director:restore"       -> restores natural weather & ocean overrides
--   Listens to "vise.mods.restore_all"        -> restores natural weather & ocean overrides
--   Listens to "leonida_tour:arrived"         -> optional coastal swell boost at Vice Keys / South Coast

type StormStage = {
    name: string,
    weather_key: string,
    beaufort: number,
    rain: number,
    wind: number,
    lightning_interval_s: number, -- 0 means disabled
    barometer_hpa: number,
}

local STAGES: { StormStage } = {
    {
        name = "Sunny",
        weather_key = "sunny",
        beaufort = 1,
        rain = 0.0,
        wind = 2.0,
        lightning_interval_s = 0.0,
        barometer_hpa = 1018,
    },
    {
        name = "Clouds",
        weather_key = "clouds",
        beaufort = 3,
        rain = 0.0,
        wind = 5.5,
        lightning_interval_s = 0.0,
        barometer_hpa = 1011,
    },
    {
        name = "Rain",
        weather_key = "rain",
        beaufort = 6,
        rain = 0.55,
        wind = 11.0,
        lightning_interval_s = 0.0,
        barometer_hpa = 1002,
    },
    {
        name = "Thunder",
        weather_key = "thunder",
        beaufort = 9,
        rain = 0.85,
        wind = 18.0,
        lightning_interval_s = 6.5,
        barometer_hpa = 988,
    },
    {
        name = "Hurricane",
        weather_key = "hurricane",
        beaufort = 12,
        rain = 1.0,
        wind = 28.0,
        lightning_interval_s = 2.8,
        barometer_hpa = 952,
    },
}

local function clamp(v: number, lo: number, hi: number): number
    if v < lo then
        return lo
    end
    if v > hi then
        return hi
    end
    return v
end

local function lerp(a: number, b: number, t: number): number
    return a + (b - a) * t
end

local function load_bool(key: string, fallback: boolean): boolean
    local v = vise.storage.get(key)
    if type(v) == "boolean" then
        return v
    end
    return fallback
end

local function load_number(key: string, fallback: number, lo: number, hi: number): number
    local v = vise.storage.get(key)
    if type(v) == "number" then
        return clamp(v, lo, hi)
    end
    return fallback
end

-- Persistent state
local director_active = load_bool("director_active", false)
local target_stage = math.floor(load_number("stage_index", 1, 1, #STAGES))
local auto_cycle = load_bool("auto_cycle", false)
local transition_sec = load_number("transition_sec", 8.0, 1.0, 30.0)
local stage_hold_sec = load_number("stage_hold_sec", 20.0, 5.0, 120.0)
local lightning_enabled = load_bool("lightning_enabled", true)
local react_to_tour = load_bool("react_to_tour", true)
local show_hud = load_bool("show_hud", true)
local override_dirty = load_bool("override_dirty", false)

-- Live simulation state
local from_stage = target_stage
local blend_progress = 1.0
local cur_beaufort = STAGES[target_stage].beaufort
local cur_rain = STAGES[target_stage].rain
local cur_wind = STAGES[target_stage].wind
local last_applied_beaufort = -1
local hold_timer_s = 0.0
local lightning_timer_s = 0.0
local lightning_count = 0
local storm_cycle_dir = 1
local total_elapsed_s = 0.0
local needs_initial_sync = director_active
local status_line = if director_active then ("Active: " .. STAGES[target_stage].name) else "Natural Weather (Press . to start)"

-- Queued UI / event requests
local pending_stage_index: number? = nil
local pending_lightning = false
local pending_restore = false
local pending_save = false

local function save_config()
    vise.storage.set("director_active", director_active)
    vise.storage.set("stage_index", target_stage)
    vise.storage.set("auto_cycle", auto_cycle)
    vise.storage.set("transition_sec", transition_sec)
    vise.storage.set("stage_hold_sec", stage_hold_sec)
    vise.storage.set("lightning_enabled", lightning_enabled)
    vise.storage.set("react_to_tour", react_to_tour)
    vise.storage.set("show_hud", show_hud)
    vise.storage.set("override_dirty", override_dirty)
end

local function emit_stage_event(kind: string, detail: string)
    local st = STAGES[target_stage]
    vise.events.emit("storm_director:stage_changed", {
        index = target_stage,
        name = st.name,
        beaufort = cur_beaufort,
        rain = cur_rain,
        wind = cur_wind,
        auto_cycle = auto_cycle,
        active = director_active,
    })
    vise.events.emit("vise.telemetry.event", {
        source = "storm_director",
        kind = kind,
        detail = detail,
        x = 0.0,
        y = 0.0,
        z = 0.0,
    })
end

local function wrap_stage(idx: number): number
    return ((math.floor(idx) - 1) % #STAGES) + 1
end

local function begin_stage_transition(next_idx: number, source_note: string?)
    local clamped_idx = wrap_stage(next_idx)
    if not director_active then
        from_stage = clamped_idx
        target_stage = clamped_idx
        blend_progress = 1.0
    else
        from_stage = target_stage
        target_stage = clamped_idx
        blend_progress = if from_stage == target_stage then 1.0 else 0.0
    end
    director_active = true
    override_dirty = true
    hold_timer_s = 0.0
    lightning_timer_s = 0.0
    needs_initial_sync = true
    save_config()

    local st = STAGES[target_stage]
    status_line = if source_note ~= nil then (st.name .. " (" .. source_note .. ")") else ("Transition -> " .. st.name)
    emit_stage_event("stage", st.name .. " | B" .. tostring(st.beaufort))
    vise.log(
        string.format(
            "storm_director: stage -> %s (Beaufort %d, rain %.2f, wind %.1f)",
            st.name,
            st.beaufort,
            st.rain,
            st.wind
        )
    )
end

local function apply_blended_storm_state()
    local a = STAGES[from_stage]
    local b = STAGES[target_stage]
    local t = clamp(blend_progress, 0.0, 1.0)

    local prev_hash = vise.joaat(a.weather_key)
    local next_hash = vise.joaat(b.weather_key)
    -- GTA VI 1.0.2.1 MISC::SET_CURR_WEATHER_STATE (0x5E2192A205C1C357): (prevHash, nextHash, blend, frozen)
    pcall(vise.native.call, "MISC::SET_CURR_WEATHER_STATE", "u32,u32,f32,b->", prev_hash, next_hash, t, true)

    local beaufort_f = lerp(a.beaufort, b.beaufort, t)
    local beaufort_i = math.floor(clamp(beaufort_f + 0.5, 0.0, 12.0))
    cur_beaufort = beaufort_i
    if beaufort_i ~= last_applied_beaufort then
        pcall(vise.native.call, "WATER::_OVERRIDE_OCEAN_BEAUFORT_SCALE", "i32,b->", beaufort_i, true)
        last_applied_beaufort = beaufort_i
    end

    cur_rain = lerp(a.rain, b.rain, t)
    cur_wind = lerp(a.wind, b.wind, t)
    -- Rain in 1.0.2.1 is driven by weather state + volumetric clouds (SET_RAIN is orphaned/write-only);
    -- couple surface puddle accumulation cleanly via _SET_PUDDLE_LEVEL_OVERRIDE.
    pcall(vise.native.call, "MISC::_SET_PUDDLE_LEVEL_OVERRIDE", "f32->", cur_rain)
    pcall(vise.native.call, "MISC::SET_WIND_SPEED", "f32->", cur_wind)
end

local function restore_natural_world(reason: string)
    director_active = false
    auto_cycle = false
    override_dirty = false
    last_applied_beaufort = -1
    blend_progress = 1.0
    hold_timer_s = 0.0
    lightning_timer_s = 0.0
    needs_initial_sync = false

    if vise.native.available() then
        pcall(vise.native.call, "MISC::CLEAR_OVERRIDE_WEATHER", "->")
        pcall(vise.native.call, "MISC::CLEAR_WEATHER_TYPE_PERSIST", "->")
        pcall(vise.native.call, "MISC::_SET_WEATHER_TYPE_FROZEN", "b->", false)
        pcall(vise.native.call, "WATER::_OVERRIDE_OCEAN_BEAUFORT_SCALE", "i32,b->", -1, false)
        pcall(vise.native.call, "WATER::SET_CALMED_WAVE_HEIGHT_SCALER", "f32->", 1.0)
        pcall(vise.native.call, "MISC::_CLEAR_PUDDLE_LEVEL_OVERRIDE", "->")
        pcall(vise.native.call, "MISC::SET_WIND_SPEED", "f32->", -1.0)
    end

    save_config()
    status_line = "Restored (" .. reason .. ")"
    emit_stage_event("restore", status_line)
    vise.log("storm_director: restored natural weather & ocean (" .. reason .. ")")
end

-- Hook optional host unload callback if provided by future VISE ABI revisions.
local unload_register = (vise :: any).on_unload
if type(unload_register) == "function" then
    pcall(unload_register, function()
        restore_natural_world("unload")
    end)
end

-- Cross-script event subscriptions (auto-cleaned on script reload/unload).
vise.events.on("storm_director:set_stage", function(payload: any)
    if type(payload) == "number" then
        pending_stage_index = wrap_stage(payload)
    elseif type(payload) == "string" then
        local needle = string.lower(payload)
        for i = 1, #STAGES do
            if string.lower(STAGES[i].name) == needle then
                pending_stage_index = i
                return
            end
        end
    elseif type(payload) == "table" then
        if type(payload.index) == "number" then
            pending_stage_index = wrap_stage(payload.index)
        elseif type(payload.name) == "string" then
            local needle = string.lower(payload.name)
            for i = 1, #STAGES do
                if string.lower(STAGES[i].name) == needle then
                    pending_stage_index = i
                    return
                end
            end
        end
    end
end)

vise.events.on("storm_director:lightning", function()
    pending_lightning = true
end)

vise.events.on("storm_director:restore", function()
    pending_restore = true
end)

vise.events.on("vise.mods.restore_all", function()
    pending_restore = true
end)

-- Optional synergy with leonida_tour.luau: coastal stops cue a dramatic Vice Coast storm front.
vise.events.on("leonida_tour:arrived", function(payload: any)
    if not react_to_tour or type(payload) ~= "table" then
        return
    end
    local region = if type(payload.region) == "string" then string.lower(payload.region) else ""
    if string.find(region, "keys", 1, true) ~= nil then
        pending_stage_index = 4 -- Thunder swells over Vice Keys
    elseif string.find(region, "south coast", 1, true) ~= nil then
        pending_stage_index = 3 -- Rain & surf along South Coast
    end
end)

if not vise.native.available() then
    status_line = "Offline (" .. STAGES[target_stage].name .. ")"
    vise.log(
        string.format(
            "storm_director: offline mode (stage=%s beaufort=%d auto=%s)",
            STAGES[target_stage].name,
            cur_beaufort,
            tostring(auto_cycle)
        )
    )
else
    vise.log("storm_director: ready (. Next Stage | , Prev Stage | / Auto-Cycle | = Lightning | - Restore)")
end

vise.on_tick(function(dt: number)
    local step_dt = clamp(if dt > 0.0 then dt else (1.0 / 60.0), 0.001, 0.25)
    total_elapsed_s += step_dt

    if pending_save then
        pending_save = false
        save_config()
    end

    if vise.input.just_pressed("PERIOD") then
        pending_stage_index = wrap_stage(if director_active then (target_stage + 1) else target_stage)
    elseif vise.input.just_pressed("COMMA") then
        pending_stage_index = wrap_stage(if director_active then (target_stage - 1) else target_stage)
    end

    if vise.input.just_pressed("SLASH") then
        auto_cycle = not auto_cycle
        hold_timer_s = 0.0
        if auto_cycle and not director_active then
            pending_stage_index = target_stage
        end
        save_config()
        status_line = if auto_cycle then "Auto-Cycle ON" else "Auto-Cycle OFF"
        vise.log("storm_director: " .. status_line)
    end

    if vise.input.just_pressed("EQUALS") then
        pending_lightning = true
    end

    if vise.input.just_pressed("MINUS") then
        pending_restore = true
    end

    if pending_restore then
        pending_restore = false
        pending_stage_index = nil
        restore_natural_world("user reset")
        return
    end

    if not vise.native.available() then
        if pending_stage_index ~= nil then
            begin_stage_transition(pending_stage_index, "offline")
            pending_stage_index = nil
        end
        pending_lightning = false
        return
    end

    -- Clean up stale overrides if reloaded while disabled.
    if not director_active and override_dirty then
        restore_natural_world("startup clean")
        return
    end

    if pending_stage_index ~= nil then
        local idx = pending_stage_index
        pending_stage_index = nil
        begin_stage_transition(idx, nil)
    end

    if pending_lightning then
        pending_lightning = false
        pcall(vise.native.call, "MISC::FORCE_LIGHTNING_FLASH", "->")
        lightning_count += 1
        status_line = "Lightning Strike #" .. tostring(lightning_count)
        emit_stage_event("lightning", status_line)
    end

    if not director_active then
        return
    end

    -- Advance smooth blend between weather stages & ocean Beaufort levels.
    if blend_progress < 1.0 then
        blend_progress = math.min(1.0, blend_progress + step_dt / math.max(transition_sec, 0.5))
        apply_blended_storm_state()
        if blend_progress >= 1.0 then
            from_stage = target_stage
            status_line = "Active: " .. STAGES[target_stage].name
        end
    elseif needs_initial_sync then
        needs_initial_sync = false
        apply_blended_storm_state()
        status_line = "Active: " .. STAGES[target_stage].name
    end

    -- Periodic lightning flashes during Thunder / Hurricane stages.
    local active_stage = STAGES[target_stage]
    if lightning_enabled and active_stage.lightning_interval_s > 0.0 and blend_progress >= 0.45 then
        lightning_timer_s += step_dt
        local jitter = 0.75 + 0.5 * math.abs(math.sin(total_elapsed_s * 1.37))
        if lightning_timer_s >= active_stage.lightning_interval_s * jitter then
            lightning_timer_s = 0.0
            pcall(vise.native.call, "MISC::FORCE_LIGHTNING_FLASH", "->")
            lightning_count += 1
        end
    end

    -- Auto-cycle storm front progression (oscillates Sunny <-> Hurricane).
    if auto_cycle and blend_progress >= 1.0 then
        hold_timer_s += step_dt
        if hold_timer_s >= stage_hold_sec then
            hold_timer_s = 0.0
            local next_idx = target_stage + storm_cycle_dir
            if next_idx > #STAGES then
                storm_cycle_dir = -1
                next_idx = #STAGES - 1
            elseif next_idx < 1 then
                storm_cycle_dir = 1
                next_idx = 2
            end
            begin_stage_transition(next_idx, "auto")
        end
    end
end)

vise.ui.on_menu(function()
    vise.ui.push_color("title_bg", 0.09, 0.12, 0.28, 0.96)
    vise.ui.push_color("border", 0.96, 0.72, 0.22, 0.92)
    vise.ui.push_color("button", 0.14, 0.20, 0.40, 0.92)
    vise.ui.push_color("button_hover", 0.92, 0.62, 0.18, 0.96)

    vise.ui.window("Vice Coast Storm Director", function()
        local st = STAGES[target_stage]
        vise.ui.text(
            string.format(
                "Stage: %s | Beaufort %d/12 | %d hPa",
                if director_active then st.name else "Natural",
                cur_beaufort,
                st.barometer_hpa
            )
        )
        vise.ui.text(string.format("Rain %.2f | Wind %.1f m/s | Flashes %d", cur_rain, cur_wind, lightning_count))
        vise.ui.text("Status: " .. status_line)
        vise.ui.separator()

        for i = 1, #STAGES do
            if i > 1 then
                vise.ui.same_line()
            end
            if vise.ui.button(STAGES[i].name) then
                pending_stage_index = i
            end
        end

        if vise.ui.button("Lightning Flash (=)") then
            pending_lightning = true
        end
        vise.ui.same_line()
        if vise.ui.button("Restore Natural (-)") then
            pending_restore = true
        end

        vise.ui.separator()
        local next_auto, ch_auto = vise.ui.checkbox("Auto-Cycle Storm Front (/)", auto_cycle)
        if ch_auto then
            auto_cycle = next_auto
            hold_timer_s = 0.0
            if auto_cycle and not director_active then
                pending_stage_index = target_stage
            end
            pending_save = true
        end

        local next_lt, ch_lt = vise.ui.checkbox("Periodic Storm Lightning", lightning_enabled)
        if ch_lt then
            lightning_enabled = next_lt
            pending_save = true
        end

        local next_tour, ch_tour = vise.ui.checkbox("React to Leonida Tour Arrivals", react_to_tour)
        if ch_tour then
            react_to_tour = next_tour
            pending_save = true
        end

        local next_tr, ch_tr = vise.ui.slider_float("Transition Duration (s)", transition_sec, 1.0, 30.0)
        if ch_tr then
            transition_sec = next_tr
            pending_save = true
        end

        local next_hold, ch_hold = vise.ui.slider_float("Auto-Cycle Hold (s)", stage_hold_sec, 5.0, 120.0)
        if ch_hold then
            stage_hold_sec = next_hold
            pending_save = true
        end

        local next_hud, ch_hud = vise.ui.checkbox("Show Storm Barometer HUD", show_hud)
        if ch_hud then
            show_hud = next_hud
            pending_save = true
        end
    end, {
        x = 780,
        y = 48,
        w = 370,
        auto_resize = true,
        bg = { 0.05, 0.07, 0.14, 0.92 },
    })

    vise.ui.pop_color(4)
end)

vise.ui.on_hud(function()
    if not show_hud then
        return
    end

    local st = STAGES[target_stage]
    local x, y, w, h = 24, 112, 316, 78
    vise.ui.draw_rect(x, y, w, h, 0.05, 0.07, 0.14, 0.86, 8.0)

    local bar_r = if cur_beaufort >= 9 then 0.98 elseif cur_beaufort >= 6 then 0.96 else 0.28
    local bar_g = if cur_beaufort >= 9 then 0.34 elseif cur_beaufort >= 6 then 0.72 else 0.84
    local bar_b = if cur_beaufort >= 9 then 0.24 elseif cur_beaufort >= 6 then 0.20 else 0.98
    vise.ui.draw_rect(x, y, w, 4, bar_r, bar_g, bar_b, 0.96, 2.0)

    vise.ui.draw_text(
        x + 12,
        y + 10,
        string.format(
            "STORM DIRECTOR  |  %s  (%d hPa)",
            if director_active then string.upper(st.name) else "NATURAL",
            st.barometer_hpa
        ),
        0.98,
        0.84,
        0.38,
        1.0
    )

    -- Ocean Beaufort scale meter (0..12)
    local mx, my, mw, mh = x + 12, y + 32, w - 24, 9
    vise.ui.draw_rect(mx, my, mw, mh, 0.10, 0.14, 0.24, 0.92, 4.0)
    local b_ratio = clamp(cur_beaufort / 12.0, 0.0, 1.0)
    if b_ratio > 0.01 then
        vise.ui.draw_rect(mx, my, mw * b_ratio, mh, bar_r, bar_g, bar_b, 0.96, 4.0)
    end

    vise.ui.draw_text(
        x + 12,
        y + 46,
        string.format("Ocean Beaufort %d/12 | Wind %.0f m/s | Rain %.0f%%", cur_beaufort, cur_wind, cur_rain * 100.0),
        0.86,
        0.92,
        0.98,
        0.96
    )
    vise.ui.draw_text(x + 12, y + 61, ", / . Stage | / Auto | = Lightning | - Restore", 0.68, 0.76, 0.88, 0.90)
end)
