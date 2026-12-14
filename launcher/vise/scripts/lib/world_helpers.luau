-- VISE Shared World & Atmosphere Helper Module (`scripts/lib/world_helpers.luau`)
-- Pure-Luau reusable clock, weather, ocean Beaufort, and time-scale helpers for
-- GTA VI 1.0.2.1 (VISE C ABI 1.1).
-- Loadable via `local World = require("world_helpers")`.
--
-- Threading Contract:
--   * Pure formatting and preset helpers (`format_clock`, `format_time_scale`,
--     `get_weather_preset`, `weather_label`, `beaufort_label`, `clamp_time_scale`,
--     `clamp_beaufort`) make ZERO native calls and are safe anywhere (init, tick,
--     or `vise.ui.*` render callbacks).
--   * Native-calling helpers (`get_clock`, `set_clock`, `pause_clock`,
--     `is_clock_paused`, `set_weather`, `transition_weather`, `reset_weather`,
--     `trigger_lightning`, `set_ocean_beaufort`, `reset_ocean_beaufort`,
--     `set_time_scale`, `reset_time_scale`) MUST only be called inside `vise.on_tick`.

local WorldHelpers = {}

local dirty = {
    clock_paused = false,
    weather = false,
    ocean_beaufort = false,
    time_scale = false,
}
local unload_registered = false

local function ensure_unload_cleanup()
    if unload_registered then
        return
    end
    if type(vise) == "table" and type(vise.on_unload) == "function" then
        local ok = pcall(vise.on_unload, function()
            WorldHelpers.cleanup_modified()
        end)
        if ok then
            unload_registered = true
        end
    end
end

WorldHelpers.AUTO_BEAUFORT = -1
WorldHelpers.MIN_BEAUFORT = 0
WorldHelpers.MAX_BEAUFORT = 12

WorldHelpers.MIN_TIME_SCALE = 0.05
WorldHelpers.MAX_TIME_SCALE = 1.0
WorldHelpers.DEFAULT_TIME_SCALE = 1.0

export type WeatherPreset = {
    key: string,
    label: string,
    category: string,
}

-- Curated Leonida weather preset names verified against GTA VI 1.0.2.1 loaded weather sets.
WorldHelpers.WEATHER_PRESETS = {
    { key = "sun", label = "Sun", category = "clear" },
    { key = "sunny", label = "Sunny", category = "clear" },
    { key = "clear", label = "Clear", category = "clear" },
    { key = "extrasunny", label = "Extra Sunny", category = "clear" },
    { key = "clouds", label = "Clouds", category = "cloudy" },
    { key = "cloudy", label = "Cloudy", category = "cloudy" },
    { key = "overcast", label = "Overcast", category = "cloudy" },
    { key = "drizzle", label = "Drizzle", category = "wet" },
    { key = "rain", label = "Rain", category = "wet" },
    { key = "hail", label = "Hail", category = "storm" },
    { key = "thunder", label = "Thunder", category = "storm" },
    { key = "thunderstorm", label = "Thunderstorm", category = "storm" },
    { key = "hurricane", label = "Hurricane", category = "storm" },
    { key = "wind", label = "Wind", category = "wind" },
    { key = "fog", label = "Fog", category = "haze" },
    { key = "foggy", label = "Foggy", category = "haze" },
    { key = "misty", label = "Misty", category = "haze" },
    { key = "smog", label = "Smog", category = "haze" },
    { key = "snow", label = "Snow", category = "cold" },
} :: { WeatherPreset }

WorldHelpers.WEATHER_NAMES = {
    "sun",
    "sunny",
    "clear",
    "extrasunny",
    "clouds",
    "cloudy",
    "overcast",
    "drizzle",
    "rain",
    "hail",
    "thunder",
    "thunderstorm",
    "hurricane",
    "wind",
    "fog",
    "foggy",
    "misty",
    "smog",
    "snow",
} :: { string }

