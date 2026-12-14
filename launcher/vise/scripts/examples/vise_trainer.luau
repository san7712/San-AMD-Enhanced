-- VISE GTA VI showcase trainer using ABI 1.1 native bindings and edge-triggered hotkeys.
-- Safe in offline hosts: logs a single notice and stays idle when natives are unavailable.
-- Hotkeys (they do nothing until you turn them on in SETTINGS below):
--   F4       : Log live clock and player coordinates
--   F5       : Toggle player invincibility (godmode)
--   F6       : Toggle never-wanted + police ignore
--   F7       : Repair current vehicle
--   F8       : Advance game clock by +2 hours
--   F9       : Nudge player +3m upward
--   F10      : Teleport to active map waypoint
--   F11      : Toggle infinite ammo & clip
--   PageUp   : Boost current vehicle forward speed
--   PageDown : Toggle slow-motion time scale (0.3x / 1.0x)

-- Settings: change them here and save; VISE reloads the script by itself.
local SETTINGS = {
    -- The hotkeys above stay off until this is true, so a copy of every example in
    -- scripts\ can't lift the player or slow the game when a key is pressed.
    hotkeys = false,
}

local VK_PAGEUP   = 0x21
local VK_PAGEDOWN = 0x22
local VK_F4  = 0x73
local VK_F5  = 0x74
local VK_F6  = 0x75
local VK_F7  = 0x76
local VK_F8  = 0x77
local VK_F9  = 0x78
local VK_F10 = 0x79
local VK_F11 = 0x7A

if not vise.native.available() then
    vise.log("vise_trainer: natives capability unavailable; trainer idle")
    return
end

local initialized = false
local invincible = false
local never_wanted = false
local infinite_ammo = false
local slow_mo = false
local key_down: { [number]: boolean } = {}

local function key_pressed(vk: number): boolean
    local down = vise.input.is_key_down(vk)
    local was_down = key_down[vk] == true
    key_down[vk] = down
    return down and not was_down
end

local function get_player_ped(): (string?, string?)
    local ok, ped = pcall(vise.native.call, "PLAYER::PLAYER_PED_ID", "->h")
    if not ok then
        return nil, tostring(ped)
    end
    if not vise.native.handle_valid(ped) then
        return nil, "invalid player ped handle"
    end
    return ped, nil
end

local function log_status()
    local clock_text = "n/a"
    local ok_h, hours = pcall(vise.native.call, "CLOCK::GET_CLOCK_HOURS", "->i32")
    local ok_m, minutes = pcall(vise.native.call, "CLOCK::GET_CLOCK_MINUTES", "->i32")
    if ok_h and ok_m then
        clock_text = string.format("%02d:%02d", hours, minutes)
    end

    local pos_text = "n/a"
    local ped, ped_err = get_player_ped()
    if ped then
        local ok_pos, x, y, z = pcall(vise.native.call, "ENTITY::GET_ENTITY_COORDS", "h,b->v3", ped, true)
        if ok_pos then
            pos_text = string.format("(%.2f, %.2f, %.2f)", x, y, z)
        else
            pos_text = "err(" .. tostring(x) .. ")"
        end
    else
        pos_text = "err(" .. tostring(ped_err) .. ")"
    end

    vise.log("vise_trainer: clock=" .. clock_text .. " | pos=" .. pos_text)
end

local function toggle_invincibility()
    local ped, err = get_player_ped()
    if not ped then
        vise.log("vise_trainer: invincibility skipped (" .. tostring(err) .. ")")
        return
    end
    local next_state = not invincible
    local ok, call_err = pcall(vise.native.call, "ENTITY::SET_ENTITY_INVINCIBLE", "h,b->", ped, next_state)
    if ok then
        invincible = next_state
        vise.log("vise_trainer: invincibility=" .. (invincible and "ON" or "OFF"))
    else
        vise.log("vise_trainer: invincibility failed (" .. tostring(call_err) .. ")")
    end
end

local function toggle_never_wanted()
    local next_state = not never_wanted
    local max_level = if next_state then 0 else 6
    local ok, call_err = pcall(vise.native.call, "PLAYER::SET_MAX_WANTED_LEVEL", "i32->", max_level)
    local ped = get_player_ped()
    if ped then
        pcall(vise.native.call, "PLAYER::SET_POLICE_IGNORE_PLAYER", "h,b->", ped, next_state)
        if next_state then
            pcall(vise.native.call, "PLAYER::SET_PLAYER_WANTED_LEVEL", "h,i32->", ped, 0)
        end
    end
    if ok then
        never_wanted = next_state
        vise.log("vise_trainer: never_wanted=" .. (never_wanted and "ON (max=0)" or "OFF (max=6)"))
    else
        vise.log("vise_trainer: never_wanted failed (" .. tostring(call_err) .. ")")
    end
