-- VISE Starter Pack: Ped & World Sandbox (Combat Aura, Peacekeeper & Road Warp)
-- Hot-reloadable player/world sandbox mod featuring a toggleable Player Combat Aura,
-- one-key Clear Nearby Threats sweep, Police Ignore / Everyone Friendly controls,
-- live hostile threat radar, and Nearest Road / Navmesh Teleport with a vise.ui.* HUD.
--
-- Controls (zero overlap with freecam, chaos_guns, world_director, vehicle_sandbox):
--   L       : Toggle Player Combat Aura (invincibility, anti-ragdoll, stamina, clean ped, speed)
--   J       : Toggle Peacekeeper Preset (Police Ignore + Everyone Friendly + Wanted Cap 0)
--   K       : Clear Nearby Threats (clears ambient peds in radius + wipes wanted level)
--   N       : Teleport to Nearest Road / Safe Navmesh Node
--   Insert  : Toggle Ped Sandbox HUD overlay
--
-- Cross-script Event Bus contract:
--   Listens to "vise.mods.restore_all" -> clears combat aura, peacekeeper, cop suppression, and density overrides
--
-- Helper pattern:
--   Mirrors the safe native wrappers and make_key_edge() pattern in scripts/lib/vise_helpers.luau.
--
-- Note on PATH::GET_CLOSEST_VEHICLE_NODE_WITH_HEADING:
--   In GTA VI 1.0.2.1 (ABI 1.1), PATH::GET_CLOSEST_VEHICLE_NODE_WITH_HEADING (0x34DBCCABDC3002B3)
--   uses signature `v3,u64,u64,i32->b` where slots +0x10 and +0x18 are raw Vector3* and float*
--   out-pointers. Because VISE's Luau sandbox intentionally blocks raw memory pointers, this
--   script verifies the native resolves in the active 1.0.2.1 profile and performs road-node
--   recovery via pointer-free PATH::IS_POINT_ON_ROAD, PATH::GET_APPROX_HEIGHT_FOR_POINT, and
--   PATH::_FIND_CLOSEST_NAVMESH_POINT (`v3,f32,i32->v3`). For direct out-pointer calls, see
--   examples/cpp-native-mod.

local VK_INSERT = 0x2D
local VK_J = 0x4A
local VK_K = 0x4B
local VK_L = 0x4C
local VK_N = 0x4E

local ROAD_SEARCH_RADII = { 10.0, 22.0, 38.0, 60.0, 90.0 }
local ROAD_SEARCH_DIRS = 8

-- User toggles & tuning
local combat_aura = false
local aura_flee_pulse = false
local aura_move_rate = 1.20
local police_ignore = false
local everyone_friendly = false
local suppress_random_cops = false
local clear_radius = 45.0
local ped_density_mult = 1.0
local show_hud = true

-- Live telemetry (updated inside vise.on_tick, read inside vise.ui.*)
local has_telemetry = false
local has_road_node_native = false
local player_hp = 0
local player_max_hp = 200
local wanted_level = 0
local hostiles_in_range = 0
local hostile_nearby = false
local on_road = false
local threats_cleared_count = 0
local road_warps_count = 0
local status_notice = "Ready (L/J/K/N)"

-- Queued UI actions (flushed safely inside vise.on_tick)
local pending_aura_sync = false
local pending_peace_sync = false
local pending_cops_sync = false
local pending_clear_threats = false
local pending_road_warp = false
local pending_restore = false

local aura_pulse_accum = 0.0

-- ============================================================================
-- Reusable Helpers (aligned with scripts/lib/vise_helpers.luau)
-- ============================================================================

local function clamp(v: number, lo: number, hi: number): number
    if v < lo then
        return lo
    end
    if v > hi then
        return hi
    end
    return v
end

local function make_key_edge(): (number) -> boolean
    local prev_down: { [number]: boolean } = {}
    return function(vk: number): boolean
        local down = vise.input.is_key_down(vk)
        local was_down = prev_down[vk] == true
        prev_down[vk] = down
        return down and not was_down
    end
end

local key_pressed = make_key_edge()

