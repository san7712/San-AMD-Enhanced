-- VISE Showcase Mod: Quick Warp Bookmarks (GTA VI 1.0.2.1)
-- Save and recall up to 5 named coordinate bookmarks with persistent storage,
-- live 3D distance readouts, and collision-streaming safe teleportation.
--
-- Showcases:
--   - Shared module loading via `require("math_helpers")` (clamp, vec3_dist, rad_to_deg, round)
--   - Persistent 5-slot bookmark bank via `vise.storage`
--   - Non-overlapping `vise.input` hotkeys + `vise.events` warp notifications
--   - Verified 1.0.2.1 streaming collision warp (`LOAD_SCENE_START_SPHERE`,
--     `LOAD_SCENE_STOP`, `SET_FOCUS_POS_AND_VEL`, `CLEAR_FOCUS`, radian heading)
--   - Thread-safe `vise.ui.on_hud` + `vise.ui.on_menu` (all native calls inside `vise.on_tick`)
--
-- Controls:
--   F11           : Toggle Quick Bookmarks HUD
--   Ctrl+Alt+1..5 : Save current coordinates & heading into slot 1..5
--   Alt+1..5      : Warp to saved bookmark slot 1..5
--   Home          : Save current coordinates into the currently selected slot
--
-- Cross-script Event Bus:
--   Emits "quick_bookmarks:saved"  -> { slot, name, x, y, z, heading_rad }
--   Emits "quick_bookmarks:warped" -> { slot, name, x, y, z, heading_rad }

local Math = require("math_helpers")

-- Verified GTA VI 1.0.2.1 Leonida playable map XY clamp bounds
local LEONIDA_MIN_X = -10156.0
local LEONIDA_MAX_X = 4712.0
local LEONIDA_MIN_Y = -8574.0
local LEONIDA_MAX_Y = 10742.0

local MAX_SLOTS = 5
local SLOT_KEYS: { string } = { "1", "2", "3", "4", "5" }
local DEFAULT_SLOT_NAMES: { string } = {
    "Safehouse",
    "Stunt Spot",
    "Drift Strip",
    "Vista Point",
    "Custom Spot",
}

local STREAM_MIN_WAIT_S = 0.20
local STREAM_TIMEOUT_S = 7.0
local STREAM_READY_SAMPLES = 3
local SETTLE_DURATION_S = 0.15

type BookmarkSlot = {
    name: string,
    saved: boolean,
    x: number,
    y: number,
    z: number,
    heading_rad: number,
}

-- ---------------------------------------------------------------------------
-- 1. Persistent 5-slot bookmark bank (vise.storage)
-- ---------------------------------------------------------------------------
local function load_bool(key: string, fallback: boolean): boolean
    local v = vise.storage.get(key)
    return if type(v) == "boolean" then v else fallback
end

local function load_number(key: string, fallback: number): number
    local v = vise.storage.get(key)
    return if type(v) == "number" then v else fallback
end

local function load_string(key: string, fallback: string): string
    local v = vise.storage.get(key)
    return if type(v) == "string" and #v > 0 then v else fallback
end

local show_hud: boolean = load_bool("show_hud", true)
local selected_slot: number = Math.round(Math.clamp(load_number("selected_slot", 1), 1, MAX_SLOTS))

local bookmarks: { BookmarkSlot } = {}
for i = 1, MAX_SLOTS do
    local prefix = "slot_" .. tostring(i) .. "_"
    bookmarks[i] = {
        name = load_string(prefix .. "name", DEFAULT_SLOT_NAMES[i]),
        saved = load_bool(prefix .. "saved", false),
        x = load_number(prefix .. "x", 0.0),
        y = load_number(prefix .. "y", 0.0),
        z = load_number(prefix .. "z", 0.0),
        heading_rad = load_number(prefix .. "heading_rad", 0.0),
    }
end