end

local function repair_vehicle()
    local ped, err = get_player_ped()
    if not ped then
        vise.log("vise_trainer: vehicle repair skipped (" .. tostring(err) .. ")")
        return
    end
    local ok_veh, veh = pcall(vise.native.call, "PED::GET_VEHICLE_PED_IS_USING", "h,b->h", ped, false)
    if not ok_veh then
        vise.log("vise_trainer: vehicle lookup failed (" .. tostring(veh) .. ")")
        return
    end
    if not vise.native.handle_valid(veh) then
        vise.log("vise_trainer: player is not in a vehicle")
        return
    end
    local ok_fix, fix_err = pcall(vise.native.call, "VEHICLE::SET_VEHICLE_FIXED", "h->", veh)
    if ok_fix then
        vise.log("vise_trainer: vehicle repaired")
    else
        vise.log("vise_trainer: vehicle repair failed (" .. tostring(fix_err) .. ")")
    end
end

local function advance_clock()
    local ok_h, hours = pcall(vise.native.call, "CLOCK::GET_CLOCK_HOURS", "->i32")
    if not ok_h then
        vise.log("vise_trainer: clock read failed (" .. tostring(hours) .. ")")
        return
    end
    local ok_m, minutes = pcall(vise.native.call, "CLOCK::GET_CLOCK_MINUTES", "->i32")
    local next_hour = (hours + 2) % 24
    local minute = if ok_m then minutes else 0
    local ok_set, set_err = pcall(vise.native.call, "CLOCK::SET_CLOCK_TIME", "i32,i32,i32,b->", next_hour, minute, 0, false)
    if ok_set then
        vise.log(string.format("vise_trainer: clock -> %02d:%02d", next_hour, minute))
    else
        vise.log("vise_trainer: clock update failed (" .. tostring(set_err) .. ")")
    end
end

local function teleport_entity(target: string, x: number, y: number, z: number): (boolean, string?)
    local ok, err = pcall(
        vise.native.call,
        "ENTITY::SET_ENTITY_COORDS_NO_OFFSET",
        "h,v3,b,b,b,f32->",
        target,
        x,
        y,
        z,
        false,
        false,
        false,
        0.0
    )
    if ok then
        return true, nil
    end
    return false, tostring(err)
end

local function nudge_player_up()
    local ped, err = get_player_ped()
    if not ped then
        vise.log("vise_trainer: nudge skipped (" .. tostring(err) .. ")")
        return
    end
    local ok_pos, x, y, z = pcall(vise.native.call, "ENTITY::GET_ENTITY_COORDS", "h,b->v3", ped, true)
    if not ok_pos then
        vise.log("vise_trainer: coords read failed (" .. tostring(x) .. ")")
        return
    end
    local target_z = z + 3.0
    local ok_set, set_err = teleport_entity(ped, x, y, target_z)
    if ok_set then
        vise.log(string.format("vise_trainer: nudged to (%.2f, %.2f, %.2f)", x, y, target_z))
    else
        vise.log("vise_trainer: nudge failed (" .. tostring(set_err) .. ")")
    end
end

local function teleport_to_waypoint()
    local ped, err = get_player_ped()
    if not ped then
        vise.log("vise_trainer: waypoint tp skipped (" .. tostring(err) .. ")")
        return
    end
    local ok_act, active = pcall(vise.native.call, "MAP::IS_WAYPOINT_ACTIVE", "->b")
    if not ok_act or not active then
        vise.log("vise_trainer: no active map waypoint")
        return
    end
    local ok_wp, wx, wy, wz = pcall(vise.native.call, "MAP::_GET_WAYPOINT_COORDS", "->v3")
    if not ok_wp then
        vise.log("vise_trainer: waypoint read failed (" .. tostring(wx) .. ")")
        return
    end
    local target_z = if wz > 1.0 then wz + 1.5 else 35.0
    local entity = ped
    local ok_veh, veh = pcall(vise.native.call, "PED::GET_VEHICLE_PED_IS_USING", "h,b->h", ped, false)
    if ok_veh and vise.native.handle_valid(veh) then
        entity = veh
    end
    local ok_tp, tp_err = teleport_entity(entity, wx, wy, target_z)
    if ok_tp then
        vise.log(string.format("vise_trainer: teleported to waypoint (%.2f, %.2f, %.2f)", wx, wy, target_z))
    else
        vise.log("vise_trainer: waypoint tp failed (" .. tostring(tp_err) .. ")")
    end
