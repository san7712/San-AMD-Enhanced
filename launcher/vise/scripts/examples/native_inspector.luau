-- VISE Showcase Mod: Native Inspector (Live Entity & Coordinate Dev Toolkit)
-- Developer-focused GTA VI 1.0.2.1 live entity, coordinate, model, vehicle, and
-- protagonist inspector with persistent JSON bookmarks, event snapshots, and
-- collision-streaming bookmark teleportation.
--
-- Controls:
--   F6 : Bookmark current player coords, heading (rad & deg), ped model, vehicle
--        handle/model/speed, and protagonist (Jason/Lucia) into vise.storage
--   F7 : Log crisp telemetry & bookmark summary to vise.log and emit "inspector:snapshot"
--   F8 : Cycle & teleport to saved bookmarks (ground-safe collision streaming)
--
-- Cross-script Event Bus contract:
--   Emits      "inspector:snapshot"   -> { online, protagonist, character_hash, x, y, z,
--                                          heading_rad, heading_deg, ped_handle, ped_model,
--                                          in_vehicle, vehicle_handle, vehicle_model,
--                                          speed_mps, speed_kph, bookmark_count,
--                                          active_bookmark, tag }
--   Emits      "vise.telemetry.event" -> { source, kind, detail, x, y, z }
--   Listens to "inspector:dump"       -> optional string tag or { tag?: string }
--
-- GTA VI 1.0.2.1 binary-verified notes:
--   * ENTITY::GET_ENTITY_HEADING (0x91D0AAF83DCF226A) returns RADIANS; display uses
--     math.deg(heading_rad) and ENTITY::SET_ENTITY_HEADING receives radians directly.
--   * ENTITY::GET_ENTITY_MODEL (0x6DEF2C9A2589560C) returns 64-bit u64 ("0x%016llX").
--   * PLAYER::_GET_PLAYER_CHARACTER_HASH (0x6BB683FC651CCE47) returns joaat32
--     persCharHash: 0x072B3FF4 (player_jason) or 0xD058819F (player_lucia).

local PERSCHAR_JASON = 0x072B3FF4
local PERSCHAR_LUCIA = 0xD058819F

-- Binary-verified Leonida playable map XY clamp bounds (game_scarlett_master.exe 1.0.2.1)
local LEONIDA_MIN_X = -10156.0
local LEONIDA_MAX_X = 4712.0
local LEONIDA_MIN_Y = -8574.0
local LEONIDA_MAX_Y = 10742.0

local MAX_BOOKMARKS = 32
local REFRESH_INTERVAL_S = 0.15
local STREAM_MIN_WAIT_S = 0.20
local STREAM_TIMEOUT_S = 8.0
local STREAM_READY_SAMPLES = 3
local SETTLE_DURATION_S = 0.15

type Bookmark = {
    name: string,
    protagonist: string,
    character_hash: number,
    x: number,
    y: number,
    z: number,
    heading_rad: number,
    heading_deg: number,
    ped_model: string,
    in_vehicle: boolean,
    vehicle_handle: string,
    vehicle_model: string,
    speed_mps: number,
}

