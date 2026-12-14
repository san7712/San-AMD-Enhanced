-- VISE Shared Vehicle Helper Module (`scripts/lib/vehicle_helpers.luau`)
-- Pure-Luau reusable vehicle telemetry and control helpers for GTA VI 1.0.2.1 (VISE C ABI 1.1).
-- Loadable via `local Vehicle = require("vehicle_helpers")`.
--
-- Threading Contract:
--   * Pure conversion and formatting helpers (`mps_to_kmh`, `mps_to_mph`, `kmh_to_mps`,
--     `mph_to_mps`, `kmh_to_mph`, `mph_to_kmh`, `format_speed`, `format_speed_from_kmh`,
--     `heading_cardinal`, `format_heading`, `format_telemetry`) make ZERO native calls
--     and are safe anywhere (init, tick, or `vise.ui.*` render callbacks).
--   * Native-calling helpers (`current_vehicle`, `is_valid_vehicle`, `get_speed_*`,
--     `set_forward_speed`, `apply_boost`, `is_engine_running`, `is_on_all_wheels`,
--     `get_health`, `get_heading_*`, `clean`, `repair`, `flip_upright`) MUST only be
--     called inside `vise.on_tick`.

local VehicleHelpers = {}

VehicleHelpers.MPS_TO_KMH = 3.6
VehicleHelpers.MPS_TO_MPH = 2.23693629
VehicleHelpers.KMH_TO_MPH = 0.62137119
VehicleHelpers.DEFAULT_MAX_SPEED_MPS = 95.0 -- ~342 km/h (~212 mph)
VehicleHelpers.MIN_FORWARD_SPEED_MPS = -30.0
VehicleHelpers.MAX_FORWARD_SPEED_MPS = 150.0

export type VehicleHealth = {
    ok: boolean,
    engine: number,
    body: number,
    petrol: number,
    dirt: number,
    engine_pct: number,
    body_pct: number,
}

local CARDINALS: { string } = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" }
local RAD_TO_DEG = 180.0 / math.pi

local function clamp(v: number, lo: number, hi: number): number
    if v ~= v or v < lo then
        return lo
    end
    if v > hi then
        return hi
    end
    return v
end

-- ---------------------------------------------------------------------------
-- 1. Pure-Luau unit conversion & telemetry formatting (safe on render thread)
-- ---------------------------------------------------------------------------

function VehicleHelpers.mps_to_kmh(mps: number): number
    return mps * VehicleHelpers.MPS_TO_KMH
end

function VehicleHelpers.mps_to_mph(mps: number): number
    return mps * VehicleHelpers.MPS_TO_MPH
end

function VehicleHelpers.kmh_to_mps(kmh: number): number
    return kmh / VehicleHelpers.MPS_TO_KMH
end

function VehicleHelpers.mph_to_mps(mph: number): number
    return mph / VehicleHelpers.MPS_TO_MPH
end

function VehicleHelpers.kmh_to_mph(kmh: number): number
    return kmh * VehicleHelpers.KMH_TO_MPH
end

function VehicleHelpers.mph_to_kmh(mph: number): number
    return mph / VehicleHelpers.KMH_TO_MPH
end

-- Normalizes a GTA VI radian heading into display degrees in [0, 360).
function VehicleHelpers.rad_to_heading_deg(heading_rad: number): number
    local deg = (heading_rad * RAD_TO_DEG) % 360.0
    if deg < 0.0 then
        deg += 360.0
    end
    return deg
end

-- Returns an 8-point compass cardinal ("N", "NE", ..., "NW") for a radian heading.
function VehicleHelpers.heading_cardinal(heading_rad: number): string
    local deg = VehicleHelpers.rad_to_heading_deg(heading_rad)
    local idx = (math.floor((deg + 22.5) / 45.0) % 8) + 1
    return CARDINALS[idx] or "N"
end