local function player_ped(): string?
    local ok, ped = pcall(vise.native.call, "PLAYER::PLAYER_PED_ID", "->h")
    if not ok or not vise.native.handle_valid(ped) then
        return nil
    end
    return ped
end

local function current_vehicle(ped: string): string?
    local ok_v, veh = pcall(vise.native.call, "PED::GET_VEHICLE_PED_IS_USING", "h,b->h", ped, false)
    if not ok_v or not vise.native.handle_valid(veh) then
        return nil
    end
    local ok_ex, exists = pcall(vise.native.call, "ENTITY::DOES_ENTITY_EXIST", "h->b", veh)
    if not ok_ex or not exists then
        return nil
    end
    return veh
end

local function entity_coords(entity: string): (boolean, number, number, number)
    local ok, x, y, z = pcall(vise.native.call, "ENTITY::GET_ENTITY_COORDS", "h,b->v3", entity, true)
    if not ok then
        return false, 0.0, 0.0, 0.0
    end
    return true, x, y, z
end

local function entity_heading(entity: string): (boolean, number)
    local ok, heading = pcall(vise.native.call, "ENTITY::GET_ENTITY_HEADING", "h->f32", entity)
    if not ok then
        return false, 0.0
    end
    return true, heading
end

local function teleport_entity(entity: string, x: number, y: number, z: number, heading: number?): boolean
    pcall(vise.native.call, "STREAMING::REQUEST_COLLISION_AT_COORD", "v3->", x, y, z)
    local ok = pcall(
        vise.native.call,
        "ENTITY::SET_ENTITY_COORDS_NO_OFFSET",
        "h,v3,b,b,b,f32->",
        entity,
        x,
        y,
        z,
        false,
        false,
        false,
        0.0
    )
    if ok and heading ~= nil then
        pcall(vise.native.call, "ENTITY::SET_ENTITY_HEADING", "h,f32->", entity, heading)
    end
    return ok
end

-- ============================================================================
-- Sandbox Feature Implementations (called strictly inside vise.on_tick)
-- ============================================================================

local function sync_combat_aura(ped: string)
    pcall(vise.native.call, "ENTITY::SET_ENTITY_INVINCIBLE", "h,b->", ped, combat_aura)
    pcall(vise.native.call, "PED::SET_PED_CAN_RAGDOLL", "h,b->", ped, not combat_aura)
    pcall(vise.native.call, "PED::SET_PED_CAN_RAGDOLL_FROM_PLAYER_IMPACT", "h,b->", ped, not combat_aura)

    local ok_idx, pid = pcall(vise.native.call, "PLAYER::GET_PLAYER_INDEX", "->i32")
    if ok_idx then
        pcall(
            vise.native.call,
            "PLAYER::SET_PLAYER_HEALTH_RECHARGE_MULTIPLIER",
            "i32,f32->",
            pid,
            if combat_aura then 5.0 else 1.0
        )
    end

    if combat_aura then
        pcall(vise.native.call, "PED::CLEAR_PED_BLOOD_DAMAGE", "h->", ped)
        pcall(vise.native.call, "PED::CLEAR_PED_ENV_DIRT", "h->", ped)
        pcall(vise.native.call, "PED::CLEAR_PED_WETNESS", "h->", ped)
        pcall(vise.native.call, "PED::CHANGE_PED_STAMINA", "h,f32->b", ped, 100.0)
        status_notice = "Combat Aura ON"
    else
        pcall(vise.native.call, "PED::SET_PED_MOVE_RATE_OVERRIDE", "h,f32->", ped, 1.0)
        status_notice = "Combat Aura OFF"
    end
    vise.log("ped_companions: combat_aura -> " .. (if combat_aura then "ON" else "OFF"))
end