local function persist_slot(slot_idx: number)
    local b = bookmarks[slot_idx]
    local prefix = "slot_" .. tostring(slot_idx) .. "_"
    vise.storage.set(prefix .. "name", b.name)
    vise.storage.set(prefix .. "saved", b.saved)
    vise.storage.set(prefix .. "x", Math.round(b.x * 100.0) / 100.0)
    vise.storage.set(prefix .. "y", Math.round(b.y * 100.0) / 100.0)
    vise.storage.set(prefix .. "z", Math.round(b.z * 100.0) / 100.0)
    vise.storage.set(prefix .. "heading_rad", Math.round(b.heading_rad * 10000.0) / 10000.0)
end

-- ---------------------------------------------------------------------------
-- 2. Live player position & streaming warp state machine
-- ---------------------------------------------------------------------------
local has_player_pos = false
local player_x, player_y, player_z = 0.0, 0.0, 0.0
local player_heading_rad = 0.0

local warp_phase = "idle" -- "idle" | "streaming" | "settling"
local warp_slot = 1
local warp_target: string? = nil
local warp_is_vehicle = false
local warp_x, warp_y, warp_z = 0.0, 0.0, 0.0
local warp_heading_rad = 0.0
local warp_elapsed_s = 0.0
local warp_settle_s = 0.0
local warp_ready_samples = 0
local warp_load_scene_active = false

local pending_save_slot: number? = nil
local pending_warp_slot: number? = nil
local pending_clear_slot: number? = nil

local status_text = "Ready (Ctrl+Alt+1..5 Save | Alt+1..5 Warp)"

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
        if ok_ex and exists == true then
            return veh, true
        end
    end
    return ped, false
end

local function cancel_warp(reason: string)
    if warp_target ~= nil then
        local ok_ex, exists = pcall(vise.native.call, "ENTITY::DOES_ENTITY_EXIST", "h->b", warp_target)
        if ok_ex and exists == true then
            pcall(vise.native.call, "ENTITY::FREEZE_ENTITY_POSITION", "h,b->", warp_target, false)
        end
    end
    if warp_load_scene_active then
        pcall(vise.native.call, "STREAMING::LOAD_SCENE_STOP", "->")
        warp_load_scene_active = false
    end
    pcall(vise.native.call, "STREAMING::CLEAR_FOCUS", "->")
    warp_phase = "idle"
    warp_target = nil
    warp_elapsed_s = 0.0
    warp_settle_s = 0.0
    warp_ready_samples = 0
    status_text = reason
end

local function save_current_to_slot(slot_idx: number)
    local idx = Math.round(Math.clamp(slot_idx, 1, MAX_SLOTS))
    selected_slot = idx
    vise.storage.set("selected_slot", selected_slot)

    local ped = get_player_ped()
    if ped == nil then
        status_text = "Cannot save: player ped unavailable"
        return
    end

    local target, _ = get_move_target(ped)
    local ok_pos, x, y, z = pcall(vise.native.call, "ENTITY::GET_ENTITY_COORDS", "h,b->v3", target, true)
    if not ok_pos or type(x) ~= "number" or type(y) ~= "number" or type(z) ~= "number" then
        status_text = "Cannot save: failed to read coordinates"
        return
    end

    local ok_hdg, hdg_rad = pcall(vise.native.call, "ENTITY::GET_ENTITY_HEADING", "h->f32", target)
    local heading_val = if ok_hdg and type(hdg_rad) == "number" then hdg_rad else 0.0

    local b = bookmarks[idx]
    b.saved = true
    b.x = Math.clamp(x, LEONIDA_MIN_X, LEONIDA_MAX_X)
    b.y = Math.clamp(y, LEONIDA_MIN_Y, LEONIDA_MAX_Y)
    b.z = z
    b.heading_rad = heading_val
    persist_slot(idx)

    local compass_deg = Math.round(Math.rad_to_deg(heading_val)) % 360
    status_text = string.format("Saved #%d %s (%.0f, %.0f, %.0f)", idx, b.name, b.x, b.y, b.z)
    vise.log(string.format(
        "quick_bookmarks: saved slot #%d '%s' at (%.2f, %.2f, %.2f) hdg=%d deg",
        idx,
        b.name,
        b.x,
        b.y,
        b.z,
        compass_deg
    ))
    vise.events.emit("quick_bookmarks:saved", {
        slot = idx,
        name = b.name,
        x = b.x,
        y = b.y,
        z = b.z,
        heading_rad = b.heading_rad,
    })