-- Formats a speed in m/s into a human-readable KM/H or MPH string.
function VehicleHelpers.format_speed(speed_mps: number, use_mph: boolean?, decimals: number?): string
    local d = clamp(math.floor(decimals or 1), 0, 3)
    local mag = math.max(0.0, speed_mps)
    local val = if use_mph then VehicleHelpers.mps_to_mph(mag) else VehicleHelpers.mps_to_kmh(mag)
    local unit = if use_mph then "MPH" else "KM/H"
    return string.format("%." .. tostring(d) .. "f %s", val, unit)
end

-- Formats a speed already in km/h into a human-readable KM/H or MPH string.
function VehicleHelpers.format_speed_from_kmh(kmh: number, use_mph: boolean?, decimals: number?): string
    return VehicleHelpers.format_speed(VehicleHelpers.kmh_to_mps(kmh), use_mph, decimals)
end

-- Formats a GTA VI radian heading into degrees + 8-point compass cardinal (e.g. "045 deg NE").
-- A heading that is not a finite number (NaN, infinite) gives "--- deg".
function VehicleHelpers.format_heading(heading_rad: number): string
    local deg = VehicleHelpers.rad_to_heading_deg(heading_rad)
    if deg ~= deg then
        return "--- deg"
    end
    local rounded = math.floor(deg + 0.5) % 360
    return string.format("%03d deg %s", rounded, VehicleHelpers.heading_cardinal(heading_rad))
end

-- Formats combined speed + heading telemetry string (e.g. "124.5 KM/H | 045 deg NE").
function VehicleHelpers.format_telemetry(speed_mps: number, heading_rad: number, use_mph: boolean?): string
    return VehicleHelpers.format_speed(speed_mps, use_mph, 1) .. " | " .. VehicleHelpers.format_heading(heading_rad)
end

-- ---------------------------------------------------------------------------
-- 2. Verified GTA VI 1.0.2.1 native wrappers (call ONLY inside vise.on_tick)
-- ---------------------------------------------------------------------------

-- Returns true if `veh` is a valid 16-byte handle belonging to an existing vehicle entity.
function VehicleHelpers.is_valid_vehicle(veh: any): boolean
    if not vise.native.available() or not vise.native.handle_valid(veh) then
        return false
    end
    local ok_ex, exists = pcall(vise.native.call, "ENTITY::DOES_ENTITY_EXIST", "h->b", veh)
    if not ok_ex or exists ~= true then
        return false
    end
    local ok_veh, is_veh = pcall(vise.native.call, "ENTITY::IS_ENTITY_A_VEHICLE", "h->b", veh)
    return ok_veh and is_veh == true
end

-- Safely returns the player's (or given ped's) active vehicle 16-byte handle, or nil.
function VehicleHelpers.current_vehicle(ped: string?): string?
    if not vise.native.available() then
        return nil
    end
    local target_ped = ped
    if target_ped == nil then
        local ok_p, p = pcall(vise.native.call, "PLAYER::PLAYER_PED_ID", "->h")
        if not ok_p or not vise.native.handle_valid(p) then
            return nil
        end
        target_ped = p
    elseif not vise.native.handle_valid(target_ped) then
        return nil
    end

    local ok_v, veh = pcall(vise.native.call, "PED::GET_VEHICLE_PED_IS_USING", "h,b->h", target_ped, false)
    if not ok_v or not vise.native.handle_valid(veh) then
        return nil
    end
    local ok_ex, exists = pcall(vise.native.call, "ENTITY::DOES_ENTITY_EXIST", "h->b", veh)
    if not ok_ex or exists ~= true then
        return nil
    end
    return veh
end

-- Reads entity speed in m/s -> (ok, speed_mps).
function VehicleHelpers.get_speed_mps(veh: string): (boolean, number)
    if not vise.native.available() or not vise.native.handle_valid(veh) then
        return false, 0.0
    end
    local ok, speed_mps = pcall(vise.native.call, "ENTITY::GET_ENTITY_SPEED", "h->f32", veh)
    if not ok or type(speed_mps) ~= "number" then
        return false, 0.0
    end
    return true, math.max(0.0, speed_mps)
end