type TelemetrySnapshot = {
    online: boolean,
    protagonist: string,
    character_hash: number,
    x: number,
    y: number,
    z: number,
    heading_rad: number,
    heading_deg: number,
    ped_handle: string,
    ped_model: string,
    in_vehicle: boolean,
    vehicle_handle: string,
    vehicle_model: string,
    speed_mps: number,
    speed_kph: number,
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

local function normalize_deg(deg: number): number
    return ((deg % 360.0) + 360.0) % 360.0
end

local function protagonist_name(char_hash: number): string
    if char_hash == PERSCHAR_JASON then
        return "Jason"
    elseif char_hash == PERSCHAR_LUCIA then
        return "Lucia"
    elseif char_hash == 0 then
        return "None"
    end
    return string.format("Other(0x%08X)", char_hash)
end

-- Formats a 16-byte binary ViseHandle into a JSON-safe little-endian lo:hi hex string.
local function format_handle_hex(h: string?): string
    if type(h) ~= "string" or #h ~= 16 then
        return "none"
    end
    local b1, b2, b3, b4, b5, b6, b7, b8, b9, b10, b11, b12, b13, b14, b15, b16 = string.byte(h, 1, 16)
    return string.format(
        "%02X%02X%02X%02X%02X%02X%02X%02X:%02X%02X%02X%02X%02X%02X%02X%02X",
        b8, b7, b6, b5, b4, b3, b2, b1,
        b16, b15, b14, b13, b12, b11, b10, b9
    )
end

local function load_bool(key: string, fallback: boolean): boolean
    local v = vise.storage.get(key)
    if type(v) == "boolean" then
        return v
    end
    return fallback
end

local function load_int(key: string, fallback: number, lo: number, hi: number): number
    local v = vise.storage.get(key)
    if type(v) == "number" then
        return math.floor(clamp(v, lo, hi))
    end
    return fallback
end

local function load_bookmarks(): { Bookmark }
    local raw = vise.storage.get("bookmarks")
    local loaded: { Bookmark } = {}
    if type(raw) == "table" then
        for i = 1, math.min(#raw, MAX_BOOKMARKS) do
            local item = raw[i]
            if type(item) == "table"
                and type(item.x) == "number"
                and type(item.y) == "number"
                and type(item.z) == "number"
            then
                local hdg_rad = if type(item.heading_rad) == "number" then item.heading_rad else 0.0
                local hdg_deg = if type(item.heading_deg) == "number"
                    then item.heading_deg
                    else normalize_deg(math.deg(hdg_rad))
                table.insert(loaded, {
                    name = if type(item.name) == "string" then item.name else ("Bookmark #" .. tostring(i)),
                    protagonist = if type(item.protagonist) == "string" then item.protagonist else "Unknown",
                    character_hash = if type(item.character_hash) == "number" then item.character_hash else 0,
                    x = item.x,
                    y = item.y,
                    z = item.z,
                    heading_rad = hdg_rad,
                    heading_deg = hdg_deg,
                    ped_model = if type(item.ped_model) == "string" then item.ped_model else "0x0",
                    in_vehicle = item.in_vehicle == true,
                    vehicle_handle = if type(item.vehicle_handle) == "string" then item.vehicle_handle else "none",
                    vehicle_model = if type(item.vehicle_model) == "string" then item.vehicle_model else "0x0",
                    speed_mps = if type(item.speed_mps) == "number" then item.speed_mps else 0.0,
                })
            end
        end
    end
    return loaded
end

local bookmarks: { Bookmark } = load_bookmarks()
local active_bookmark = if #bookmarks > 0
    then load_int("active_bookmark", #bookmarks, 1, #bookmarks)
    else 0
local show_hud = load_bool("show_hud", true)

local live: TelemetrySnapshot = {
    online = false,
    protagonist = "Offline",
    character_hash = 0,
    x = 0.0,
    y = 0.0,
    z = 0.0,
    heading_rad = 0.0,
    heading_deg = 0.0,
    ped_handle = "none",
    ped_model = "0x0",
    in_vehicle = false,
    vehicle_handle = "none",
    vehicle_model = "0x0",
    speed_mps = 0.0,
    speed_kph = 0.0,
}

-- Ground-safe streaming teleport state ("idle" | "streaming" | "settling")
local warp_phase = "idle"
local warp_bookmark_index = 0
local warp_target_handle: string? = nil
local warp_is_vehicle = false
local warp_x, warp_y, warp_z = 0.0, 0.0, 0.0
local warp_heading_rad = 0.0
local warp_elapsed_s = 0.0
local warp_settle_s = 0.0
local warp_ready_samples = 0

local refresh_accum_s = 0.0
local pending_bookmark = false
local pending_dump = false
local pending_dump_tag = "hotkey"
local pending_cycle_warp = false
local pending_warp_index: number? = nil
local pending_clear_bookmarks = false
local pending_save_prefs = false
local status_text = "Ready (F6 Bookmark | F7 Dump | F8 Warp)"

local function persist_bookmarks()
    vise.storage.set("bookmarks", bookmarks)
    vise.storage.set("active_bookmark", active_bookmark)
end

local function get_player_ped(): string?
    local ok, ped = pcall(vise.native.call, "PLAYER::GET_PLAYER_PED", "i32->h", 0)
    if not ok or not vise.native.handle_valid(ped) then
        return nil
    end
    return ped
end

local function get_player_vehicle(ped: string): string?
    local ok_v, veh = pcall(vise.native.call, "PED::GET_VEHICLE_PED_IS_USING", "h,b->h", ped, false)
    if ok_v and vise.native.handle_valid(veh) then
        local ok_ex, exists = pcall(vise.native.call, "ENTITY::DOES_ENTITY_EXIST", "h->b", veh)
        if ok_ex and exists then
            return veh
        end
    end
    return nil
end

local function sample_live_telemetry(): boolean
    if not vise.native.available() then
        live.online = false
        live.protagonist = "Offline"
        return false
    end

    local ped = get_player_ped()
    if not ped then
        live.online = false
        live.protagonist = "NoPed"
        live.ped_handle = "none"
        return false
    end

    live.online = true
    live.ped_handle = format_handle_hex(ped)

    local ok_ch, char_hash = pcall(vise.native.call, "PLAYER::_GET_PLAYER_CHARACTER_HASH", "i32->u32", 0)
    if ok_ch and type(char_hash) == "number" then
        live.character_hash = char_hash
        live.protagonist = protagonist_name(char_hash)
    else
        live.character_hash = 0
        live.protagonist = "Unknown"
    end

    local ok_pos, x, y, z = pcall(vise.native.call, "ENTITY::GET_ENTITY_COORDS", "h,b->v3", ped, true)
    if ok_pos and type(x) == "number" and type(y) == "number" and type(z) == "number" then
        live.x = x
        live.y = y
        live.z = z
    end

    local ok_hdg, hdg_rad = pcall(vise.native.call, "ENTITY::GET_ENTITY_HEADING", "h->f32", ped)
    if ok_hdg and type(hdg_rad) == "number" then
        live.heading_rad = hdg_rad
        live.heading_deg = normalize_deg(math.deg(hdg_rad))
    end

    local ok_pm, ped_model = pcall(vise.native.call, "ENTITY::GET_ENTITY_MODEL", "h->u64", ped)
    if ok_pm and type(ped_model) == "string" then
        live.ped_model = ped_model
    end

    local veh = get_player_vehicle(ped)
    if veh ~= nil then
        live.in_vehicle = true
        live.vehicle_handle = format_handle_hex(veh)
        local ok_vm, veh_model = pcall(vise.native.call, "ENTITY::GET_ENTITY_MODEL", "h->u64", veh)
        live.vehicle_model = if ok_vm and type(veh_model) == "string" then veh_model else "0x0"
        local ok_sp, spd = pcall(vise.native.call, "ENTITY::GET_ENTITY_SPEED", "h->f32", veh)
        live.speed_mps = if ok_sp and type(spd) == "number" then spd else 0.0
    else
        live.in_vehicle = false
        live.vehicle_handle = "none"
        live.vehicle_model = "0x0"
        local ok_sp, spd = pcall(vise.native.call, "ENTITY::GET_ENTITY_SPEED", "h->f32", ped)
        live.speed_mps = if ok_sp and type(spd) == "number" then spd else 0.0
    end
    live.speed_kph = live.speed_mps * 3.6
    return true
end

local function save_bookmark()
    if not sample_live_telemetry() then
        status_text = "Cannot bookmark: player ped unavailable"
        vise.log("native_inspector: bookmark skipped (natives/ped unavailable)")
        return
    end

    while #bookmarks >= MAX_BOOKMARKS do
        table.remove(bookmarks, 1)
    end

    local idx = #bookmarks + 1
    local entry: Bookmark = {
        name = string.format("BM #%d (%s)", idx, live.protagonist),
        protagonist = live.protagonist,
        character_hash = live.character_hash,
        x = live.x,
        y = live.y,
        z = live.z,
        heading_rad = live.heading_rad,
        heading_deg = live.heading_deg,
        ped_model = live.ped_model,
        in_vehicle = live.in_vehicle,
        vehicle_handle = live.vehicle_handle,
        vehicle_model = live.vehicle_model,
        speed_mps = live.speed_mps,
    }
    table.insert(bookmarks, entry)
    active_bookmark = #bookmarks
    persist_bookmarks()

    status_text = string.format("Saved %s (%d total)", entry.name, #bookmarks)
    vise.log(
        string.format(
            "native_inspector: bookmarked #%d %s (%.1f, %.1f, %.1f) hdg=%.3frad/%.1fdeg model=%s",
            active_bookmark,
            entry.protagonist,
            entry.x,
            entry.y,
            entry.z,
            entry.heading_rad,
            entry.heading_deg,
            entry.ped_model
        )
    )

    vise.events.emit("vise.telemetry.event", {
        source = "native_inspector",
        kind = "bookmark",
        detail = string.format("#%d %s (%.1f deg)", active_bookmark, entry.protagonist, entry.heading_deg),
        x = entry.x,
        y = entry.y,
        z = entry.z,
    })
end

local function dump_snapshot(tag: string)
    sample_live_telemetry()

    vise.log(
        string.format(
            "native_inspector[%s]: %s pos=(%.2f,%.2f,%.2f) hdg=%.3frad/%.1fdeg ped=%s",
            tag,
            live.protagonist,
            live.x,
            live.y,
            live.z,
            live.heading_rad,
            live.heading_deg,
            live.ped_model
        )
    )
    if live.in_vehicle then
        vise.log(
            string.format(
                "native_inspector[%s]: veh=%s model=%s spd=%.1fm/s(%.1fkph) bookmarks=%d active=%d",
                tag,
                live.vehicle_handle,
                live.vehicle_model,
                live.speed_mps,
                live.speed_kph,
                #bookmarks,
                active_bookmark
            )
        )
    else
        vise.log(
            string.format(
                "native_inspector[%s]: on_foot spd=%.1fm/s(%.1fkph) bookmarks=%d active=%d",
                tag,
                live.speed_mps,
                live.speed_kph,
                #bookmarks,
                active_bookmark
            )
        )
    end

    vise.events.emit("inspector:snapshot", {
        online = live.online,
        protagonist = live.protagonist,
        character_hash = live.character_hash,
        x = live.x,
        y = live.y,
        z = live.z,
        heading_rad = live.heading_rad,
        heading_deg = live.heading_deg,
        ped_handle = live.ped_handle,
        ped_model = live.ped_model,
        in_vehicle = live.in_vehicle,
        vehicle_handle = live.vehicle_handle,
        vehicle_model = live.vehicle_model,
        speed_mps = live.speed_mps,
        speed_kph = live.speed_kph,
        bookmark_count = #bookmarks,
        active_bookmark = active_bookmark,
        tag = tag,
    })

    vise.events.emit("vise.telemetry.event", {
        source = "native_inspector",
        kind = "snapshot",
        detail = string.format("%s %.1fdeg (%d BMs)", live.protagonist, live.heading_deg, #bookmarks),
        x = live.x,
        y = live.y,
        z = live.z,
    })

    status_text = string.format("Dumped snapshot [%s] (%d BMs)", tag, #bookmarks)
end

local function cancel_warp(reason: string)
    if warp_target_handle ~= nil then
        local ok_ex, exists = pcall(vise.native.call, "ENTITY::DOES_ENTITY_EXIST", "h->b", warp_target_handle)
        if ok_ex and exists then
            pcall(vise.native.call, "ENTITY::FREEZE_ENTITY_POSITION", "h,b->", warp_target_handle, false)
        end
    end
    pcall(vise.native.call, "STREAMING::CLEAR_FOCUS", "->")
    warp_phase = "idle"
    warp_target_handle = nil
    warp_ready_samples = 0
    warp_elapsed_s = 0.0
    warp_settle_s = 0.0
    status_text = reason
end

local function begin_bookmark_warp(index: number)
    if #bookmarks == 0 then
        status_text = "No bookmarks saved (press F6)"
        vise.log("native_inspector: no bookmarks to warp to (press F6 first)")
        return
    end

    local idx = ((math.floor(index) - 1) % #bookmarks) + 1
    active_bookmark = idx
    vise.storage.set("active_bookmark", active_bookmark)
    local bm = bookmarks[idx]

    if not vise.native.available() then
        status_text = "Offline: selected " .. bm.name
        return
    end

    local ped = get_player_ped()
    if not ped then
        status_text = "Player ped unavailable"
        return
    end

    if warp_phase ~= "idle" then
        cancel_warp("Switching bookmark...")
    end

    local veh = get_player_vehicle(ped)
    local target = if veh ~= nil then veh else ped

    warp_bookmark_index = idx
    warp_target_handle = target
    warp_is_vehicle = (veh ~= nil)
    warp_x = clamp(bm.x, LEONIDA_MIN_X, LEONIDA_MAX_X)
    warp_y = clamp(bm.y, LEONIDA_MIN_Y, LEONIDA_MAX_Y)
    warp_z = bm.z
    warp_heading_rad = bm.heading_rad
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
    pcall(vise.native.call, "STREAMING::REQUEST_ADDITIONAL_COLLISION_AT_COORD", "v3->", warp_x, warp_y, warp_z)
    pcall(vise.native.call, "STREAMING::REQUEST_COLLISION_AT_COORD", "v3->", warp_x, warp_y, warp_z)

    status_text = string.format("Streaming BM #%d/%d...", idx, #bookmarks)
    vise.log(string.format("native_inspector: streaming collision for %s (%.1f, %.1f, %.1f)", bm.name, warp_x, warp_y, warp_z))
end

local function place_at_bookmark(target: string, fallback_used: boolean)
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

    if warp_is_vehicle then
        pcall(vise.native.call, "VEHICLE::SET_VEHICLE_ON_GROUND_PROPERLY", "h,b,i32,b->b", target, true, 0, true)
    else
        pcall(vise.native.call, "ENTITY::PLACE_ENTITY_ON_GROUND_PROPERLY", "h,b->b", target, false)
    end

    pcall(vise.native.call, "ENTITY::FREEZE_ENTITY_POSITION", "h,b->", target, false)
    warp_phase = "settling"
    warp_settle_s = 0.0
    local bm = bookmarks[warp_bookmark_index]
    local label = if bm ~= nil then bm.name else ("BM #" .. tostring(warp_bookmark_index))
    status_text = if fallback_used then ("Settling (fallback): " .. label) else ("Settling: " .. label)
end

-- Cross-script event: allow any other mod to request a telemetry snapshot dump.
vise.events.on("inspector:dump", function(payload: any)
    pending_dump = true
    if type(payload) == "string" and #payload > 0 then
        pending_dump_tag = string.sub(payload, 1, 24)
    elseif type(payload) == "table" and type(payload.tag) == "string" and #payload.tag > 0 then
        pending_dump_tag = string.sub(payload.tag, 1, 24)
    else
        pending_dump_tag = "event"
    end
end)

if not vise.native.available() then
    status_text = string.format("Offline (%d bookmarks)", #bookmarks)
    vise.log(string.format("native_inspector: offline mode (%d saved bookmarks)", #bookmarks))
else
    vise.log(string.format("native_inspector: ready (F6 Bookmark, F7 Dump, F8 Warp | %d bookmarks)", #bookmarks))
end

vise.on_tick(function(dt: number)
    local step_dt = clamp(if dt > 0.0 then dt else (1.0 / 60.0), 0.001, 0.25)

    if pending_save_prefs then
        pending_save_prefs = false
        vise.storage.set("show_hud", show_hud)
    end

    if pending_clear_bookmarks then
        pending_clear_bookmarks = false
        bookmarks = {}
        active_bookmark = 0
        persist_bookmarks()
        status_text = "Cleared all bookmarks"
        vise.log("native_inspector: cleared all bookmarks")
    end

    if vise.input.just_pressed("F6") then
        pending_bookmark = true
    end
    if vise.input.just_pressed("F7") then
        pending_dump = true
        pending_dump_tag = "F7"
    end
    if vise.input.just_pressed("F8") then
        pending_cycle_warp = true
    end

    if pending_bookmark then
        pending_bookmark = false
        save_bookmark()
    end

    if pending_dump then
        pending_dump = false
        local tag = pending_dump_tag
        pending_dump_tag = "hotkey"
        dump_snapshot(tag)
    end

    if pending_cycle_warp then
        pending_cycle_warp = false
        if #bookmarks > 0 then
            pending_warp_index = (active_bookmark % #bookmarks) + 1
        else
            begin_bookmark_warp(1)
        end
    end

    if pending_warp_index ~= nil then
        local idx = pending_warp_index
        pending_warp_index = nil
        begin_bookmark_warp(idx)
    end

    if not vise.native.available() then
        return
    end

    -- Advance active ground-safe streaming teleport.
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

        pcall(vise.native.call, "STREAMING::REQUEST_ADDITIONAL_COLLISION_AT_COORD", "v3->", warp_x, warp_y, warp_z)

        if warp_elapsed_s >= STREAM_TIMEOUT_S then
            place_at_bookmark(target, true)
            return
        end

        local ok_col, loaded = pcall(
            vise.native.call,
            "ENTITY::HAS_COLLISION_LOADED_AROUND_POSITION",
            "v3->b",
            warp_x,
            warp_y,
            warp_z
        )
        if ok_col and loaded == true then
            warp_ready_samples += 1
        else
            warp_ready_samples = 0
        end

        if warp_ready_samples >= STREAM_READY_SAMPLES and warp_elapsed_s >= STREAM_MIN_WAIT_S then
            place_at_bookmark(target, false)
        end
        return
    elseif warp_phase == "settling" then
        warp_settle_s += step_dt
        if warp_settle_s >= SETTLE_DURATION_S then
            pcall(vise.native.call, "STREAMING::CLEAR_FOCUS", "->")
            local bm = bookmarks[warp_bookmark_index]
            local label = if bm ~= nil then bm.name else ("BM #" .. tostring(warp_bookmark_index))
            warp_phase = "idle"
            warp_target_handle = nil
            warp_ready_samples = 0
            warp_elapsed_s = 0.0
            warp_settle_s = 0.0
            status_text = "Warped: " .. label
            vise.log(string.format("native_inspector: warped to %s (%.1f, %.1f, %.1f)", label, warp_x, warp_y, warp_z))
            vise.events.emit("vise.telemetry.event", {
                source = "native_inspector",
                kind = "warp",
                detail = label,
                x = warp_x,
                y = warp_y,
                z = warp_z,
            })
        end
        return
    end

    refresh_accum_s += step_dt
    if refresh_accum_s >= REFRESH_INTERVAL_S then
        refresh_accum_s = 0.0
        sample_live_telemetry()
    end
end)

vise.ui.on_menu(function()
    vise.ui.push_color("title_bg", 0.08, 0.22, 0.34, 0.96)
    vise.ui.push_color("border", 0.24, 0.82, 0.96, 0.90)
    vise.ui.push_color("button", 0.14, 0.32, 0.44, 0.92)
    vise.ui.push_color("button_hover", 0.24, 0.56, 0.72, 0.96)

    vise.ui.window("Native Inspector (1.0.2.1)", function()
        vise.ui.text(string.format("Protagonist: %s (0x%08X)", live.protagonist, live.character_hash))
        vise.ui.text(string.format("Coords: (%.2f, %.2f, %.2f)", live.x, live.y, live.z))
        vise.ui.text(string.format("Heading: %.3f rad | %.1f deg", live.heading_rad, live.heading_deg))
        vise.ui.text("Ped Model: " .. live.ped_model)
        if live.in_vehicle then
            vise.ui.text(string.format("Vehicle: %s | %.1f kph", live.vehicle_model, live.speed_kph))
        else
            vise.ui.text(string.format("On Foot | %.1f kph", live.speed_kph))
        end
        vise.ui.text("Status: " .. status_text)
        vise.ui.separator()

        if vise.ui.button("Bookmark Now (F6)") then
            pending_bookmark = true
        end
        vise.ui.same_line()
        if vise.ui.button("Dump Snapshot (F7)") then
            pending_dump = true
            pending_dump_tag = "menu"
        end

        if vise.ui.button("Cycle & Warp Bookmark (F8)") then
            pending_cycle_warp = true
        end
        vise.ui.same_line()
        if vise.ui.button("Clear Bookmarks") then
            pending_clear_bookmarks = true
        end

        local next_hud, ch_hud = vise.ui.checkbox("Show Inspector HUD", show_hud)
        if ch_hud then
            show_hud = next_hud
            pending_save_prefs = true
        end

        vise.ui.separator()
        vise.ui.text(string.format("Saved Bookmarks (%d/%d):", #bookmarks, MAX_BOOKMARKS))
        for i = 1, #bookmarks do
            local bm = bookmarks[i]
            local mark = if i == active_bookmark then "* " else ""
            if vise.ui.button(string.format("%s%d. %s (%.0f, %.0f, %.0f)", mark, i, bm.name, bm.x, bm.y, bm.z)) then
                pending_warp_index = i
            end
        end
    end, {
        x = 420,
        y = 48,
        w = 380,
        auto_resize = true,
        bg = { 0.04, 0.08, 0.12, 0.92 },
    })

    vise.ui.pop_color(4)
end)

vise.ui.on_hud(function()
    if not show_hud then
        return
    end

    local x, y, w, h = 24, 112, 344, 82
    vise.ui.draw_rect(x, y, w, h, 0.04, 0.08, 0.12, 0.86, 8.0)
    vise.ui.draw_rect(x, y, w, 3, 0.24, 0.82, 0.96, 0.96, 2.0)

    local header = string.format(
        "INSPECTOR | %s | BMs: %d",
        string.upper(live.protagonist),
        #bookmarks
    )
    vise.ui.draw_text(x + 12, y + 10, header, 0.34, 0.88, 0.98, 1.0)

    local coord_line = string.format(
        "(%.1f, %.1f, %.1f)  %.2frad / %.0fdeg",
        live.x,
        live.y,
        live.z,
        live.heading_rad,
        live.heading_deg
    )
    vise.ui.draw_text(x + 12, y + 30, coord_line, 0.96, 0.96, 0.94, 1.0)

    local footer = if warp_phase ~= "idle"
        then status_text
        elseif live.in_vehicle then string.format("VEH %s | %.0f kph | F6 BM F7 Dump F8 Warp", live.vehicle_model, live.speed_kph)
        else "F6 Bookmark | F7 Dump | F8 Cycle Warp"
    vise.ui.draw_text(x + 12, y + 52, footer, 0.72, 0.86, 0.94, 0.94)
end)