end

local function toggle_infinite_ammo()
    local ped, err = get_player_ped()
    if not ped then
        vise.log("vise_trainer: infinite ammo skipped (" .. tostring(err) .. ")")
        return
    end
    local next_state = not infinite_ammo
    local ok1, err1 = pcall(vise.native.call, "WEAPON::_SET_PED_INFINITE_AMMO_ALL", "h,b->", ped, next_state)
    local ok2 = pcall(vise.native.call, "WEAPON::_SET_PED_INFINITE_AMMO_CLIP", "h,b->", ped, next_state)
    if ok1 or ok2 then
        infinite_ammo = next_state
        vise.log("vise_trainer: infinite_ammo=" .. (infinite_ammo and "ON" or "OFF"))
    else
        vise.log("vise_trainer: infinite_ammo failed (" .. tostring(err1) .. ")")
    end
end

local function boost_vehicle()
    local ped, err = get_player_ped()
    if not ped then
        return
    end
    local ok_veh, veh = pcall(vise.native.call, "PED::GET_VEHICLE_PED_IS_USING", "h,b->h", ped, false)
    if not ok_veh or not vise.native.handle_valid(veh) then
        vise.log("vise_trainer: boost requires being in a vehicle")
        return
    end
    local ok_spd, spd_err = pcall(vise.native.call, "VEHICLE::SET_VEHICLE_FORWARD_SPEED", "h,f32,b->", veh, 45.0, false)
    if ok_spd then
        vise.log("vise_trainer: vehicle boosted to 45 m/s")
    else
        vise.log("vise_trainer: vehicle boost failed (" .. tostring(spd_err) .. ")")
    end
end

local function toggle_slow_mo()
    local next_state = not slow_mo
    local scale = if next_state then 0.3 else 1.0
    local ok, err = pcall(vise.native.call, "MISC::SET_TIME_SCALE", "f32->", scale)
    if ok then
        slow_mo = next_state
        vise.log("vise_trainer: time_scale=" .. tostring(scale))
    else
        vise.log("vise_trainer: slow_mo failed (" .. tostring(err) .. ")")
    end
end

local function cleanup_on_unload(reason: string?)
    if vise.native.available() then
        local ped = get_player_ped()
        if invincible and ped then
            pcall(vise.native.call, "ENTITY::SET_ENTITY_INVINCIBLE", "h,b->", ped, false)
        end
        if never_wanted then
            pcall(vise.native.call, "PLAYER::SET_MAX_WANTED_LEVEL", "i32->", 6)
            if ped then
                pcall(vise.native.call, "PLAYER::SET_POLICE_IGNORE_PLAYER", "h,b->", ped, false)
            end
        end
        if infinite_ammo and ped then
            pcall(vise.native.call, "WEAPON::_SET_PED_INFINITE_AMMO_ALL", "h,b->", ped, false)
            pcall(vise.native.call, "WEAPON::_SET_PED_INFINITE_AMMO_CLIP", "h,b->", ped, false)
        end
        if slow_mo then
            pcall(vise.native.call, "MISC::SET_TIME_SCALE", "f32->", 1.0)
        end
    end

    invincible = false
    never_wanted = false
    infinite_ammo = false
    slow_mo = false
    table.clear(key_down)
    vise.log("vise_trainer: restored active toggles on unload (" .. tostring(reason or "unload") .. ")")
end

if type(vise.on_unload) == "function" then
    pcall(vise.on_unload, cleanup_on_unload)
end

vise.on_tick(function()
    if not initialized then
        initialized = true
        log_status()
        if not SETTINGS.hotkeys then
            vise.log("vise_trainer: hotkeys off; set hotkeys = true at the top of vise_trainer.luau to use them")
        end
    elseif SETTINGS.hotkeys and key_pressed(VK_F4) then
        log_status()
    end

    if not SETTINGS.hotkeys then
        return
    end

    if key_pressed(VK_F5) then
        toggle_invincibility()
    end
    if key_pressed(VK_F6) then
        toggle_never_wanted()
    end
    if key_pressed(VK_F7) then
        repair_vehicle()
    end
    if key_pressed(VK_F8) then
        advance_clock()
    end
    if key_pressed(VK_F9) then
        nudge_player_up()
    end
    if key_pressed(VK_F10) then
        teleport_to_waypoint()
    end
    if key_pressed(VK_F11) then
        toggle_infinite_ammo()
    end
    if key_pressed(VK_PAGEUP) then
        boost_vehicle()
    end
    if key_pressed(VK_PAGEDOWN) then
        toggle_slow_mo()
    end
end)