-- Reads entity speed in km/h -> (ok, speed_kmh).
function VehicleHelpers.get_speed_kmh(veh: string): (boolean, number)
    local ok, mps = VehicleHelpers.get_speed_mps(veh)
    if not ok then
        return false, 0.0
    end
    return true, VehicleHelpers.mps_to_kmh(mps)
end

-- Reads entity speed in mph -> (ok, speed_mph).
function VehicleHelpers.get_speed_mph(veh: string): (boolean, number)
    local ok, mps = VehicleHelpers.get_speed_mps(veh)
    if not ok then
        return false, 0.0
    end
    return true, VehicleHelpers.mps_to_mph(mps)
end

-- Reads entity heading in RADIANS (GTA VI 1.0.2.1 ABI) -> (ok, heading_rad).
function VehicleHelpers.get_heading_rad(veh: string): (boolean, number)
    if not vise.native.available() or not vise.native.handle_valid(veh) then
        return false, 0.0
    end
    local ok, heading = pcall(vise.native.call, "ENTITY::GET_ENTITY_HEADING", "h->f32", veh)
    if not ok or type(heading) ~= "number" then
        return false, 0.0
    end
    return true, heading
end

-- Reads entity heading converted to display degrees in [0, 360) -> (ok, heading_deg).
function VehicleHelpers.get_heading_deg(veh: string): (boolean, number)
    local ok, rad = VehicleHelpers.get_heading_rad(veh)
    if not ok then
        return false, 0.0
    end
    return true, VehicleHelpers.rad_to_heading_deg(rad)
end

-- Returns true if the vehicle's engine is currently running.
function VehicleHelpers.is_engine_running(veh: string): boolean
    if not vise.native.available() or not vise.native.handle_valid(veh) then
        return false
    end
    local ok, running = pcall(vise.native.call, "VEHICLE::GET_IS_VEHICLE_ENGINE_RUNNING", "h->b", veh)
    return ok and running == true
end

-- Returns true if all wheels of the vehicle are currently in contact with the ground.
function VehicleHelpers.is_on_all_wheels(veh: string): boolean
    if not vise.native.available() or not vise.native.handle_valid(veh) then
        return false
    end
    local ok, wheels = pcall(vise.native.call, "VEHICLE::IS_VEHICLE_ON_ALL_WHEELS", "h->b", veh)
    return ok and wheels == true
end

-- Applies forward speed safely using the exact 4-cell 1.0.2.1 ABI (`h,f32,b->`).
function VehicleHelpers.set_forward_speed(veh: string, speed_mps: number, set_flag: boolean?): boolean
    if not vise.native.available() or not vise.native.handle_valid(veh) then
        return false
    end
    local safe_mps = clamp(speed_mps, VehicleHelpers.MIN_FORWARD_SPEED_MPS, VehicleHelpers.MAX_FORWARD_SPEED_MPS)
    local ok = pcall(
        vise.native.call,
        "VEHICLE::SET_VEHICLE_FORWARD_SPEED",
        "h,f32,b->",
        veh,
        safe_mps,
        set_flag == true
    )
    return ok
end

-- Applies a safe forward speed boost (+delta_mps, capped at max_mps) -> (ok, applied_mps).
function VehicleHelpers.apply_boost(
    veh: string,
    delta_mps: number,
    max_mps: number?,
    require_wheels: boolean?
): (boolean, number)
    if not vise.native.available() or not vise.native.handle_valid(veh) then
        return false, 0.0
    end
    if require_wheels ~= false and not VehicleHelpers.is_on_all_wheels(veh) then
        return false, 0.0
    end
    local ok_spd, current_mps = VehicleHelpers.get_speed_mps(veh)
    if not ok_spd then
        return false, 0.0
    end
    local cap = clamp(max_mps or VehicleHelpers.DEFAULT_MAX_SPEED_MPS, 1.0, VehicleHelpers.MAX_FORWARD_SPEED_MPS)
    local next_mps = clamp(current_mps + delta_mps, 0.0, cap)
    local ok = VehicleHelpers.set_forward_speed(veh, next_mps, false)
    return ok, next_mps