local WEATHER_BY_KEY: { [string]: WeatherPreset } = {}
for _, preset in ipairs(WorldHelpers.WEATHER_PRESETS) do
    WEATHER_BY_KEY[preset.key] = preset
end

local BEAUFORT_LABELS: { [number]: string } = {
    [-1] = "Auto",
    [0] = "0 Glassy Calm",
    [1] = "1 Light Air",
    [2] = "2 Light Breeze",
    [3] = "3 Gentle",
    [4] = "4 Moderate",
    [5] = "5 Fresh",
    [6] = "6 Strong",
    [7] = "7 Near Gale",
    [8] = "8 Gale",
    [9] = "9 Strong Gale",
    [10] = "10 Storm",
    [11] = "11 Violent",
    [12] = "12 Hurricane",
}

local function clamp(v: number, lo: number, hi: number): number
    if v ~= v then
        return lo
    end
    if v < lo then
        return lo
    end
    if v > hi then
        return hi
    end
    return v
end

local function clamp_int(v: number, lo: number, hi: number): number
    return math.floor(clamp(v, lo, hi) + 0.5)
end

-- ---------------------------------------------------------------------------
-- 1. Pure-Luau formatting & preset lookup helpers (safe on render thread)
-- ---------------------------------------------------------------------------

-- Clamps an ocean Beaufort scale into [-1..12] (-1 = Auto).
function WorldHelpers.clamp_beaufort(scale: number): number
    if scale ~= scale or scale < 0 then
        return WorldHelpers.AUTO_BEAUFORT
    end
    return clamp_int(scale, WorldHelpers.MIN_BEAUFORT, WorldHelpers.MAX_BEAUFORT)
end

-- Clamps a time-scale multiplier into the safe 1.0.2.1 range [0.05..1.0].
function WorldHelpers.clamp_time_scale(scale: number): number
    if scale ~= scale then
        return WorldHelpers.DEFAULT_TIME_SCALE
    end
    return clamp(scale, WorldHelpers.MIN_TIME_SCALE, WorldHelpers.MAX_TIME_SCALE)
end

-- Looks up a curated Leonida weather preset by name (case-insensitive), or nil.
function WorldHelpers.get_weather_preset(name: string): WeatherPreset?
    if type(name) ~= "string" then
        return nil
    end
    return WEATHER_BY_KEY[string.lower(name)]
end

-- Returns a display-friendly label for a weather preset key.
function WorldHelpers.weather_label(name: string): string
    local preset = WorldHelpers.get_weather_preset(name)
    if preset ~= nil then
        return preset.label
    end
    if type(name) == "string" and #name > 0 then
        return name
    end
    return "Unknown"
end

-- Returns a display-friendly Beaufort ocean sea-state label ("Auto", "0 Glassy Calm", ..., "12 Hurricane").
function WorldHelpers.beaufort_label(scale: number): string
    local safe = WorldHelpers.clamp_beaufort(scale)
    return BEAUFORT_LABELS[safe] or "Auto"
end

-- Formats an in-game clock time as "HH:MM", "HH:MM:SS", or 12-hour "HH:MM AM/PM".
function WorldHelpers.format_clock(
    hours: number,
    minutes: number,
    seconds: number?,
    use_12h: boolean?
): string
    local h = clamp_int(hours or 0, 0, 23)
    local m = clamp_int(minutes or 0, 0, 59)
    if use_12h == true then
        local suffix = if h >= 12 then "PM" else "AM"
        local h12 = h % 12
        if h12 == 0 then
            h12 = 12
        end
        if seconds ~= nil then
            local s = clamp_int(seconds, 0, 59)
            return string.format("%02d:%02d:%02d %s", h12, m, s, suffix)
        end
        return string.format("%02d:%02d %s", h12, m, suffix)
    end
    if seconds ~= nil then
        local s = clamp_int(seconds, 0, 59)
        return string.format("%02d:%02d:%02d", h, m, s)
    end
    return string.format("%02d:%02d", h, m)