local function sync_peacekeeper(ped: string)
    pcall(vise.native.call, "PLAYER::SET_POLICE_IGNORE_PLAYER", "h,b->", ped, police_ignore)
    pcall(vise.native.call, "PLAYER::SET_EVERYONE_IGNORE_PLAYER", "h,b->", ped, everyone_friendly)
    pcall(vise.native.call, "PLAYER::SET_MAX_WANTED_LEVEL", "i32->", if police_ignore then 0 else 6)
    if police_ignore then
        pcall(vise.native.call, "PLAYER::CLEAR_PLAYER_WANTED_LEVEL", "h->", ped)
    end

    if police_ignore and everyone_friendly then
        status_notice = "Peacekeeper ON"
    elseif police_ignore then
        status_notice = "Police Ignore ON"
    elseif everyone_friendly then
        status_notice = "Everyone Friendly ON"
    else
        status_notice = "Peacekeeper OFF"
    end
    vise.log(
        string.format(
            "ped_companions: police_ignore=%s everyone_friendly=%s",
            tostring(police_ignore),
            tostring(everyone_friendly)
        )
    )
end

local function clear_nearby_threats(ped: string)
    local ok_pos, px, py, pz = entity_coords(ped)
    if not ok_pos then
        status_notice = "Coords unavailable"
        return
    end
    local ok_clr = pcall(
        vise.native.call,
        "MISC::CLEAR_AREA_OF_PEDS",
        "v3,f32,b,b,b->",
        px,
        py,
        pz,
        clear_radius,
        false,
        false,
        false
    )
    pcall(vise.native.call, "PLAYER::CLEAR_PLAYER_WANTED_LEVEL", "h->", ped)
    pcall(vise.native.call, "PED::CLEAR_PED_BLOOD_DAMAGE", "h->", ped)

    if ok_clr then
        threats_cleared_count += 1
        status_notice = string.format("Cleared %.0fm radius", clear_radius)
        vise.log(string.format("ped_companions: cleared nearby peds within %.0fm", clear_radius))
    else
        status_notice = "Clear sweep failed"
    end
end

local function find_nearest_road_or_navmesh(px: number, py: number, pz: number): (boolean, number, number, number, string)
    -- Ring search using pointer-free PATH::IS_POINT_ON_ROAD + PATH::GET_APPROX_HEIGHT_FOR_POINT.
    local step_angle = (math.pi * 2.0) / ROAD_SEARCH_DIRS
    for _, radius in ipairs(ROAD_SEARCH_RADII) do
        for i = 0, ROAD_SEARCH_DIRS - 1 do
            local angle = i * step_angle
            local cx = px + math.cos(angle) * radius
            local cy = py + math.sin(angle) * radius
            local ok_h, approx_z = pcall(vise.native.call, "PATH::GET_APPROX_HEIGHT_FOR_POINT", "f32,f32->f32", cx, cy)
            local cz = if ok_h and approx_z > -100.0 and approx_z < 2000.0 then approx_z else pz
            local ok_rd, is_road = pcall(vise.native.call, "PATH::IS_POINT_ON_ROAD", "v3->b", cx, cy, cz)
            if ok_rd and is_road then
                return true, cx, cy, cz + 0.5, "road"
            end
        end
    end

    -- Fallback: value-returning navmesh lookup (no raw Vector3* out-pointer required).
    local ok_nav, nx, ny, nz = pcall(
        vise.native.call,
        "PATH::_FIND_CLOSEST_NAVMESH_POINT",
        "v3,f32,i32->v3",
        px,
        py,
        pz,
        120.0,
        0
    )
    if ok_nav and (math.abs(nx) > 0.01 or math.abs(ny) > 0.01 or math.abs(nz) > 0.01) then
        return true, nx, ny, nz + 0.5, "navmesh"
    end
    return false, 0.0, 0.0, 0.0, "none"
end

local function teleport_to_nearest_road(ped: string)
    local ok_pos, px, py, pz = entity_coords(ped)
    if not ok_pos then
        status_notice = "Coords unavailable"
        return
    end

    local found, tx, ty, tz, source = find_nearest_road_or_navmesh(px, py, pz)
    if not found then
        status_notice = "No road/navmesh within 120m"
        vise.log("ped_companions: no nearby road or navmesh node found")
        return
    end

    local veh = current_vehicle(ped)
    local target = veh or ped
    local ok_hdg, hdg = entity_heading(target)
    local warped = teleport_entity(target, tx, ty, tz, if ok_hdg then hdg else nil)
    if warped then
        if not veh then
            pcall(vise.native.call, "ENTITY::PLACE_ENTITY_ON_GROUND_PROPERLY", "h,b->b", target, false)
        end
        road_warps_count += 1
        status_notice = string.format("Warped (%s)", source)
        vise.log(string.format("ped_companions: snapped to %s at (%.1f, %.1f, %.1f)", source, tx, ty, tz))
    else
        status_notice = "Road warp failed"
    end
