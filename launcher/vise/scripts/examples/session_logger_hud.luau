-- VISE Showcase Mod: Session Telemetry HUD & Favorite Warp Book
-- Demonstrates cross-script communication via vise.events (auto-cleaned on reload),
-- persistent favorite warp spots via vise.storage, and friendly hotkeys via vise.input.
--
-- Controls:
--   F3                 : Toggle HUD overlay visibility (persisted)
--   NUMPAD0            : Save current coordinates + heading to next favorite warp slot
--   NUMPAD1 / 2 / 3    : Warp player (or current vehicle) to Favorite Spot 1 / 2 / 3
--   NUMPAD9            : Undo last warp (return to previous coordinates)
--
-- Cross-script Event Bus contract:
--   Listens to "vise.telemetry.event" -> { source, kind, detail, x?, y?, z? }
--   Listens to "vise.warp.request"    -> { x, y, z, heading_rad?, label? }
--   Emits      "vise.session.heartbeat" every 5s -> { elapsed_s, distance_m, events_seen, warp_count }
--
-- GTA VI 1.0.2.1 note:
--   ENTITY::GET_ENTITY_HEADING returns RADIANS (converted to degrees only for HUD display).

local MAX_WARPS = 8
local MAX_FEED_LINES = 5

type WarpSpot = {
    name: string,
    x: number,
    y: number,
    z: number,
    heading_rad: number,
}

type FeedEntry = {
    source: string,
    kind: string,
    detail: string,
}

local function load_bool(key: string, fallback: boolean): boolean
    local v = vise.storage.get(key)
    if type(v) == "boolean" then
        return v
    end
    return fallback
end