end

-- Formats a time-scale multiplier (e.g. "0.50x").
function WorldHelpers.format_time_scale(scale: number): string
    return string.format("%.2fx", WorldHelpers.clamp_time_scale(scale))
end

-- ---------------------------------------------------------------------------
-- 2. Clock natives (call ONLY inside vise.on_tick)
-- ---------------------------------------------------------------------------

-- Reads the live in-game clock -> (ok, hours, minutes, seconds).
function WorldHelpers.get_clock(): (boolean, number, number, number)
    if not vise.native.available() then
        return false, 12, 0, 0
    end
    local ok_h, h = pcall(vise.native.call, "CLOCK::GET_CLOCK_HOURS", "->i32")
    local ok_m, m = pcall(vise.native.call, "CLOCK::GET_CLOCK_MINUTES", "->i32")
    local ok_s, s = pcall(vise.native.call, "CLOCK::GET_CLOCK_SECONDS", "->i32")
    if not ok_h or type(h) ~= "number" then
        return false, 12, 0, 0
    end
    local safe_h = clamp_int(h, 0, 23)
    local safe_m = if ok_m and type(m) == "number" then clamp_int(m, 0, 59) else 0
    local safe_s = if ok_s and type(s) == "number" then clamp_int(s, 0, 59) else 0
    return true, safe_h, safe_m, safe_s
end

-- Sets the in-game clock using the exact 4-cell 1.0.2.1 ABI (`i32,i32,i32,b->`).
function WorldHelpers.set_clock(
    hours: number,
    minutes: number?,
    seconds: number?,
    immediate: boolean?
): boolean
    if not vise.native.available() then
        return false
    end
    local safe_h = clamp_int(hours, 0, 23)
    local safe_m = clamp_int(minutes or 0, 0, 59)
    local safe_s = clamp_int(seconds or 0, 0, 59)
    local snap = if immediate == nil then true else (immediate == true)
    local ok = pcall(
        vise.native.call,
        "CLOCK::SET_CLOCK_TIME",
        "i32,i32,i32,b->",
        safe_h,
        safe_m,
        safe_s,
        snap
    )
    return ok
end

-- Pauses or resumes the in-game clock (`CLOCK::PAUSE_CLOCK`).
function WorldHelpers.pause_clock(paused: boolean): boolean
    if not vise.native.available() then
        return false
    end
    local state = paused == true
    local ok = pcall(vise.native.call, "CLOCK::PAUSE_CLOCK", "b->", state)
    if ok then
        dirty.clock_paused = state
        if state then
            ensure_unload_cleanup()
        end
    end
    return ok
end

-- Queries whether the in-game clock is currently paused -> (ok, is_paused).
function WorldHelpers.is_clock_paused(): (boolean, boolean)
    if not vise.native.available() then
        return false, false
    end
    local ok, paused = pcall(vise.native.call, "CLOCK::_IS_CLOCK_PAUSED", "->b")
    if not ok then
        return false, false
    end
    return true, paused == true
end

-- ---------------------------------------------------------------------------
-- 3. Weather natives (call ONLY inside vise.on_tick)
-- ---------------------------------------------------------------------------

local function resolve_weather_hash(weather_or_hash: any): number?
    if type(weather_or_hash) == "number" then
        return weather_or_hash
    end
    if type(weather_or_hash) == "string" and #weather_or_hash > 0 then
        return vise.joaat(string.lower(weather_or_hash))
    end
    return nil
end

