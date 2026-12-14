-- VISE Showcase Mod: Guided Leonida Sightseeing Tour
-- Interactive guided tour across 10 binary-verified GTA VI 1.0.2.1 Leonida landmarks
-- spanning Vice City, Vice Keys, South Coast, Port Gellhorn, and the Northern Mountains.
-- Demonstrates collision-streaming safe teleportation, vise.input hotkeys, vise.storage
-- persistence (remembers last visited stop), and vise.events (`leonida_tour:arrived`).
--
-- Controls:
--   ] (RBRACKET)  : Next Leonida landmark stop
--   [ (LBRACKET)  : Previous Leonida landmark stop
--   \ (BACKSLASH) : Toggle Auto-Tour slideshow ON / OFF
--   ' (APOSTROPHE): Warp to current / last saved landmark stop
--
-- Cross-script Event Bus contract:
--   Emits      "leonida_tour:arrived" -> { index, total, name, region, x, y, z, heading_rad, visited_count }
--   Emits      "vise.telemetry.event" -> { source, kind, detail, x, y, z }
--   Listens to "leonida_tour:goto"    -> number (1-based stop index) or { index?, name? }
--
-- GTA VI 1.0.2.1 notes:
--   * PLAYER::GET_PLAYER_PED(0) (0x2DFE46C8D8A0DAA1) resolves the local player Ped.
--   * ENTITY::GET_ENTITY_HEADING / SET_ENTITY_HEADING use RADIANS (never multiply by pi/180).
--   * Streaming warp guards against STREAMING::IS_PLAYER_SWITCH_IN_PROGRESS(), uses
--     STREAMING::SET_FOCUS_POS_AND_VEL + STREAMING::REQUEST_COLLISION_AT_COORD +
--     STREAMING::LOAD_SCENE_START_SPHERE + STREAMING::IS_LOAD_SCENE_LOADED +
--     ENTITY::HAS_COLLISION_LOADED_AROUND_POSITION, always cleans up with
--     STREAMING::LOAD_SCENE_STOP (never misnamed NEW_LOAD_SCENE_STOP) + CLEAR_FOCUS,
--     and snaps cleanly to loaded ground via PLACE_ENTITY_ON_GROUND_PROPERLY /
--     SET_VEHICLE_ON_GROUND_PROPERLY.

-- Binary-verified Leonida playable map XY clamp bounds (game_scarlett_master.exe 1.0.2.1)
local LEONIDA_MIN_X = -10156.0
local LEONIDA_MAX_X = 4712.0
local LEONIDA_MIN_Y = -8574.0
local LEONIDA_MAX_Y = 10742.0

local STREAM_MIN_WAIT_S = 0.20
local STREAM_TIMEOUT_S = 8.0
local STREAM_READY_SAMPLES = 3
local SETTLE_DURATION_S = 0.15

type Landmark = {
    name: string,
    region: string,
    blurb: string,
    x: number,
    y: number,
    z: number,
    heading_rad: number,
    snap_ground: boolean,
}

-- All coordinates sourced directly from docs/re-deep/scarlett-1.0.2.1-assets.json.
local LANDMARKS: { Landmark } = {
    {
        name = "Vice City Central Coast",
        region = "Vice City",
        blurb = "Verified 1.0.2.1 central coastal boulevard anchor.",
        x = -1102.213,
        y = 789.837,
        z = 5.5,
        heading_rad = 0.0,
        snap_ground = true,
    },
    {
        name = "Vice City Eastern Metro",
        region = "Vice City",
        blurb = "Verified 1.0.2.1 metro transit corridor.",
        x = -488.0,
        y = 1252.0,
        z = 6.5,
        heading_rad = 0.7854,
        snap_ground = true,
    },
    {
        name = "Downtown High Tower (184m)",
        region = "Vice City",
        blurb = "Elevated skyline vantage point overlooking Vice City.",
        x = -16.9,
        y = -905.0,
        z = 185.0,
        heading_rad = 3.1416,
        snap_ground = true,
    },
    {
        name = "Vice Beach South / East Bay",
        region = "Vice City",
        blurb = "East Leonida shoreline & bayfront vista.",
        x = 123.02,
        y = -1631.72,
        z = 15.0,
        heading_rad = 1.5708,
        snap_ground = true,
    },
    {
        name = "Vice Keys Waterfront",
        region = "Vice Keys",
        blurb = "Live-verified 1.0.2.1 southern archipelago waterfront.",
        x = -2275.58,
        y = -5708.98,
        z = 4.33,
        heading_rad = 0.5236,
        snap_ground = true,
    },
    {
        name = "Vice Keys East Waterfront",
        region = "Vice Keys",
        blurb = "Eastern Keys surface anchor along the coral channel.",
        x = -998.343,
        y = -5725.017,
        z = 4.0,
        heading_rad = -0.5236,
        snap_ground = true,
    },
    {
        name = "South Coast Beach",
        region = "South Coast",
        blurb = "Live-verified 1.0.2.1 sandy coastal shoreline.",
        x = -3066.57,
        y = -3686.25,
        z = 2.28,
        heading_rad = 0.0,
        snap_ground = true,
    },
    {
        name = "Grassrivers Edge",
        region = "South Coast",
        blurb = "Western South Coast marshlands gateway.",
        x = -4495.0,
        y = -3739.0,
        z = 6.5,
        heading_rad = -1.0472,
        snap_ground = true,
    },
    {
        name = "Port Gellhorn Facility",
        region = "Port Gellhorn",
        blurb = "Far northwest Leonida industrial corridor.",
        x = -6373.7,
        y = 3844.0,
        z = 17.5,
        heading_rad = 2.3562,
        snap_ground = true,
    },
    {
        name = "Mt. Kalaga Peak (154m)",
        region = "Northern Mountains",
        blurb = "Highest verified terrestrial peak in northern Leonida.",
        x = -2868.0,
        y = 6081.0,
        z = 156.0,
        heading_rad = 3.1416,
        snap_ground = true,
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

local current_stop = math.floor(load_number("last_stop_index", 1, 1, #LANDMARKS))
local auto_tour = load_bool("auto_tour", false)
local dwell_sec = load_number("dwell_sec", 15.0, 5.0, 60.0)
local show_hud = load_bool("show_hud", true)
local visited_count = math.floor(load_number("visited_count", 0, 0, 10000000))

-- Streaming teleport state machine ("idle" | "streaming" | "settling")
local warp_phase = "idle"
local warp_stop_index = current_stop
local warp_elapsed_s = 0.0
local warp_settle_s = 0.0
local warp_ready_samples = 0
local warp_target_handle: string? = nil
local warp_is_vehicle = false
local warp_x, warp_y, warp_z = 0.0, 0.0, 0.0
local warp_heading_rad = 0.0
local warp_snap_ground = true
local warp_load_scene_active = false

local auto_tour_timer_s = 0.0
local pending_stop_index: number? = nil
local pending_toggle_auto = false
local pending_save = false
local status_text = "Ready (] Next | [ Prev | \\ Auto)"

local function save_config()
    vise.storage.set("last_stop_index", current_stop)
    vise.storage.set("auto_tour", auto_tour)
    vise.storage.set("dwell_sec", dwell_sec)
    vise.storage.set("show_hud", show_hud)
    vise.storage.set("visited_count", visited_count)
end

local function wrap_stop_index(idx: number): number
    return ((math.floor(idx) - 1) % #LANDMARKS) + 1
end

local function get_player_ped(): string?
    local ok, ped = pcall(vise.native.call, "PLAYER::GET_PLAYER_PED", "i32->h", 0)
    if not ok or not vise.native.handle_valid(ped) then
        return nil
    end
    return ped
end

local function get_move_target(ped: string): (string, boolean)
    local ok_v, veh = pcall(vise.native.call, "PED::GET_VEHICLE_PED_IS_USING", "h,b->h", ped, false)
    if ok_v and vise.native.handle_valid(veh) then
        local ok_ex, exists = pcall(vise.native.call, "ENTITY::DOES_ENTITY_EXIST", "h->b", veh)
        if ok_ex and exists then
            return veh, true
        end
    end
    return ped, false
end

local function emit_arrival(stop_idx: number)
    local stop = LANDMARKS[stop_idx]
    visited_count += 1
    current_stop = stop_idx
    save_config()

    vise.events.emit("leonida_tour:arrived", {
        index = stop_idx,
        total = #LANDMARKS,
        name = stop.name,
        region = stop.region,
        x = stop.x,
        y = stop.y,
        z = stop.z,
        heading_rad = stop.heading_rad,
        visited_count = visited_count,
    })

    vise.events.emit("vise.telemetry.event", {
        source = "leonida_tour",
        kind = "arrived",
        detail = string.format("%s (%s)", stop.name, stop.region),
        x = stop.x,
        y = stop.y,
        z = stop.z,
    })

    status_text = string.format("Arrived: %s", stop.name)
    vise.log(
        string.format(
            "leonida_tour: arrived #%d/%d %s [%s] (%.1f, %.1f, %.1f)",
            stop_idx,
            #LANDMARKS,
            stop.name,
            stop.region,
            stop.x,
            stop.y,
            stop.z
        )
    )
end

local function cancel_warp(reason: string)
    if warp_target_handle ~= nil then
        local ok_ex, exists = pcall(vise.native.call, "ENTITY::DOES_ENTITY_EXIST", "h->b", warp_target_handle)
        if ok_ex and exists then
            pcall(vise.native.call, "ENTITY::FREEZE_ENTITY_POSITION", "h,b->", warp_target_handle, false)
        end
    end
    if warp_load_scene_active then
        pcall(vise.native.call, "STREAMING::LOAD_SCENE_STOP", "->")
        warp_load_scene_active = false
    end
    pcall(vise.native.call, "STREAMING::CLEAR_FOCUS", "->")
    warp_phase = "idle"
    warp_target_handle = nil
    warp_ready_samples = 0
    warp_elapsed_s = 0.0
    warp_settle_s = 0.0
    status_text = reason
end

local function begin_tour_warp(stop_idx: number)
    local ped = get_player_ped()
    if not ped then
        status_text = "Player ped unavailable"
        return
    end

    local ok_sw, switching = pcall(vise.native.call, "STREAMING::IS_PLAYER_SWITCH_IN_PROGRESS", "->b")
    if ok_sw and switching == true then
        status_text = "Player switch in progress"
        return
    end

    if warp_phase ~= "idle" then
        cancel_warp("Switching destination...")
    end

    local idx = wrap_stop_index(stop_idx)
    local stop = LANDMARKS[idx]
    local target, is_veh = get_move_target(ped)

    warp_stop_index = idx
    warp_target_handle = target
    warp_is_vehicle = is_veh
    warp_x = clamp(stop.x, LEONIDA_MIN_X, LEONIDA_MAX_X)
    warp_y = clamp(stop.y, LEONIDA_MIN_Y, LEONIDA_MAX_Y)
    warp_z = stop.z
    warp_heading_rad = stop.heading_rad
    warp_snap_ground = stop.snap_ground
    warp_elapsed_s = 0.0
    warp_settle_s = 0.0
    warp_ready_samples = 0
    warp_phase = "streaming"
    auto_tour_timer_s = 0.0

    pcall(vise.native.call, "ENTITY::FREEZE_ENTITY_POSITION", "h,b->", target, true)
    pcall(
        vise.native.call,
        "STREAMING::SET_FOCUS_POS_AND_VEL",
        "v3,v3->",
        warp_x,
        warp_y,
        warp_z,
        0.0,
        0.0,
        0.0
    )
    local ok_act, ls_active = pcall(vise.native.call, "STREAMING::IS_LOAD_SCENE_ACTIVE", "->b")
    if ok_act and ls_active == true then
        pcall(vise.native.call, "STREAMING::LOAD_SCENE_STOP", "->")
    end
    local ok_ls, ls_started = pcall(
        vise.native.call,
        "STREAMING::LOAD_SCENE_START_SPHERE",
        "v3,f32,i32->b",
        warp_x,
        warp_y,
        warp_z,
        60.0,
        0
    )
    warp_load_scene_active = ok_ls and ls_started == true
    pcall(vise.native.call, "STREAMING::REQUEST_COLLISION_AT_COORD", "v3->", warp_x, warp_y, warp_z)

    status_text = "Streaming: " .. stop.name
    vise.log(string.format("leonida_tour: streaming scene & collision for %s...", stop.name))
end

local function place_target_at_landmark(target: string, fallback_used: boolean)
    local land_z = warp_z + (if warp_is_vehicle then 0.8 else 0.4)
    pcall(
        vise.native.call,
        "ENTITY::SET_ENTITY_COORDS_NO_OFFSET",
        "h,v3,b,b,b,f32->",
        target,
        warp_x,
        warp_y,
        land_z,
        false,
        false,
        false,
        0.0
    )
    pcall(vise.native.call, "ENTITY::SET_ENTITY_HEADING", "h,f32->", target, warp_heading_rad)

    if warp_snap_ground then
        if warp_is_vehicle then
            pcall(vise.native.call, "VEHICLE::SET_VEHICLE_ON_GROUND_PROPERLY", "h,b,i32,b->b", target, true, 0, true)
        else
            pcall(vise.native.call, "ENTITY::PLACE_ENTITY_ON_GROUND_PROPERLY", "h,b->b", target, false)
        end
    end

    pcall(vise.native.call, "ENTITY::FREEZE_ENTITY_POSITION", "h,b->", target, false)
    warp_phase = "settling"
    warp_settle_s = 0.0
    if fallback_used then
        status_text = "Settling (fallback): " .. LANDMARKS[warp_stop_index].name
    else
        status_text = "Settling: " .. LANDMARKS[warp_stop_index].name
    end
end

-- Cross-script command: allow other mods to send the tour to any stop by index or name.
vise.events.on("leonida_tour:goto", function(payload: any)
    if type(payload) == "number" then
        pending_stop_index = wrap_stop_index(payload)
    elseif type(payload) == "table" then
        if type(payload.index) == "number" then
            pending_stop_index = wrap_stop_index(payload.index)
        elseif type(payload.name) == "string" then
            local needle = string.lower(payload.name)
            for i = 1, #LANDMARKS do
                if string.find(string.lower(LANDMARKS[i].name), needle, 1, true) ~= nil then
                    pending_stop_index = i
                    return
                end
            end
        end
    end
end)

if not vise.native.available() then
    status_text = "Offline (" .. LANDMARKS[current_stop].name .. ")"
    vise.log(
        string.format(
            "leonida_tour: offline mode (last_stop=%d/%d '%s', visited=%d)",
            current_stop,
            #LANDMARKS,
            LANDMARKS[current_stop].name,
            visited_count
        )
    )
else
    vise.log(
        string.format(
            "leonida_tour: ready (stop %d/%d %s | ] Next, [ Prev, \\ Auto-Tour, ' Warp)",
            current_stop,
            #LANDMARKS,
            LANDMARKS[current_stop].name
        )
    )
end

vise.on_tick(function(dt: number)
    local step_dt = clamp(if dt > 0.0 then dt else (1.0 / 60.0), 0.001, 0.25)

    if pending_save then
        pending_save = false
        save_config()
    end

    if vise.input.just_pressed("RBRACKET") then
        pending_stop_index = wrap_stop_index(current_stop + 1)
    elseif vise.input.just_pressed("LBRACKET") then
        pending_stop_index = wrap_stop_index(current_stop - 1)
    elseif vise.input.just_pressed("APOSTROPHE") then
        pending_stop_index = current_stop
    end

    if vise.input.just_pressed("BACKSLASH") or pending_toggle_auto then
        pending_toggle_auto = false
        auto_tour = not auto_tour
        auto_tour_timer_s = 0.0
        save_config()
        status_text = if auto_tour then "Auto-Tour ON" else "Auto-Tour OFF"
        vise.log("leonida_tour: " .. status_text)
    end

    if not vise.native.available() then
        if pending_stop_index ~= nil then
            current_stop = wrap_stop_index(pending_stop_index)
            pending_stop_index = nil
            save_config()
            status_text = "Offline: " .. LANDMARKS[current_stop].name
        end
        return
    end

    -- Start queued warp if requested.
    if pending_stop_index ~= nil then
        local idx = pending_stop_index
        pending_stop_index = nil
        begin_tour_warp(idx)
    end

    -- Advance active collision-streaming warp.
    if warp_phase == "streaming" then
        warp_elapsed_s += step_dt
        local target = warp_target_handle
        if target == nil then
            cancel_warp("Warp cancelled")
            return
        end
        local ok_ex, exists = pcall(vise.native.call, "ENTITY::DOES_ENTITY_EXIST", "h->b", target)
        if not ok_ex or not exists then
            cancel_warp("Entity lost during warp")
            return
        end

        pcall(vise.native.call, "STREAMING::REQUEST_COLLISION_AT_COORD", "v3->", warp_x, warp_y, warp_z)

        if warp_elapsed_s >= STREAM_TIMEOUT_S then
            place_target_at_landmark(target, true)
            return
        end

        local scene_ready = not warp_load_scene_active
        if warp_load_scene_active then
            local ok_lsl, lsl = pcall(vise.native.call, "STREAMING::IS_LOAD_SCENE_LOADED", "->b")
            scene_ready = ok_lsl and lsl == true
        end

        local ok_col, loaded = pcall(
            vise.native.call,
            "ENTITY::HAS_COLLISION_LOADED_AROUND_POSITION",
            "v3->b",
            warp_x,
            warp_y,
            warp_z
        )
        if scene_ready and ok_col and loaded == true then
            warp_ready_samples += 1
        else
            warp_ready_samples = 0
        end

        if warp_ready_samples >= STREAM_READY_SAMPLES and warp_elapsed_s >= STREAM_MIN_WAIT_S then
            place_target_at_landmark(target, false)
        end
        return
    elseif warp_phase == "settling" then
        warp_settle_s += step_dt
        if warp_settle_s >= SETTLE_DURATION_S then
            if warp_load_scene_active then
                pcall(vise.native.call, "STREAMING::LOAD_SCENE_STOP", "->")
                warp_load_scene_active = false
            end
            pcall(vise.native.call, "STREAMING::CLEAR_FOCUS", "->")
            local arrived_idx = warp_stop_index
            warp_phase = "idle"
            warp_target_handle = nil
            warp_ready_samples = 0
            warp_elapsed_s = 0.0
            warp_settle_s = 0.0
            emit_arrival(arrived_idx)
        end
        return
    end

    -- Auto-tour timer (advances to next landmark once dwell time expires).
    if auto_tour then
        auto_tour_timer_s += step_dt
        if auto_tour_timer_s >= dwell_sec then
            auto_tour_timer_s = 0.0
            begin_tour_warp(wrap_stop_index(current_stop + 1))
        end
    end
end)

vise.ui.on_menu(function()
    vise.ui.push_color("title_bg", 0.07, 0.24, 0.30, 0.96)
    vise.ui.push_color("border", 0.16, 0.88, 0.86, 0.90)
    vise.ui.push_color("button", 0.12, 0.34, 0.40, 0.92)
    vise.ui.push_color("button_hover", 0.94, 0.46, 0.56, 0.96)

    vise.ui.window("Leonida Sightseeing Tour", function()
        local stop = LANDMARKS[current_stop]
        vise.ui.text(string.format("Stop %d/%d: %s [%s]", current_stop, #LANDMARKS, stop.name, stop.region))
        vise.ui.text(stop.blurb)
        vise.ui.text(string.format("Coords: (%.1f, %.1f, %.1f) | Visited: %d", stop.x, stop.y, stop.z, visited_count))
        vise.ui.text("Status: " .. status_text)
        vise.ui.separator()

        if vise.ui.button("< Prev ([)") then
            pending_stop_index = wrap_stop_index(current_stop - 1)
        end
        vise.ui.same_line()
        if vise.ui.button("Warp Current (')") then
            pending_stop_index = current_stop
        end
        vise.ui.same_line()
        if vise.ui.button("Next (]) >") then
            pending_stop_index = wrap_stop_index(current_stop + 1)
        end

        local next_auto, ch_auto = vise.ui.checkbox("Auto-Tour Slideshow (\\)", auto_tour)
        if ch_auto then
            auto_tour = next_auto
            auto_tour_timer_s = 0.0
            pending_save = true
        end

        local next_dwell, ch_dwell = vise.ui.slider_float("Auto-Tour Dwell (s)", dwell_sec, 5.0, 60.0)
        if ch_dwell then
            dwell_sec = next_dwell
            pending_save = true
        end

        local next_hud, ch_hud = vise.ui.checkbox("Show Tour Postcard HUD", show_hud)
        if ch_hud then
            show_hud = next_hud
            pending_save = true
        end

        vise.ui.separator()
        vise.ui.text("Jump Directly to Verified Landmark:")
        for i = 1, #LANDMARKS do
            local lm = LANDMARKS[i]
            local marker = if i == current_stop then "* " else ""
            if vise.ui.button(string.format("%s%d. %s (%s)", marker, i, lm.name, lm.region)) then
                pending_stop_index = i
            end
        end
    end, {
        x = 32,
        y = 48,
        w = 370,
        auto_resize = true,
        bg = { 0.04, 0.10, 0.13, 0.92 },
    })

    vise.ui.pop_color(4)
end)

vise.ui.on_hud(function()
    if not show_hud then
        return
    end

    local stop = LANDMARKS[if warp_phase ~= "idle" then warp_stop_index else current_stop]
    local x, y, w, h = 24, 24, 336, 78
    vise.ui.draw_rect(x, y, w, h, 0.04, 0.09, 0.12, 0.86, 8.0)
    vise.ui.draw_rect(x, y, w, 4, 0.16, 0.88, 0.86, 0.96, 2.0)

    local header = string.format(
        "LEONIDA TOUR %d/%d  |  %s",
        if warp_phase ~= "idle" then warp_stop_index else current_stop,
        #LANDMARKS,
        string.upper(stop.region)
    )
    vise.ui.draw_text(x + 12, y + 10, header, 0.28, 0.94, 0.92, 1.0)
    vise.ui.draw_text(x + 12, y + 29, stop.name, 0.98, 0.96, 0.92, 1.0)

    local footer: string
    if warp_phase == "streaming" then
        footer = string.format("Streaming collision... %.1fs (%d/%d)", warp_elapsed_s, warp_ready_samples, STREAM_READY_SAMPLES)
    elseif warp_phase == "settling" then
        footer = "Settling terrain focus..."
    elseif auto_tour then
        local rem = math.max(0.0, dwell_sec - auto_tour_timer_s)
        footer = string.format("Auto-Tour: next stop in %.1fs  |  ] Next  [ Prev", rem)
    else
        footer = "] Next  |  [ Prev  |  \\ Auto-Tour  |  ' Warp"
    end
    vise.ui.draw_text(x + 12, y + 50, footer, 0.96, 0.62, 0.68, 0.96)
end)