local function load_warps(): { WarpSpot }
    local raw = vise.storage.get("warps")
    local loaded: { WarpSpot } = {}
    if type(raw) == "table" then
        for i = 1, math.min(#raw, MAX_WARPS) do
            local item = raw[i]
            if type(item) == "table"
                and type(item.name) == "string"
                and type(item.x) == "number"
                and type(item.y) == "number"
                and type(item.z) == "number"
            then
                local hdg = if type(item.heading_rad) == "number" then item.heading_rad else 0.0
                table.insert(loaded, {
                    name = item.name,
                    x = item.x,
                    y = item.y,
                    z = item.z,
                    heading_rad = hdg,
                })
            end
        end
    end
    return loaded
end

local show_hud = load_bool("show_hud", true)
local warps: { WarpSpot } = load_warps()
local feed: { FeedEntry } = {}

local events_seen = 0
local session_time_s = 0.0
local heartbeat_accum_s = 0.0
local total_distance_m = 0.0

local has_pos = false
local cur_x, cur_y, cur_z = 0.0, 0.0, 0.0
local cur_heading_rad = 0.0
local cur_speed_mps = 0.0
local clock_h, clock_m = 0, 0

local undo_spot: WarpSpot? = nil
local pending_save_spot = false
local pending_warp_index: number? = nil
local pending_warp_target: WarpSpot? = nil
local pending_undo = false
local status_line = "Telemetry ready"

local function push_feed(source: string, kind: string, detail: string)
    events_seen += 1
    table.insert(feed, 1, {
        source = source,
        kind = kind,
        detail = detail,
    })
    while #feed > MAX_FEED_LINES do
        table.remove(feed)
    end
end

local function persist_warps()
    vise.storage.set("warps", warps)
end

local function save_current_spot(custom_name: string?)
    if not has_pos then
        status_line = "No live position yet"
        return
    end
    local slot_name = custom_name or ("Spot #" .. tostring(#warps + 1))
    local entry: WarpSpot = {
        name = slot_name,
        x = cur_x,
        y = cur_y,
        z = cur_z,
        heading_rad = cur_heading_rad,
    }
    if #warps >= MAX_WARPS then
        table.remove(warps, 1)
    end
    table.insert(warps, entry)
    persist_warps()
    status_line = string.format("Saved %s (%.1f, %.1f, %.1f)", slot_name, cur_x, cur_y, cur_z)
    push_feed("session_hud", "warp_save", slot_name)
    vise.log("session_logger_hud: " .. status_line)
end

local function delete_spot(index: number)
    if index >= 1 and index <= #warps then
        local removed = table.remove(warps, index)
        persist_warps()
        if removed then
            status_line = "Removed " .. removed.name
        end
    end
end

local function compass_label(deg: number): string
    local norm = deg % 360.0
    local dirs = { "N", "NW", "W", "SW", "S", "SE", "E", "NE" }
    local idx = (math.floor((norm + 22.5) / 45.0) % 8) + 1
    return dirs[idx]
end

local function get_move_target(): (string?, string?)
    local ok_p, ped = pcall(vise.native.call, "PLAYER::PLAYER_PED_ID", "->h")
    if not ok_p or not vise.native.handle_valid(ped) then
        return nil, nil
    end
    local ok_v, veh = pcall(vise.native.call, "PED::GET_VEHICLE_PED_IS_USING", "h,b->h", ped, false)
    if ok_v and vise.native.handle_valid(veh) then
        local ok_ex, exists = pcall(vise.native.call, "ENTITY::DOES_ENTITY_EXIST", "h->b", veh)
        if ok_ex and exists then
            return ped, veh
        end
    end
    return ped, ped
end

local function warp_to_spot(spot: WarpSpot, record_undo: boolean)
    local _ped, target = get_move_target()
    if not target then
        status_line = "Warp failed (no entity)"
        return
    end
    if record_undo and has_pos then
        undo_spot = {
            name = "Undo",
            x = cur_x,
            y = cur_y,
            z = cur_z,
            heading_rad = cur_heading_rad,
        }
    end
    pcall(vise.native.call, "STREAMING::REQUEST_COLLISION_AT_COORD", "v3->", spot.x, spot.y, spot.z)
    local ok = pcall(
        vise.native.call,
        "ENTITY::SET_ENTITY_COORDS_NO_OFFSET",
        "h,v3,b,b,b,f32->",
        target,
        spot.x,
        spot.y,
        spot.z,
        false,
        false,
        false,
        0.0
    )
    if ok then
        pcall(vise.native.call, "ENTITY::SET_ENTITY_HEADING", "h,f32->", target, spot.heading_rad)
        status_line = "Warped -> " .. spot.name
        push_feed("session_hud", "warp", spot.name)
        vise.log(string.format("session_logger_hud: warped to %s (%.1f, %.1f, %.1f)", spot.name, spot.x, spot.y, spot.z))
    else
        status_line = "Warp native failed"
    end
end

-- Subscribe to cross-script telemetry events (auto-unregistered on hot-reload).
vise.events.on("vise.telemetry.event", function(payload: any)
    if type(payload) == "table" then
        local src = if type(payload.source) == "string" then payload.source else "mod"
        local kind = if type(payload.kind) == "string" then payload.kind else "event"
        local detail = if type(payload.detail) == "string" then payload.detail else ""
        push_feed(src, kind, detail)
    elseif type(payload) == "string" then
        push_feed("external", "msg", payload)
    end
end)

-- Allow peer mods to request a safe teleport through this script's tick loop.
vise.events.on("vise.warp.request", function(payload: any)
    if type(payload) == "table"
        and type(payload.x) == "number"
        and type(payload.y) == "number"
        and type(payload.z) == "number"
    then
        pending_warp_target = {
            name = if type(payload.label) == "string" then payload.label else "Event Warp",
            x = payload.x,
            y = payload.y,
            z = payload.z,
            heading_rad = if type(payload.heading_rad) == "number" then payload.heading_rad else cur_heading_rad,
        }
    end
end)

if not vise.native.available() then
    status_line = "Offline telemetry"
    vise.log(string.format("session_logger_hud: offline mode (saved_warps=%d)", #warps))
else
    vise.log(string.format("session_logger_hud: ready (saved_warps=%d | F3 HUD, NUMPAD0 save, NUMPAD1-3 warp)", #warps))
end

vise.on_tick(function(dt: number)
    local step_dt = if dt > 0.0 then math.min(dt, 0.25) else (1.0 / 60.0)
    session_time_s += step_dt
    heartbeat_accum_s += step_dt

    if vise.input.just_pressed("F3") then
        show_hud = not show_hud
        vise.storage.set("show_hud", show_hud)
        status_line = if show_hud then "HUD visible" else "HUD hidden"
    end

    if vise.input.just_pressed("NUMPAD0") then
        pending_save_spot = true
    end
    if vise.input.just_pressed("NUMPAD1") and #warps >= 1 then
        pending_warp_index = 1
    end
    if vise.input.just_pressed("NUMPAD2") and #warps >= 2 then
        pending_warp_index = 2
    end
    if vise.input.just_pressed("NUMPAD3") and #warps >= 3 then
        pending_warp_index = 3
    end
    if vise.input.just_pressed("NUMPAD9") and undo_spot ~= nil then
        pending_undo = true
    end

    if heartbeat_accum_s >= 5.0 then
        heartbeat_accum_s = 0.0
        vise.events.emit("vise.session.heartbeat", {
            elapsed_s = math.floor(session_time_s),
            distance_m = math.floor(total_distance_m),
            events_seen = events_seen,
            warp_count = #warps,
        })
    end

    if not vise.native.available() then
        pending_save_spot = false
        pending_warp_index = nil
        pending_warp_target = nil
        pending_undo = false
        return
    end

    local _ped, target = get_move_target()
    if target then
        local ok_c, x, y, z = pcall(vise.native.call, "ENTITY::GET_ENTITY_COORDS", "h,b->v3", target, true)
        if ok_c then
            if has_pos then
                local dx = x - cur_x
                local dy = y - cur_y
                local dz = z - cur_z
                local dist = math.sqrt(dx * dx + dy * dy + dz * dz)
                if dist < 120.0 then
                    total_distance_m += dist
                end
            end
            cur_x, cur_y, cur_z = x, y, z
            has_pos = true
        end

        -- GTA VI 1.0.2.1 ENTITY::GET_ENTITY_HEADING returns RADIANS.
        local ok_h, hdg_rad = pcall(vise.native.call, "ENTITY::GET_ENTITY_HEADING", "h->f32", target)
        if ok_h then
            cur_heading_rad = hdg_rad
        end

        local ok_s, spd = pcall(vise.native.call, "ENTITY::GET_ENTITY_SPEED", "h->f32", target)
        if ok_s then
            cur_speed_mps = spd
        end
    end

    local ok_ch, hh = pcall(vise.native.call, "CLOCK::GET_CLOCK_HOURS", "->i32")
    local ok_cm, mm = pcall(vise.native.call, "CLOCK::GET_CLOCK_MINUTES", "->i32")
    if ok_ch and ok_cm then
        clock_h, clock_m = hh, mm
    end

    if pending_save_spot then
        pending_save_spot = false
        save_current_spot(nil)
    end

    if pending_undo then
        pending_undo = false
        if undo_spot ~= nil then
            local back = undo_spot
            undo_spot = nil
            warp_to_spot(back, false)
        end
    elseif pending_warp_index ~= nil then
        local idx = pending_warp_index
        pending_warp_index = nil
        if idx >= 1 and idx <= #warps then
            warp_to_spot(warps[idx], true)
        end
    elseif pending_warp_target ~= nil then
        local spot = pending_warp_target
        pending_warp_target = nil
        warp_to_spot(spot, true)
    end
end)

vise.ui.on_menu(function()
    vise.ui.push_color("title_bg", 0.16, 0.14, 0.30, 0.96)
    vise.ui.push_color("border", 0.62, 0.44, 0.98, 0.90)
    vise.ui.push_color("button", 0.24, 0.20, 0.44, 0.92)
    vise.ui.push_color("button_hover", 0.42, 0.32, 0.72, 0.96)

    vise.ui.window("Session Telemetry & Warps", function()
        local heading_deg = math.deg(cur_heading_rad) % 360.0
        vise.ui.text(string.format("Clock %02d:%02d | %.1f km/h | Hdg %.0f deg (%s)", clock_h, clock_m, cur_speed_mps * 3.6, heading_deg, compass_label(heading_deg)))
        vise.ui.text(string.format("Pos: (%.1f, %.1f, %.1f) | Travel: %.0f m", cur_x, cur_y, cur_z, total_distance_m))
        vise.ui.text("Status: " .. status_line)

        local next_hud, ch_hud = vise.ui.checkbox("Show Telemetry HUD (F3)", show_hud)
        if ch_hud then
            show_hud = next_hud
            vise.storage.set("show_hud", show_hud)
        end

        vise.ui.separator()
        if vise.ui.button("Save Current Spot (NUMPAD0)") then
            pending_save_spot = true
        end
        vise.ui.same_line()
        if vise.ui.button("Undo Last Warp (NUMPAD9)") then
            pending_undo = true
        end

        vise.ui.text(string.format("Saved Favorite Spots (%d/%d):", #warps, MAX_WARPS))
        for i = 1, #warps do
            local spot = warps[i]
            if vise.ui.button(string.format("Warp: %s (%.0f, %.0f, %.0f)", spot.name, spot.x, spot.y, spot.z)) then
                pending_warp_index = i
            end
            vise.ui.same_line()
            if vise.ui.button("X##del_" .. tostring(i)) then
                delete_spot(i)
                break
            end
        end

        vise.ui.separator()
        vise.ui.text(string.format("Cross-Script Event Feed (%d total):", events_seen))
        if #feed == 0 then
            vise.ui.text("  (waiting for vise.telemetry.event)")
        else
            for i = 1, #feed do
                local item = feed[i]
                vise.ui.text(string.format("  [%s] %s: %s", item.source, item.kind, item.detail))
            end
        end
    end, {
        x = 376,
        y = 320,
        w = 360,
        auto_resize = true,
        bg = { 0.07, 0.06, 0.12, 0.90 },
    })

    vise.ui.pop_color(4)
end)

vise.ui.on_hud(function()
    if not show_hud then
        return
    end
    local x, y, w = 24, 222, 290
    local h = 64 + #feed * 16
    vise.ui.draw_rect(x, y, w, h, 0.06, 0.05, 0.11, 0.84, 8.0)
    vise.ui.draw_line(x + 8, y + 4, x + w - 8, y + 4, 0.62, 0.44, 0.98, 0.95, 2.5)

    local heading_deg = math.deg(cur_heading_rad) % 360.0
    vise.ui.draw_text(
        x + 12,
        y + 12,
        string.format("TELEMETRY %02d:%02d | %.0f km/h | %s %.0f", clock_h, clock_m, cur_speed_mps * 3.6, compass_label(heading_deg), heading_deg),
        0.78,
        0.66,
        1.0,
        1.0
    )
    vise.ui.draw_text(
        x + 12,
        y + 30,
        string.format("Warps:%d | Events:%d | %.0fm", #warps, events_seen, total_distance_m),
        0.88,
        0.92,
        0.98,
        0.95
    )

    for i = 1, #feed do
        local item = feed[i]
        vise.ui.draw_text(
            x + 12,
            y + 48 + (i - 1) * 16,
            string.format("> %s.%s: %s", item.source, item.kind, item.detail),
            0.70,
            0.88,
            0.96,
            0.92
        )
    end
end)