-- Applies a weather state immediately (or blended between two weather types) using
-- the exact 4-cell 1.0.2.1 ABI `MISC::SET_CURR_WEATHER_STATE` (`u32,u32,f32,b->`).
function WorldHelpers.set_weather(
    weather: string | number,
    frozen: boolean?,
    next_weather: (string | number)?,
    blend: number?
): boolean
    if not vise.native.available() then
        return false
    end
    local prev_hash = resolve_weather_hash(weather)
    if prev_hash == nil then
        return false
    end
    local next_hash = if next_weather ~= nil then resolve_weather_hash(next_weather) else prev_hash
    if next_hash == nil then
        next_hash = prev_hash
    end
    local safe_blend = clamp(blend or 0.0, 0.0, 1.0)
    local freeze_flag = if frozen == nil then true else (frozen == true)
    local ok = pcall(
        vise.native.call,
        "MISC::SET_CURR_WEATHER_STATE",
        "u32,u32,f32,b->",
        prev_hash,
        next_hash,
        safe_blend,
        freeze_flag
    )
    if ok then
        dirty.weather = true
        ensure_unload_cleanup()
    end
    return ok
end

-- Smoothly transitions to a weather preset over `transition_sec` seconds using
-- the exact 7-cell 1.0.2.1 ABI `MISC::SET_WEATHER_TYPE` (`u32,b,b,b,f32,b,b->`).
function WorldHelpers.transition_weather(
    weather: string | number,
    transition_sec: number?,
    persist: boolean?
): boolean
    if not vise.native.available() then
        return false
    end
    local weather_hash = resolve_weather_hash(weather)
    if weather_hash == nil then
        return false
    end
    local sec = clamp(transition_sec or 4.0, 0.0, 60.0)
    local immediate = sec <= 0.0
    local keep = persist == true
    local ok = pcall(
        vise.native.call,
        "MISC::SET_WEATHER_TYPE",
        "u32,b,b,b,f32,b,b->",
        weather_hash,
        immediate,
        keep,
        not immediate,
        sec,
        false,
        false
    )
    if ok then
        dirty.weather = true
        ensure_unload_cleanup()
    end
    return ok
end

-- Clears scripted weather overrides and unfreezes live dynamic weather.
function WorldHelpers.reset_weather(): boolean
    if not vise.native.available() then
        return false
    end
    dirty.weather = false
    local ok1 = pcall(vise.native.call, "MISC::CLEAR_OVERRIDE_WEATHER", "->")
    local ok2 = pcall(vise.native.call, "MISC::CLEAR_WEATHER_TYPE_PERSIST", "->")
    local ok3 = pcall(vise.native.call, "MISC::_SET_WEATHER_TYPE_FROZEN", "b->", false)
    return ok1 or ok2 or ok3
end

-- Triggers an instant lightning flash in the sky (`MISC::FORCE_LIGHTNING_FLASH`).
function WorldHelpers.trigger_lightning(): boolean
    if not vise.native.available() then
        return false
    end
    local ok = pcall(vise.native.call, "MISC::FORCE_LIGHTNING_FLASH", "->")
    return ok
end

-- ---------------------------------------------------------------------------
-- 4. Ocean Beaufort scale natives (call ONLY inside vise.on_tick)
-- ---------------------------------------------------------------------------

-- Sets the ocean wave Beaufort scale (0..12) using the exact 2-cell 1.0.2.1 ABI
-- `WATER::_OVERRIDE_OCEAN_BEAUFORT_SCALE` (`i32,b->`). Passing scale < 0 or
-- enabled == false resets to live auto ocean waves.
function WorldHelpers.set_ocean_beaufort(scale: number, enabled: boolean?): boolean
    if not vise.native.available() then
        return false
    end
    if enabled == false or scale ~= scale or scale < 0 then
        return WorldHelpers.reset_ocean_beaufort()
    end
    local safe_scale = clamp_int(scale, WorldHelpers.MIN_BEAUFORT, WorldHelpers.MAX_BEAUFORT)
    local ok = pcall(
        vise.native.call,
        "WATER::_OVERRIDE_OCEAN_BEAUFORT_SCALE",
        "i32,b->",
        safe_scale,
        true
    )
    if ok then
        dirty.ocean_beaufort = true
        ensure_unload_cleanup()
    end
    return ok
end