end

-- ============================================================================
-- Initialization & Tick Loop
-- ============================================================================

local function restore_all(reason: string, ped: string?)
    combat_aura = false
    aura_flee_pulse = false
    police_ignore = false
    everyone_friendly = false
    suppress_random_cops = false
    ped_density_mult = 1.0
    aura_pulse_accum = 0.0
    pending_aura_sync = false
    pending_peace_sync = false
    pending_cops_sync = false
    pending_clear_threats = false
    pending_road_warp = false

    if vise.native.available() then
        if ped ~= nil then
            sync_combat_aura(ped)
            sync_peacekeeper(ped)
        end
        pcall(vise.native.call, "PED::SET_CREATE_RANDOM_COPS", "b->", true)
    end

    status_notice = "Restored"
    vise.log("ped_companions: restored default ped & world state (" .. reason .. ")")
end

vise.events.on("vise.mods.restore_all", function()
    pending_restore = true
end)

if not vise.native.available() then
    status_notice = "Offline (natives unavailable)"
    vise.log("ped_companions: loaded in offline mode (natives unavailable)")
else
    has_road_node_native = vise.native.resolve("PATH::GET_CLOSEST_VEHICLE_NODE_WITH_HEADING") ~= nil
    vise.log(
        "ped_companions: ready (L Aura | J Peacekeeper | K Clear | N Road | road_node_native="
            .. (if has_road_node_native then "resolved" else "missing")
            .. ")"
    )
end