end

local function clear_slot(slot_idx: number)
    local idx = Math.round(Math.clamp(slot_idx, 1, MAX_SLOTS))
    local b = bookmarks[idx]
    b.saved = false
    b.x, b.y, b.z = 0.0, 0.0, 0.0
    b.heading_rad = 0.0
    persist_slot(idx)
    status_text = string.format("Cleared slot #%d (%s)", idx, b.name)
    vise.log(string.format("quick_bookmarks: cleared slot #%d '%s'", idx, b.name))
end

local function begin_bookmark_warp(slot_idx: number)
    local idx = Math.round(Math.clamp(slot_idx, 1, MAX_SLOTS))
    selected_slot = idx
    vise.storage.set("selected_slot", selected_slot)

    local b = bookmarks[idx]
    if not b.saved then
        status_text = string.format("Slot #%d (%s) is empty", idx, b.name)
        return
    end

    local ped = get_player_ped()
    if ped == nil then
        status_text = "Player ped unavailable"
        return
    end

    local ok_sw, switching = pcall(vise.native.call, "STREAMING::IS_PLAYER_SWITCH_IN_PROGRESS", "->b")
    if ok_sw and switching == true then
        status_text = "Player switch in progress"
        return
    end

    if warp_phase ~= "idle" then
        cancel_warp("Switching warp destination...")
    end

    local target, is_veh = get_move_target(ped)
    warp_slot = idx
    warp_target = target
    warp_is_vehicle = is_veh
    warp_x = Math.clamp(b.x, LEONIDA_MIN_X, LEONIDA_MAX_X)
    warp_y = Math.clamp(b.y, LEONIDA_MIN_Y, LEONIDA_MAX_Y)
    warp_z = b.z
    warp_heading_rad = b.heading_rad
    warp_elapsed_s = 0.0
    warp_settle_s = 0.0
    warp_ready_samples = 0
    warp_phase = "streaming"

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
    local ok_act, active = pcall(vise.native.call, "STREAMING::IS_LOAD_SCENE_ACTIVE", "->b")
    if ok_act and active == true then
        pcall(vise.native.call, "STREAMING::LOAD_SCENE_STOP", "->")
    end
    local ok_ls, started = pcall(
        vise.native.call,
        "STREAMING::LOAD_SCENE_START_SPHERE",
        "v3,f32,i32->b",
        warp_x,
        warp_y,
        warp_z,
        55.0,
        0
    )
    warp_load_scene_active = ok_ls and started == true
    pcall(vise.native.call, "STREAMING::REQUEST_COLLISION_AT_COORD", "v3->", warp_x, warp_y, warp_z)

    status_text = string.format("Streaming #%d %s...", idx, b.name)
    vise.log(string.format("quick_bookmarks: warping to slot #%d '%s'...", idx, b.name))
end

local function finish_placement(target: string)
    local land_z = warp_z + (if warp_is_vehicle then 0.6 else 0.3)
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

    if warp_is_vehicle then
        pcall(vise.native.call, "VEHICLE::SET_VEHICLE_ON_GROUND_PROPERLY", "h,b,i32,b->b", target, true, 0, true)
    else
        pcall(vise.native.call, "ENTITY::PLACE_ENTITY_ON_GROUND_PROPERLY", "h,b->b", target, false)
    end

    pcall(vise.native.call, "ENTITY::FREEZE_ENTITY_POSITION", "h,b->", target, false)
    warp_phase = "settling"
    warp_settle_s = 0.0
    status_text = string.format("Settling at #%d %s...", warp_slot, bookmarks[warp_slot].name)
end

-- Log loaded count on startup
local saved_count = 0
for i = 1, MAX_SLOTS do
    if bookmarks[i].saved then
        saved_count += 1
    end
end
vise.log(string.format("quick_bookmarks: loaded (%d / %d slots saved)", saved_count, MAX_SLOTS))