-- Resets the ocean Beaufort wave override back to live automatic simulation.
function WorldHelpers.reset_ocean_beaufort(): boolean
    if not vise.native.available() then
        return false
    end
    local ok = pcall(
        vise.native.call,
        "WATER::_OVERRIDE_OCEAN_BEAUFORT_SCALE",
        "i32,b->",
        WorldHelpers.AUTO_BEAUFORT,
        false
    )
    dirty.ocean_beaufort = false
    return ok
end

-- ---------------------------------------------------------------------------
-- 5. Time scale / slow-motion natives (call ONLY inside vise.on_tick)
-- ---------------------------------------------------------------------------

-- Sets simulation time scale clamped safely to [0.05..1.0] -> (ok, applied_scale).
function WorldHelpers.set_time_scale(scale: number): (boolean, number)
    local clamped = WorldHelpers.clamp_time_scale(scale)
    if not vise.native.available() then
        return false, clamped
    end
    local ok = pcall(vise.native.call, "MISC::SET_TIME_SCALE", "f32->", clamped)
    if ok then
        dirty.time_scale = clamped ~= WorldHelpers.DEFAULT_TIME_SCALE
        if dirty.time_scale then
            ensure_unload_cleanup()
        end
    end
    return ok, clamped
end

-- Resets simulation time scale back to 1.0x real-time.
function WorldHelpers.reset_time_scale(): boolean
    local ok = WorldHelpers.set_time_scale(WorldHelpers.DEFAULT_TIME_SCALE)
    return ok
end

-- ---------------------------------------------------------------------------
-- 6. Cleanup & unload restoration helpers
-- ---------------------------------------------------------------------------

-- Idempotently restores only the world overrides mutated via this module instance.
function WorldHelpers.cleanup_modified(): boolean
    local had_dirty = dirty.clock_paused or dirty.weather or dirty.ocean_beaufort or dirty.time_scale
    if not had_dirty then
        return true
    end
    local restore_clock = dirty.clock_paused
    local restore_weather = dirty.weather
    local restore_beaufort = dirty.ocean_beaufort
    local restore_scale = dirty.time_scale
    dirty.clock_paused = false
    dirty.weather = false
    dirty.ocean_beaufort = false
    dirty.time_scale = false

    if not vise.native.available() then
        return false
    end
    local all_ok = true
    if restore_clock then
        all_ok = WorldHelpers.pause_clock(false) and all_ok
    end
    if restore_weather then
        all_ok = WorldHelpers.reset_weather() and all_ok
    end
    if restore_beaufort then
        all_ok = WorldHelpers.reset_ocean_beaufort() and all_ok
    end
    if restore_scale then
        all_ok = WorldHelpers.reset_time_scale() and all_ok
    end
    return all_ok
end

-- Idempotently restores all world overrides managed by WorldHelpers to live defaults.
function WorldHelpers.reset_all(): boolean
    dirty.clock_paused = false
    dirty.weather = false
    dirty.ocean_beaufort = false
    dirty.time_scale = false
    if not vise.native.available() then
        return false
    end
    local ok1 = WorldHelpers.pause_clock(false)
    local ok2 = WorldHelpers.reset_weather()
    local ok3 = WorldHelpers.reset_ocean_beaufort()
    local ok4 = WorldHelpers.reset_time_scale()
    return ok1 and ok2 and ok3 and ok4
end

-- Explicitly registers a vise.on_unload handler (idempotent; runs once per module instance).
function WorldHelpers.register_unload_cleanup(restore_all_overrides: boolean?): boolean
    if unload_registered then
        return true
    end
    if type(vise) ~= "table" or type(vise.on_unload) ~= "function" then
        return false
    end
    local ok = pcall(vise.on_unload, function()
        if restore_all_overrides == true then
            WorldHelpers.reset_all()
        else
            WorldHelpers.cleanup_modified()
        end
    end)
    if ok then
        unload_registered = true
    end
    return ok
end

return WorldHelpers