vise.on_tick(function(dt: number)
    if not vise.native.available() then
        if pending_restore then
            pending_restore = false
            restore_all("restore_all", nil)
        end
        return
    end

    local step_dt = clamp(if dt > 0.0 then dt else (1.0 / 60.0), 0.001, 0.25)

    if key_pressed(VK_INSERT) then
        show_hud = not show_hud
    end

    local ped = player_ped()
    if pending_restore then
        pending_restore = false
        restore_all("restore_all", ped)
    end

    if not ped then
        has_telemetry = false
        return
    end

    -- Edge-triggered hotkeys
    if key_pressed(VK_L) then
        combat_aura = not combat_aura
        pending_aura_sync = true
    end

    if key_pressed(VK_J) then
        local enable_peace = not (police_ignore and everyone_friendly)
        police_ignore = enable_peace
        everyone_friendly = enable_peace
        pending_peace_sync = true
    end

    if key_pressed(VK_K) then
        pending_clear_threats = true
    end

    if key_pressed(VK_N) then
        pending_road_warp = true
    end

    -- Flush queued state changes & actions
    if pending_aura_sync then
        pending_aura_sync = false
        sync_combat_aura(ped)
    end

    if pending_peace_sync then
        pending_peace_sync = false
        sync_peacekeeper(ped)
    end

    if pending_cops_sync then
        pending_cops_sync = false
        pcall(vise.native.call, "PED::SET_CREATE_RANDOM_COPS", "b->", not suppress_random_cops)
        vise.log("ped_companions: random_cops -> " .. (if suppress_random_cops then "SUPPRESSED" else "NORMAL"))
    end

    if pending_clear_threats then
        pending_clear_threats = false
        clear_nearby_threats(ped)
    end

    if pending_road_warp then
        pending_road_warp = false
        teleport_to_nearest_road(ped)
    end

    -- Per-frame effects
    if combat_aura then
        if math.abs(aura_move_rate - 1.0) > 0.01 then
            pcall(vise.native.call, "PED::SET_PED_MOVE_RATE_OVERRIDE", "h,f32->", ped, aura_move_rate)
        end
        if aura_flee_pulse then
            pcall(vise.native.call, "PLAYER::SET_ALL_NEUTRAL_RANDOM_PEDS_FLEE_THIS_FRAME", "h->", ped)
        end
        aura_pulse_accum += step_dt
        if aura_pulse_accum >= 0.5 then
            aura_pulse_accum = 0.0
            pcall(vise.native.call, "PED::CHANGE_PED_STAMINA", "h,f32->b", ped, 100.0)
            pcall(vise.native.call, "PED::CLEAR_PED_BLOOD_DAMAGE", "h->", ped)
        end
    else
        aura_pulse_accum = 0.0
    end

    if math.abs(ped_density_mult - 1.0) > 0.01 then
        pcall(vise.native.call, "PED::SET_PED_DENSITY_MULTIPLIER_THIS_FRAME", "f32->", ped_density_mult)
    end

    -- Sample live player & threat telemetry
    local ok_hp, hp = pcall(vise.native.call, "ENTITY::GET_ENTITY_HEALTH", "h->i32", ped)
    if ok_hp then
        player_hp = hp
        has_telemetry = true
    end

    local ok_mhp, max_hp = pcall(vise.native.call, "ENTITY::GET_ENTITY_MAX_HEALTH", "h->i32", ped)
    if ok_mhp and max_hp > 0 then
        player_max_hp = max_hp
    end

    local ok_wl, wl = pcall(vise.native.call, "PLAYER::GET_PLAYER_WANTED_LEVEL", "h->i32", ped)
    if ok_wl then
        wanted_level = wl
    end

    local ok_pos, px, py, pz = entity_coords(ped)
    if ok_pos then
        local ok_cnt, cnt = pcall(
            vise.native.call,
            "PED::COUNT_PEDS_IN_COMBAT_WITH_TARGET_WITHIN_RADIUS",
            "h,v3,f32,i32->i32",
            ped,
            px,
            py,
            pz,
            clear_radius,
            0
        )
        if ok_cnt then
            hostiles_in_range = math.max(0, cnt)
        end

        local ok_host, near_hostile = pcall(
            vise.native.call,
            "PED::IS_ANY_HOSTILE_PED_NEAR_POINT",
            "h,v3,f32->b",
            ped,
            px,
            py,
            pz,
            clear_radius
        )
        if ok_host then
            hostile_nearby = near_hostile == true
        end

        local ok_rd, road_flag = pcall(vise.native.call, "PATH::IS_POINT_ON_ROAD", "v3->b", px, py, pz)
        if ok_rd then
            on_road = road_flag == true
        end
    end
end)

-- ============================================================================
-- Overlay Menu & Screen-Space HUD (read cached state, queue mutations only)
-- ============================================================================