-- ---------------------------------------------------------------------------
-- 3. Main tick loop (all vise.native.* calls live here)
-- ---------------------------------------------------------------------------
vise.on_tick(function(dt: number)
    local safe_dt = Math.clamp(dt, 0.0, 0.25)

    -- Hotkey handling
    if vise.input.just_pressed("F11") then
        show_hud = not show_hud
        vise.storage.set("show_hud", show_hud)
        status_text = if show_hud then "Bookmarks HUD ON" else "Bookmarks HUD OFF"
    end

    if vise.input.just_pressed("HOME") then
        pending_save_slot = selected_slot
    end

    if vise.input.is_down("ALT") then
        local ctrl_held = vise.input.is_down("CTRL")
        for i = 1, MAX_SLOTS do
            if vise.input.just_pressed(SLOT_KEYS[i]) then
                if ctrl_held then
                    pending_save_slot = i
                else
                    pending_warp_slot = i
                end
                break
            end
        end
    end

    if pending_clear_slot ~= nil then
        local slot = pending_clear_slot
        pending_clear_slot = nil
        clear_slot(slot)
    end

    if not vise.native.available() then
        has_player_pos = false
        return
    end

    if pending_save_slot ~= nil then
        local slot = pending_save_slot
        pending_save_slot = nil
        save_current_to_slot(slot)
    end

    if pending_warp_slot ~= nil then
        local slot = pending_warp_slot
        pending_warp_slot = nil
        begin_bookmark_warp(slot)
    end

    -- Refresh cached player coordinates for live distance readouts
    local ped = get_player_ped()
    if ped ~= nil then
        local ok_pos, px, py, pz = pcall(vise.native.call, "ENTITY::GET_ENTITY_COORDS", "h,b->v3", ped, true)
        if ok_pos and type(px) == "number" and type(py) == "number" and type(pz) == "number" then
            player_x, player_y, player_z = px, py, pz
            has_player_pos = true
        end
        local ok_hdg, hdg_rad = pcall(vise.native.call, "ENTITY::GET_ENTITY_HEADING", "h->f32", ped)
        if ok_hdg and type(hdg_rad) == "number" then
            player_heading_rad = hdg_rad
        end
    else
        has_player_pos = false
    end

    -- Advance streaming warp state machine
    if warp_phase == "streaming" then
        warp_elapsed_s += safe_dt
        local target = warp_target
        if target == nil then
            cancel_warp("Warp cancelled (missing target)")
            return
        end
        local ok_ex, exists = pcall(vise.native.call, "ENTITY::DOES_ENTITY_EXIST", "h->b", target)
        if not ok_ex or exists ~= true then
            cancel_warp("Warp cancelled (target despawned)")
            return
        end

        pcall(vise.native.call, "STREAMING::REQUEST_COLLISION_AT_COORD", "v3->", warp_x, warp_y, warp_z)

        local scene_loaded = true
        if warp_load_scene_active then
            local ok_l, loaded = pcall(vise.native.call, "STREAMING::IS_LOAD_SCENE_LOADED", "->b")
            scene_loaded = ok_l and loaded == true
        end
        local ok_col, col_ready = pcall(
            vise.native.call,
            "ENTITY::HAS_COLLISION_LOADED_AROUND_POSITION",
            "v3->b",
            warp_x,
            warp_y,
            warp_z
        )
        local collision_ready = ok_col and col_ready == true

        if scene_loaded and collision_ready then
            warp_ready_samples += 1
        else
            warp_ready_samples = 0
        end

        if (warp_elapsed_s >= STREAM_MIN_WAIT_S and warp_ready_samples >= STREAM_READY_SAMPLES) or warp_elapsed_s >= STREAM_TIMEOUT_S then
            finish_placement(target)
        end
    elseif warp_phase == "settling" then
        warp_settle_s += safe_dt
        if warp_settle_s >= SETTLE_DURATION_S then
            if warp_load_scene_active then
                pcall(vise.native.call, "STREAMING::LOAD_SCENE_STOP", "->")
                warp_load_scene_active = false
            end
            pcall(vise.native.call, "STREAMING::CLEAR_FOCUS", "->")
            local arrived_slot = warp_slot
            local b = bookmarks[arrived_slot]
            warp_phase = "idle"
            warp_target = nil
            status_text = string.format("Warped to #%d %s", arrived_slot, b.name)
            vise.log(string.format(
                "quick_bookmarks: arrived at slot #%d '%s' (%.1f, %.1f, %.1f)",
                arrived_slot,
                b.name,
                b.x,
                b.y,
                b.z
            ))
            vise.events.emit("quick_bookmarks:warped", {
                slot = arrived_slot,
                name = b.name,
                x = b.x,
                y = b.y,
                z = b.z,
                heading_rad = b.heading_rad,
            })
        end
    end
end)