end

-- Reads normalized [0.0..1.0] GTA VI 1.0.2.1 vehicle health and dirt metrics.
function VehicleHelpers.get_health(veh: string): VehicleHealth
    if not vise.native.available() or not vise.native.handle_valid(veh) then
        return {
            ok = false,
            engine = 0.0,
            body = 0.0,
            petrol = 0.0,
            dirt = 0.0,
            engine_pct = 0.0,
            body_pct = 0.0,
        }
    end
    local ok_e, eng = pcall(vise.native.call, "VEHICLE::GET_VEHICLE_ENGINE_HEALTH", "h->f32", veh)
    local ok_b, body = pcall(vise.native.call, "VEHICLE::GET_VEHICLE_BODY_HEALTH", "h->f32", veh)
    local ok_p, petrol = pcall(vise.native.call, "VEHICLE::GET_VEHICLE_PETROL_TANK_HEALTH", "h->f32", veh)
    local ok_d, dirt = pcall(vise.native.call, "VEHICLE::GET_VEHICLE_DIRT_LEVEL", "h->f32", veh)

    local e_val = if ok_e and type(eng) == "number" then eng else 1.0
    local b_val = if ok_b and type(body) == "number" then body else 1.0
    local p_val = if ok_p and type(petrol) == "number" then petrol else 1.0
    local d_val = if ok_d and type(dirt) == "number" then dirt else 0.0

    return {
        ok = ok_e or ok_b,
        engine = e_val,
        body = b_val,
        petrol = p_val,
        dirt = d_val,
        engine_pct = clamp(e_val * 100.0, 0.0, 100.0),
        body_pct = clamp(b_val * 100.0, 0.0, 100.0),
    }
end

-- Washes dirt off the vehicle (sets dirt level to 0.0).
function VehicleHelpers.clean(veh: string): boolean
    if not vise.native.available() or not vise.native.handle_valid(veh) then
        return false
    end
    local ok = pcall(vise.native.call, "VEHICLE::SET_VEHICLE_DIRT_LEVEL", "h,f32->", veh, 0.0)
    return ok
end

-- Performs a full repair (and optional wash + engine restart) using 1.0.2.1 normalized health [0.0..1.0].
function VehicleHelpers.repair(veh: string, clean_dirt: boolean?, restart_engine: boolean?): boolean
    if not vise.native.available() or not vise.native.handle_valid(veh) then
        return false
    end
    local ok_fix = pcall(vise.native.call, "VEHICLE::SET_VEHICLE_FIXED", "h->", veh)
    pcall(vise.native.call, "VEHICLE::SET_VEHICLE_ENGINE_HEALTH", "h,f32->", veh, 1.0)
    pcall(vise.native.call, "VEHICLE::SET_VEHICLE_BODY_HEALTH", "h,f32->", veh, 1.0)
    pcall(vise.native.call, "VEHICLE::SET_VEHICLE_PETROL_TANK_HEALTH", "h,f32->", veh, 1.0)
    if clean_dirt ~= false then
        pcall(vise.native.call, "VEHICLE::SET_VEHICLE_DIRT_LEVEL", "h,f32->", veh, 0.0)
    end
    if restart_engine ~= false then
        pcall(vise.native.call, "VEHICLE::SET_VEHICLE_ENGINE_ON", "h,b,b,b->", veh, true, true, false)
    end
    return ok_fix
end

-- Flips a vehicle upright onto the ground using the exact 5-cell 1.0.2.1 ABI (`h,b,i32,b->b`).
function VehicleHelpers.flip_upright(veh: string): boolean
    if not vise.native.available() or not vise.native.handle_valid(veh) then
        return false
    end
    local ok, placed = pcall(
        vise.native.call,
        "VEHICLE::SET_VEHICLE_ON_GROUND_PROPERLY",
        "h,b,i32,b->b",
        veh,
        true,
        0,
        true
    )
    return ok and placed == true
end

return VehicleHelpers
