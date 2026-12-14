-- VISE Showcase Mod: Leonida Population & Chaos Sandbox
-- Showcases VISE's GTA VI 1.0.2.1 population density controls alongside the new
-- `vise.timer.every`, `vise.joaat`, `vise.mm3_64`, `vise.events`, `vise.storage`,
-- and `vise.ui` runtime APIs.
--
-- Binary-verified 1.0.2.1 mechanics used:
--   * Ghost Town Mode (0x): sweeps ambient vehicles/peds and zeroes per-frame density.
--   * Leonida Rush Hour / 3x Chaos Traffic: raises persistent vehicle caps via
--     VEHICLE::_SET_VEHICLE_DENSITY_MULTIPLIER_CAP (0x5500241FDEFFE663) BEFORE setting
--     per-frame vehicle & unclamped ped density (without raising the persistent cap,
--     consumers 0x0513F348 / 0x04F566B8 silently clamp vehicles to 1.0x!).
--   * Clear Area (100m): invokes exact 4-cell MISC::CLEAR_AREA (`v3,f32,u64->`).
--   * Timed Chaos Events: schedules recurring hurricane wave & weather chaos bursts
--     via `vise.timer.every(...)`, hashing 32-bit weather keys with `vise.joaat(...)`
--     and validating 64-bit vehicle/wildlife showcase model keys with `vise.mm3_64(...)`.
--
-- Controls:
--   NUMPAD4  : Toggle Ghost Town Mode (0x traffic & peds)
--   NUMPAD7  : Toggle Leonida Rush Hour / 3x Chaos Traffic
--   DELETE   : Clear Area (100m around player)
--   MULTIPLY : Toggle Timed Chaos Events (vise.timer.every hurricane & weather waves)
--   DIVIDE   : Clean Restore Normal Population & Natural Weather
--
-- Cross-script Event Bus contract:
--   Emits      "chaos_sandbox:mode_changed"  -> { mode, chaos_mult, timed_events }
--   Emits      "chaos_sandbox:wave"          -> { wave_count, name, weather_hash, beaufort, model_name, model_hash64, model_valid }
--   Emits      "chaos_sandbox:cleared"       -> { radius, clear_count, x, y, z }
--   Emits      "vise.telemetry.event"        -> { source, kind, detail, x, y, z }
--   Listens to "chaos_sandbox:set_mode"      -> "normal" | "ghost_town" | "chaos_3x"
--   Listens to "chaos_sandbox:clear_area"    -> optional number radius (default 100)
--   Listens to "chaos_sandbox:toggle_events" -> optional boolean enable
--   Listens to "chaos_sandbox:set_interval"  -> interval in milliseconds (clamped 50..120000)
--   Listens to "vise.mods.restore_all"       -> restores normal density, cancels timer, restores weather

type ChaosWave = {
    name: string,
    weather_key: string,
    beaufort: number,
    wind: number,
    lightning: boolean,
    showcase_model: string,
}