-- ---------------------------------------------------------------------------
-- 4. Overlay HUD & menu (render thread: cached state only, zero native calls)
-- ---------------------------------------------------------------------------
local function format_distance(b: BookmarkSlot): string
    if not b.saved then
        return "EMPTY"
    end
    if not has_player_pos then
        return string.format("(%.0f, %.0f)", b.x, b.y)
    end
    local dist_m = Math.vec3_dist(player_x, player_y, player_z, b.x, b.y, b.z)
    if dist_m >= 1000.0 then
        return string.format("%.2f km", dist_m / 1000.0)
    end
    return string.format("%.0f m", dist_m)
end

vise.ui.on_menu(function()
    vise.ui.window("Quick Warp Bookmarks", function()
        local compass = Math.round(Math.rad_to_deg(player_heading_rad)) % 360
        if has_player_pos then
            vise.ui.text(string.format("Pos: (%.1f, %.1f, %.1f)  Hdg: %d deg", player_x, player_y, player_z, compass))
        else
            vise.ui.text("Pos: Offline / waiting for player ped")
        end
        vise.ui.text("Status: " .. status_text)

        local next_hud, hud_changed = vise.ui.checkbox("Show Bookmarks HUD (F11)", show_hud)
        if hud_changed then
            show_hud = next_hud
            vise.storage.set("show_hud", show_hud)
        end

        vise.ui.separator()
        for i = 1, MAX_SLOTS do
            local b = bookmarks[i]
            local label = string.format("#%d %s  [%s]", i, b.name, format_distance(b))
            vise.ui.text(label)
            if vise.ui.button("Save #" .. tostring(i)) then
                pending_save_slot = i
            end
            vise.ui.same_line()
            if vise.ui.button("Warp #" .. tostring(i)) then
                pending_warp_slot = i
            end
            vise.ui.same_line()
            if vise.ui.button("Clear #" .. tostring(i)) then
                pending_clear_slot = i
            end
        end
    end, { x = 840, y = 56, w = 390, h = 360 })
end)

vise.ui.on_hud(function()
    if not show_hud then
        return
    end

    local x, y, w, h = 24, 326, 332, 134
    vise.ui.draw_rect(x, y, w, h, 0.05, 0.08, 0.13, 0.85, 8.0)
    vise.ui.draw_rect(x, y, 4, h, 0.30, 0.78, 0.98, 0.95, 2.0)

    vise.ui.draw_text(x + 14, y + 8, "QUICK WARP BOOKMARKS  (Alt+1..5)", 0.38, 0.86, 1.0, 1.0)
    for i = 1, MAX_SLOTS do
        local b = bookmarks[i]
        local row_y = y + 26 + (i - 1) * 17
        local marker = if i == selected_slot then ">" else " "
        local text = string.format("%s [%d] %-12s  %s", marker, i, b.name, format_distance(b))
        if b.saved then
            vise.ui.draw_text(x + 12, row_y, text, 0.92, 0.96, 1.0, 1.0)
        else
            vise.ui.draw_text(x + 12, row_y, text, 0.52, 0.58, 0.68, 0.90)
        end
    end
    vise.ui.draw_text(x + 14, y + 114, status_text, 0.96, 0.80, 0.44, 1.0)
end)