vise.ui.on_menu(function()
    vise.ui.push_color("title_bg", 0.16, 0.10, 0.28, 0.96)
    vise.ui.push_color("border", 0.68, 0.48, 1.00, 0.86)
    vise.ui.push_color("button", 0.22, 0.14, 0.38, 0.92)
    vise.ui.push_color("button_hover", 0.56, 0.36, 0.92, 0.96)

    vise.ui.window("Ped & World Sandbox", function()
        vise.ui.text(
            string.format(
                "Status: %s  |  Road Node Native: %s",
                status_notice,
                if has_road_node_native then "OK" else "OFFLINE"
            )
        )
        vise.ui.text(
            string.format(
                "HP: %d/%d  |  Wanted: %d  |  Hostiles: %d  |  Road: %s",
                player_hp,
                player_max_hp,
                wanted_level,
                hostiles_in_range,
                if on_road then "YES" else "NO"
            )
        )
        vise.ui.text(string.format("Sweeps: %d  |  Road Warps: %d", threats_cleared_count, road_warps_count))
        vise.ui.separator()

        if vise.ui.button("Clear Threats (K)") then
            pending_clear_threats = true
        end
        vise.ui.same_line()
        if vise.ui.button("Snap to Road (N)") then
            pending_road_warp = true
        end

        local next_aura, aura_changed = vise.ui.checkbox("Combat Aura: God + Anti-Ragdoll (L)", combat_aura)
        if aura_changed then
            combat_aura = next_aura
            pending_aura_sync = true
        end

        aura_flee_pulse = vise.ui.checkbox("Aura Flee Pulse (Neutral Peds Scatter)", aura_flee_pulse)

        local next_pol, pol_changed = vise.ui.checkbox("Police Ignore Player (J)", police_ignore)
        if pol_changed then
            police_ignore = next_pol
            pending_peace_sync = true
        end

        local next_fr, fr_changed = vise.ui.checkbox("Everyone Friendly / Ignore Player (J)", everyone_friendly)
        if fr_changed then
            everyone_friendly = next_fr
            pending_peace_sync = true
        end

        local next_cops, cops_changed = vise.ui.checkbox("Suppress Random Cops", suppress_random_cops)
        if cops_changed then
            suppress_random_cops = next_cops
            pending_cops_sync = true
        end

        clear_radius = vise.ui.slider_float("Clear / Threat Radius (m)", clear_radius, 15.0, 120.0)
        aura_move_rate = vise.ui.slider_float("Aura Move Rate", aura_move_rate, 1.00, 1.60)
        ped_density_mult = vise.ui.slider_float("Ped Density (1.0 = normal)", ped_density_mult, 0.00, 2.00)
        show_hud = vise.ui.checkbox("Show Sandbox HUD (Insert)", show_hud)
    end, {
        x = 828,
        y = 52,
        w = 368,
        h = 355,
        bg = { 0.08, 0.05, 0.13, 0.92 },
    })

    vise.ui.pop_color(4)
end)

vise.ui.on_hud(function()
    if not show_hud then
        return
    end

    local x = 24
    local y = 368
    local w = 316
    local h = 88

    local acc_r, acc_g, acc_b = 0.56, 0.44, 0.96
    local badge_mode = "IDLE"
    if not has_telemetry then
        acc_r, acc_g, acc_b = 0.52, 0.56, 0.68
        badge_mode = "OFFLINE"
    elseif hostile_nearby or hostiles_in_range > 0 then
        acc_r, acc_g, acc_b = 1.00, 0.34, 0.36
        badge_mode = string.format("THREATS: %d", hostiles_in_range)
    elseif combat_aura then
        acc_r, acc_g, acc_b = 0.72, 0.46, 1.00
        badge_mode = "AURA ACTIVE"
    elseif police_ignore or everyone_friendly then
        acc_r, acc_g, acc_b = 0.24, 0.92, 0.66
        badge_mode = "PEACEFUL"
    end

    vise.ui.draw_rect(x, y, w, h, 0.06, 0.05, 0.10, 0.84, 8.0)
    vise.ui.draw_rect(x, y, 4, h, acc_r, acc_g, acc_b, 0.96, 2.0)
    vise.ui.draw_line(x + 12, y + 26, x + w - 12, y + 26, acc_r, acc_g, acc_b, 0.42, 1.0)

    vise.ui.draw_text(x + 14, y + 7, "PED SANDBOX  |  " .. badge_mode, acc_r, acc_g, acc_b, 1.0)
    vise.ui.draw_text(
        x + 14,
        y + 33,
        string.format(
            "HP %d/%d  |  Stars %d  |  Road %s",
            player_hp,
            player_max_hp,
            wanted_level,
            if on_road then "YES" else "NO"
        ),
        0.94,
        0.96,
        1.00,
        1.0
    )
    vise.ui.draw_text(
        x + 14,
        y + 52,
        string.format(
            "Aura %s | Friendly %s | PolIgn %s",
            if combat_aura then "ON" else "OFF",
            if everyone_friendly then "ON" else "OFF",
            if police_ignore then "ON" else "OFF"
        ),
        0.78,
        0.82,
        0.92,
        0.95
    )
    vise.ui.draw_text(
        x + 14,
        y + 69,
        "L Aura | J Peace | K Clear | N Road | Ins HUD",
        0.68,
        0.72,
        0.84,
        0.92
    )
end)