local CHAOS_WAVES: { ChaosWave } = {
    {
        name = "Hurricane Surge",
        weather_key = "THUNDER",
        beaufort = 12,
        wind = 28.0,
        lightning = true,
        showcase_model = "rhino",
    },
    {
        name = "Tropical Downpour",
        weather_key = "RAIN",
        beaufort = 8,
        wind = 16.0,
        lightning = false,
        showcase_model = "a_c_alligator_01",
    },
    {
        name = "Hail Squall",
        weather_key = "HAIL",
        beaufort = 10,
        wind = 22.0,
        lightning = true,
        showcase_model = "hydra",
    },
    {
        name = "Gale Fogfront",
        weather_key = "FOG",
        beaufort = 6,
        wind = 14.0,
        lightning = false,
        showcase_model = "banshee",
    },
    {
        name = "Leonida Windstorm",
        weather_key = "WIND",
        beaufort = 11,
        wind = 25.0,
        lightning = false,
        showcase_model = "airgator",
    },
    {
        name = "Eye of the Storm",
        weather_key = "SUN",
        beaufort = 2,
        wind = 4.0,
        lightning = false,
        showcase_model = "cheetah2",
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

local function load_mode(key: string, fallback: string): string
    local v = vise.storage.get(key)
    if v == "normal" or v == "ghost_town" or v == "chaos_3x" then
        return v
    end
    return fallback
end

-- Persistent state
local pop_mode = load_mode("pop_mode", "normal")
local chaos_mult = load_number("chaos_mult", 3.0, 1.5, 5.0)
local clear_radius = load_number("clear_radius", 100.0, 20.0, 500.0)
local timed_events_enabled = load_bool("timed_events_enabled", false)
local wave_interval_ms = math.floor(load_number("wave_interval_ms", 12000, 50, 120000))
local show_hud = load_bool("show_hud", true)
local clear_count = math.floor(load_number("clear_count", 0, 0, 1000000))
local wave_count = math.floor(load_number("wave_count", 0, 0, 1000000))

-- Runtime state
local wave_index = 0
local wave_timer_id = 0
local last_wave_name = "Idle"
local last_model_probe = "banshee (" .. vise.mm3_64("banshee") .. ")"
local status_line = "Normal Population (1.0x)"
local weather_override_active = false

-- Queued UI / event commands (executed strictly on the script tick thread)
local pending_mode: string? = nil
local pending_clear_radius: number? = nil
local pending_toggle_events: boolean? = nil
local pending_interval_ms: number? = nil
local pending_restore = false
local pending_save = false

local function save_config()
    vise.storage.set("pop_mode", pop_mode)
    vise.storage.set("chaos_mult", chaos_mult)
    vise.storage.set("clear_radius", clear_radius)
    vise.storage.set("timed_events_enabled", timed_events_enabled)
    vise.storage.set("wave_interval_ms", wave_interval_ms)
    vise.storage.set("show_hud", show_hud)
    vise.storage.set("clear_count", clear_count)
    vise.storage.set("wave_count", wave_count)
end

local function emit_telemetry(kind: string, detail: string, x: number?, y: number?, z: number?)
    vise.events.emit("vise.telemetry.event", {
        source = "chaos_sandbox",
        kind = kind,
        detail = detail,
        x = x or 0.0,
        y = y or 0.0,
        z = z or 0.0,
    })
end

local function emit_mode_changed()
    vise.events.emit("chaos_sandbox:mode_changed", {
        mode = pop_mode,
        chaos_mult = chaos_mult,
        timed_events = timed_events_enabled,
    })
end

local function get_player_coords(): (boolean, number, number, number)
    if not vise.native.available() then
        return false, 0.0, 0.0, 0.0
    end
    local ok_ped, ped = pcall(vise.native.call, "PLAYER::PLAYER_PED_ID", "->h")
    if not ok_ped or not vise.native.handle_valid(ped) then
        return false, 0.0, 0.0, 0.0
    end
    local ok_pos, x, y, z = pcall(vise.native.call, "ENTITY::GET_ENTITY_COORDS", "h,b->v3", ped, true)
    if not ok_pos then
        return false, 0.0, 0.0, 0.0
    end
    return true, x, y, z
end

local function apply_population_mode(next_mode: string)
    if next_mode ~= "normal" and next_mode ~= "ghost_town" and next_mode ~= "chaos_3x" then
        return
    end
    pop_mode = next_mode

    if vise.native.available() then
        if pop_mode == "ghost_town" then
            -- One-shot sweep + zero persistent cap when entering Ghost Town Mode (0x).
            pcall(vise.native.call, "VEHICLE::_SET_VEHICLE_DENSITY_MULTIPLIER_CAP", "f32->", 0.0)
            pcall(vise.native.call, "VEHICLE::_CLEAR_AMBIENT_VEHICLE_POPULATION", "->")
            pcall(vise.native.call, "PED::_CLEAR_ALL_PED_POPULATION", "b,b,b->", true, true, true)
        elseif pop_mode == "chaos_3x" then
            -- CRITICAL 1.0.2.1: Raise persistent caps (0x0A4A7D1C & 0x0A4A7D24) BEFORE setting >1.0x!
            pcall(vise.native.call, "VEHICLE::_SET_VEHICLE_DENSITY_MULTIPLIER_CAP", "f32->", chaos_mult)
            pcall(vise.native.call, "VEHICLE::INSTANTLY_FILL_VEHICLE_POPULATION", "->")
            pcall(vise.native.call, "PED::INSTANTLY_FILL_PED_POPULATION", "->")
        else
            pcall(vise.native.call, "VEHICLE::_SET_VEHICLE_DENSITY_MULTIPLIER_CAP", "f32->", 1.0)
        end
    end

    if pop_mode == "ghost_town" then
        status_line = "Ghost Town Mode (0.0x)"
    elseif pop_mode == "chaos_3x" then
        status_line = string.format("Leonida Rush Hour (%.1fx)", chaos_mult)
    else
        status_line = "Normal Population (1.0x)"
    end

    save_config()
    emit_mode_changed()
    emit_telemetry("mode", status_line)
    vise.log("chaos_sandbox: mode -> " .. status_line)
end

local function execute_clear_area(radius_m: number)
    local r = clamp(radius_m, 10.0, 500.0)
    local ok_pos, px, py, pz = get_player_coords()
    if vise.native.available() and ok_pos then
        -- Exact 4-cell 1.0.2.1 MISC::CLEAR_AREA ABI: (Vec3_16B pos, f32 radius, u64 clearFlagsBitmask).
        pcall(vise.native.call, "MISC::CLEAR_AREA", "v3,f32,u64->", px, py, pz, r, "0x0000000000000000")
    end
    clear_count += 1
    status_line = string.format("Cleared %.0fm radius (#%d)", r, clear_count)
    save_config()
    vise.events.emit("chaos_sandbox:cleared", {
        radius = r,
        clear_count = clear_count,
        x = px,
        y = py,
        z = pz,
    })
    emit_telemetry("clear_area", status_line, px, py, pz)
    vise.log(string.format("chaos_sandbox: cleared %.0fm area around (%.1f, %.1f, %.1f)", r, px, py, pz))
end

local function trigger_chaos_wave()
    wave_index = (wave_index % #CHAOS_WAVES) + 1
    wave_count += 1

    local wave = CHAOS_WAVES[wave_index]
    -- Use built-in 32-bit JOAAT32 hasher for weather keys & 64-bit MM3-64 hasher for model keys.
    local weather_hash = vise.joaat(wave.weather_key)
    local model_hash64 = vise.mm3_64(wave.showcase_model)
    local model_valid = false

    if vise.native.available() then
        weather_override_active = true
        pcall(
            vise.native.call,
            "MISC::SET_WEATHER_TYPE",
            "u32,b,b,b,f32,b,b->",
            weather_hash,
            true,
            true,
            true,
            2.5,
            false,
            false
        )
        pcall(vise.native.call, "WATER::_OVERRIDE_OCEAN_BEAUFORT_SCALE", "i32,b->", wave.beaufort, true)
        pcall(vise.native.call, "MISC::SET_WIND_SPEED", "f32->", wave.wind)
        if wave.lightning then
            pcall(vise.native.call, "MISC::FORCE_LIGHTNING_FLASH", "->")
        end
        local ok_m, valid_m = pcall(vise.native.call, "STREAMING::IS_MODEL_VALID", "u64->b", model_hash64)
        model_valid = ok_m and valid_m == true
    end

    last_wave_name = string.format("%s (B%d)", wave.name, wave.beaufort)
    last_model_probe = string.format("%s (%s)", wave.showcase_model, model_hash64)
    status_line = string.format("Wave #%d: %s", wave_count, wave.name)
    save_config()

    vise.events.emit("chaos_sandbox:wave", {
        wave_count = wave_count,
        name = wave.name,
        weather_key = wave.weather_key,
        weather_hash = weather_hash,
        beaufort = wave.beaufort,
        model_name = wave.showcase_model,
        model_hash64 = model_hash64,
        model_valid = model_valid,
    })
    emit_telemetry("chaos_wave", string.format("%s | %s", last_wave_name, wave.showcase_model))
    vise.log(
        string.format(
            "chaos_sandbox: wave #%d %s (weather=0x%08X B%d model=%s %s)",
            wave_count,
            wave.name,
            weather_hash,
            wave.beaufort,
            wave.showcase_model,
            model_hash64
        )
    )
end

local function stop_chaos_timer()
    if wave_timer_id ~= 0 then
        vise.timer.cancel(wave_timer_id)
        wave_timer_id = 0
    end
end

local function start_chaos_timer()
    stop_chaos_timer()
    wave_timer_id = vise.timer.every(wave_interval_ms, function()
        if timed_events_enabled then
            trigger_chaos_wave()
        end
    end)
end

local function set_timed_events(enabled: boolean)
    timed_events_enabled = enabled
    if enabled then
        start_chaos_timer()
        status_line = string.format("Timed Chaos ON (every %.1fs)", wave_interval_ms / 1000.0)
    else
        stop_chaos_timer()
        status_line = "Timed Chaos OFF"
    end
    save_config()
    emit_mode_changed()
    vise.log("chaos_sandbox: " .. status_line)
end

local function restore_normal_world(reason: string)
    timed_events_enabled = false
    stop_chaos_timer()
    pop_mode = "normal"

    if vise.native.available() then
        pcall(vise.native.call, "VEHICLE::_SET_VEHICLE_DENSITY_MULTIPLIER_CAP", "f32->", 1.0)
        if weather_override_active then
            pcall(vise.native.call, "MISC::CLEAR_OVERRIDE_WEATHER", "->")
            pcall(vise.native.call, "MISC::CLEAR_WEATHER_TYPE_PERSIST", "->")
            pcall(vise.native.call, "MISC::_SET_WEATHER_TYPE_FROZEN", "b->", false)
            pcall(vise.native.call, "WATER::_OVERRIDE_OCEAN_BEAUFORT_SCALE", "i32,b->", -1, false)
            pcall(vise.native.call, "MISC::SET_WIND_SPEED", "f32->", -1.0)
            weather_override_active = false
        end
    end

    last_wave_name = "Restored"
    status_line = "Restored Normal (" .. reason .. ")"
    save_config()
    emit_mode_changed()
    emit_telemetry("restore", status_line)
    vise.log("chaos_sandbox: restored normal population & weather (" .. reason .. ")")
end

-- Start timer on load if persisted enabled.
if timed_events_enabled then
    start_chaos_timer()
end

-- Cross-script event subscriptions (auto-cleaned on reload/unload).
vise.events.on("chaos_sandbox:set_mode", function(payload: any)
    if type(payload) == "string" then
        pending_mode = payload
    elseif type(payload) == "table" and type(payload.mode) == "string" then
        pending_mode = payload.mode
    end
end)

vise.events.on("chaos_sandbox:clear_area", function(payload: any)
    if type(payload) == "number" then
        pending_clear_radius = payload
    elseif type(payload) == "table" and type(payload.radius) == "number" then
        pending_clear_radius = payload.radius
    else
        pending_clear_radius = clear_radius
    end
end)

vise.events.on("chaos_sandbox:toggle_events", function(payload: any)
    if type(payload) == "boolean" then
        pending_toggle_events = payload
    else
        pending_toggle_events = not timed_events_enabled
    end
end)

vise.events.on("chaos_sandbox:set_interval", function(payload: any)
    if type(payload) == "number" then
        pending_interval_ms = clamp(math.floor(payload), 50, 120000)
    end
end)

vise.events.on("vise.mods.restore_all", function()
    pending_restore = true
end)

-- Startup log showcasing built-in vise.joaat + vise.mm3_64 without invoking any natives at init.
local thunder_hash = vise.joaat("THUNDER")
local banshee_hash64 = vise.mm3_64("banshee")
if not vise.native.available() then
    status_line = "Offline (" .. pop_mode .. ")"
    vise.log(
        string.format(
            "chaos_sandbox: offline mode (mode=%s thunder=0x%08X banshee=%s)",
            pop_mode,
            thunder_hash,
            banshee_hash64
        )
    )
else
    vise.log(
        string.format(
            "chaos_sandbox: ready (NUM4 Ghost Town | NUM7 %.1fx Chaos | DEL Clear 100m | * Events | / Restore)",
            chaos_mult
        )
    )
end

vise.on_tick(function(_dt: number)
    if pending_save then
        pending_save = false
        save_config()
    end

    if pending_interval_ms ~= nil then
        wave_interval_ms = pending_interval_ms
        pending_interval_ms = nil
        if timed_events_enabled then
            start_chaos_timer()
        end
        save_config()
    end

    if vise.input.just_pressed("NUMPAD4") then
        pending_mode = if pop_mode == "ghost_town" then "normal" else "ghost_town"
    end
    if vise.input.just_pressed("NUMPAD7") then
        pending_mode = if pop_mode == "chaos_3x" then "normal" else "chaos_3x"
    end
    if vise.input.just_pressed("DELETE") then
        pending_clear_radius = clear_radius
    end
    if vise.input.just_pressed("MULTIPLY") then
        pending_toggle_events = not timed_events_enabled
    end
    if vise.input.just_pressed("DIVIDE") then
        pending_restore = true
    end

    if pending_restore then
        pending_restore = false
        pending_mode = nil
        pending_toggle_events = nil
        restore_normal_world("reset")
    end

    if pending_mode ~= nil then
        local target = pending_mode
        pending_mode = nil
        apply_population_mode(target)
    end

    if pending_clear_radius ~= nil then
        local r = pending_clear_radius
        pending_clear_radius = nil
        execute_clear_area(r)
    end

    if pending_toggle_events ~= nil then
        local enable = pending_toggle_events
        pending_toggle_events = nil
        set_timed_events(enable)
    end

    if not vise.native.available() then
        return
    end

    -- Per-frame population density enforcement (globals reset to 1.0f every frame in 1.0.2.1).
    if pop_mode == "ghost_town" then
        pcall(vise.native.call, "VEHICLE::SET_VEHICLE_DENSITY_MULTIPLIER_THIS_FRAME", "f32->", 0.0)
        pcall(vise.native.call, "VEHICLE::_SET_VEHICLE_DENSITY_MULTIPLIER_ON_ROADS_THIS_FRAME", "f32->", 0.0)
        pcall(vise.native.call, "PED::SET_PED_DENSITY_MULTIPLIER_THIS_FRAME", "f32->", 0.0)
        pcall(vise.native.call, "PED::SET_SCENARIO_PED_DENSITY_MULTIPLIER_THIS_FRAME", "f32->", 0.0)
        pcall(vise.native.call, "PED::_SET_WANDERING_PED_DENSITY_MULTIPLIER_THIS_FRAME", "f32->", 0.0)
    elseif pop_mode == "chaos_3x" then
        -- Keep persistent cap raised and drive unclamped vehicle/road/ped density every frame.
        pcall(vise.native.call, "VEHICLE::_SET_VEHICLE_DENSITY_MULTIPLIER_CAP", "f32->", chaos_mult)
        pcall(vise.native.call, "VEHICLE::SET_VEHICLE_DENSITY_MULTIPLIER_THIS_FRAME", "f32->", chaos_mult)
        pcall(vise.native.call, "VEHICLE::_SET_VEHICLE_DENSITY_MULTIPLIER_ON_ROADS_THIS_FRAME", "f32->", chaos_mult)
        pcall(vise.native.call, "PED::SET_PED_DENSITY_MULTIPLIER_THIS_FRAME", "f32->", chaos_mult)
    end
end)

vise.ui.on_menu(function()
    vise.ui.window("Chaos Sandbox (1.0.2.1)", function()
        vise.ui.text("Status: " .. status_line)
        vise.ui.text(string.format("Wave: %s | Model: %s", last_wave_name, last_model_probe))
        vise.ui.separator()

        if vise.ui.button("Ghost Town Mode (0x) [NUM4]") then
            pending_mode = if pop_mode == "ghost_town" then "normal" else "ghost_town"
        end
        if vise.ui.button("Leonida Rush Hour (3x Chaos) [NUM7]") then
            pending_mode = if pop_mode == "chaos_3x" then "normal" else "chaos_3x"
        end
        if vise.ui.button("Clear Area (100m) [DEL]") then
            pending_clear_radius = clear_radius
        end

        local events_label = if timed_events_enabled
            then "Stop Timed Chaos Events [*]"
            else "Start Timed Chaos Events [*]"
        if vise.ui.button(events_label) then
            pending_toggle_events = not timed_events_enabled
        end
        if vise.ui.button("Restore Normal [/]") then
            pending_restore = true
        end

        vise.ui.separator()
        local new_mult, mult_changed = vise.ui.slider_float("Chaos Traffic Multiplier", chaos_mult, 1.5, 5.0)
        if mult_changed then
            chaos_mult = new_mult
            pending_save = true
        end

        local new_radius, rad_changed = vise.ui.slider_float("Clear Radius (m)", clear_radius, 20.0, 500.0)
        if rad_changed then
            clear_radius = new_radius
            pending_save = true
        end

        local new_hud, hud_changed = vise.ui.checkbox("Show Status HUD", show_hud)
        if hud_changed then
            show_hud = new_hud
            pending_save = true
        end
    end)
end)

vise.ui.on_hud(function()
    if not show_hud then
        return
    end
    local x = 24
    local y = 132
    local w = 310
    local h = 54
    vise.ui.draw_rect(x, y, w, h, 0.07, 0.06, 0.11, 0.84, 8.0)

    local r, g, b = 0.35, 0.90, 0.82
    if pop_mode == "chaos_3x" then
        r, g, b = 1.0, 0.42, 0.25
    elseif pop_mode == "ghost_town" then
        r, g, b = 0.72, 0.78, 0.95
    end
    vise.ui.draw_text(x + 12, y + 8, "CHAOS SANDBOX: " .. status_line, r, g, b, 1.0)
    vise.ui.draw_text(
        x + 12,
        y + 28,
        string.format("Waves: %d (%s) | Clears: %d", wave_count, last_wave_name, clear_count),
        0.85,
        0.88,
        0.92,
        0.95
    )
end)
