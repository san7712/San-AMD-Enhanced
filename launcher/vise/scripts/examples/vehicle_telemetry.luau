-- Vehicle Telemetry, Plate & Runtime Diagnostics HUD (GTA VI 1.0.2.1)
-- Showcases VISE v0.2.0 Luau APIs:
--   - vise.timer.every / vise.timer.after / vise.timer.cancel
--   - vise.mm3_64 (64-bit CModelInfo hash lookup) + vise.joaat_lit (literal CPlateData enum keys)
--   - vise.storage (persistent top speed, odometer, unit preference)
--   - vise.events ("telemetry:snapshot" broadcasts & "telemetry:reset" listener)
--   - vise.version / vise.platform / vise.stats (live runtime tick/timer diagnostics)
--   - Thread-safe vise.ui.on_menu + vise.ui.on_hud (all vise.native.* calls inside vise.on_tick)
--
-- Hotkeys (non-overlapping with other starter pack scripts):
--   F12       : Toggle Telemetry HUD
--   Shift+F12 : Emit & log immediate telemetry snapshot
--   Ctrl+F12  : Reset persistent top speed & odometer records

-- ---------------------------------------------------------------------------
-- 1. Persistent settings & records (vise.storage)
-- ---------------------------------------------------------------------------
local function load_bool(key: string, fallback: boolean): boolean
    local v = vise.storage.get(key)
    return if type(v) == "boolean" then v else fallback
end

local function load_number(key: string, fallback: number): number
    local v = vise.storage.get(key)
    return if type(v) == "number" then v else fallback
end

local show_hud: boolean = load_bool("show_hud", true)
local use_mph: boolean = load_bool("use_mph", false)
local broadcast_sec: number = math.clamp(math.floor(load_number("broadcast_sec", 5)), 1, 60)
local top_speed_kmh: number = math.max(0.0, load_number("top_speed_kmh", 0.0))
local odometer_km: number = math.max(0.0, load_number("odometer_km", 0.0))

-- ---------------------------------------------------------------------------
-- 2. Built-in hash tables (vise.mm3_64 + vise.joaat_lit)
-- ---------------------------------------------------------------------------
local KNOWN_MODELS: { [string]: string } = {}
for _, model_name in {
    "banshee",
    "cheetah",
    "comet2",
    "coquette",
    "dominator",
    "infernus",
    "police",
    "sultan",
    "turismo",
    "vigero",
} do
    KNOWN_MODELS[vise.mm3_64(model_name)] = string.upper(model_name)
end

-- Case-sensitive literal JOAAT32 keys (parEnumData / CPlateData style labels)
local PLATE_STYLE_LABELS: { [number]: { name: string, lit_hash: number } } = {
    [0] = { name = "Leonida Standard", lit_hash = vise.joaat_lit("PlateType_LeonidaStandard") },
    [1] = { name = "Vice Coastal", lit_hash = vise.joaat_lit("PlateType_ViceCoastal") },
    [2] = { name = "Collector Gold", lit_hash = vise.joaat_lit("PlateType_CollectorGold") },
    [3] = { name = "Exempt / Gov", lit_hash = vise.joaat_lit("PlateType_ExemptGov") },
    [4] = { name = "Custom Dark", lit_hash = vise.joaat_lit("PlateType_CustomDark") },
    [5] = { name = "Out-of-State", lit_hash = vise.joaat_lit("PlateType_OutOfState") },
}

local function describe_plate_type(plate_idx: number): (string, number)
    local entry = PLATE_STYLE_LABELS[plate_idx]
    if entry ~= nil then
        return entry.name, entry.lit_hash
    end
    local fallback_key = "PlateType_" .. tostring(plate_idx)
    return "Plate #" .. tostring(plate_idx), vise.joaat_lit(fallback_key)
end

-- ---------------------------------------------------------------------------
-- 3. Cached telemetry & runtime state (read by UI, written by tick/timers)
-- ---------------------------------------------------------------------------
local runtime_info = vise.version()
local runtime_plat = vise.platform()

local in_vehicle = false
local vehicle_label = "ON FOOT"
local vehicle_model_hex = "NONE"
local speed_kmh = 0.0
local engine_running = false
local engine_hp = 0.0
local body_hp = 0.0
local petrol_hp = 0.0
local dirt_level = 0.0
local has_nitrous = false
local nitrous_active = false
local plate_type_idx = -1
local plate_label = "N/A"
local plate_lit_hash = 0

local stat_ticks = 0
local stat_last_us = 0.0
local stat_max_us = 0.0
local stat_timers = 0
local stat_keys = 0

local toast_message: string? = nil
local toast_timer_id: number? = nil
local periodic_timer_id: number? = nil
local records_dirty = false

local pending_emit = false
local pending_reset = false

local function show_toast(msg: string, duration_ms: number?)
    toast_message = msg
    if toast_timer_id ~= nil then
        vise.timer.cancel(toast_timer_id)
        toast_timer_id = nil
    end
    toast_timer_id = vise.timer.after(duration_ms or 2500, function()
        toast_message = nil
        toast_timer_id = nil
    end)
end

local function persist_records()
    vise.storage.set("top_speed_kmh", math.floor(top_speed_kmh * 100.0 + 0.5) / 100.0)
    vise.storage.set("odometer_km", math.floor(odometer_km * 1000.0 + 0.5) / 1000.0)
    records_dirty = false
end

local function emit_snapshot(log_to_host: boolean)
    local payload = {
        in_vehicle = in_vehicle,
        vehicle = vehicle_label,
        model_hash64 = vehicle_model_hex,
        speed_kmh = math.floor(speed_kmh * 10.0 + 0.5) / 10.0,
        top_speed_kmh = math.floor(top_speed_kmh * 10.0 + 0.5) / 10.0,
        odometer_km = math.floor(odometer_km * 100.0 + 0.5) / 100.0,
        engine_running = engine_running,
        engine_hp = math.floor(engine_hp * 10.0 + 0.5) / 10.0,
        body_hp = math.floor(body_hp * 10.0 + 0.5) / 10.0,
        petrol_hp = math.floor(petrol_hp * 10.0 + 0.5) / 10.0,
        has_nitrous = has_nitrous,
        nitrous_active = nitrous_active,
        plate_type = plate_type_idx,
        plate_label = plate_label,
        plate_lit_hash = plate_lit_hash,
    }
    local listeners = vise.events.emit("telemetry:snapshot", payload)
    if log_to_host then
        vise.log(string.format(
            "vehicle_telemetry: %s %.1f km/h (top %.1f, odo %.2f km, plate=%s [0x%08X], listeners=%d)",
            vehicle_label,
            speed_kmh,
            top_speed_kmh,
            odometer_km,
            plate_label,
            plate_lit_hash,
            listeners
        ))
        show_toast("Snapshot emitted (" .. tostring(listeners) .. " listener(s))", 2200)
    end
end

local function reset_records()
    top_speed_kmh = 0.0
    odometer_km = 0.0
    persist_records()
    show_toast("Telemetry records reset", 2200)
    vise.log("vehicle_telemetry: top speed and odometer reset")
end

local function restart_periodic_timer()
    if periodic_timer_id ~= nil then
        vise.timer.cancel(periodic_timer_id)
        periodic_timer_id = nil
    end
    periodic_timer_id = vise.timer.every(broadcast_sec * 1000, function()
        if records_dirty then
            persist_records()
        end
        emit_snapshot(false)
    end)
end

-- ---------------------------------------------------------------------------
-- 4. Cross-script event listener & startup timers
-- ---------------------------------------------------------------------------
vise.events.on("telemetry:reset", function(_payload)
    pending_reset = true
end)

restart_periodic_timer()

vise.log(string.format(
    "vehicle_telemetry: loaded on VISE %s (ABI %d.%d, %s/%s, natives=%s)",
    runtime_info.version,
    runtime_info.abi_major,
    runtime_info.abi_minor,
    runtime_info.engine,
    runtime_plat,
    tostring(vise.native.available())
))

-- ---------------------------------------------------------------------------
-- 5. Tick loop (all vise.native.* calls live here)
-- ---------------------------------------------------------------------------
vise.on_tick(function(dt: number)
    local safe_dt = if dt > 0.0 and dt < 1.0 then dt else 0.0

    if vise.input.just_pressed("F12") then
        if vise.input.is_down("CTRL") then
            pending_reset = true
        elseif vise.input.is_down("SHIFT") then
            pending_emit = true
        else
            show_hud = not show_hud
            vise.storage.set("show_hud", show_hud)
            show_toast(if show_hud then "Telemetry HUD ON" else "Telemetry HUD OFF", 1800)
        end
    end

    if pending_reset then
        pending_reset = false
        reset_records()
    end

    local st = vise.stats()
    stat_ticks = st.ticks
    stat_last_us = st.last_tick_us
    stat_max_us = st.max_tick_us
    stat_timers = st.active_timers
    stat_keys = st.storage_keys

    if not vise.native.available() then
        in_vehicle = false
        vehicle_label = "OFFLINE"
        if pending_emit then
            pending_emit = false
            emit_snapshot(true)
        end
        return
    end

    local ok_ped, ped = pcall(vise.native.call, "PLAYER::PLAYER_PED_ID", "->h")
    if not ok_ped or not vise.native.handle_valid(ped) then
        in_vehicle = false
        vehicle_label = "NO PED"
        return
    end

    local ok_veh, veh = pcall(vise.native.call, "PED::GET_VEHICLE_PED_IS_USING", "h,b->h", ped, false)
    local valid_veh = false
    if ok_veh and vise.native.handle_valid(veh) then
        local ok_ex, exists = pcall(vise.native.call, "ENTITY::DOES_ENTITY_EXIST", "h->b", veh)
        valid_veh = ok_ex and exists == true
    end

    if not valid_veh then
        in_vehicle = false
        vehicle_label = "ON FOOT"
        speed_kmh = 0.0
        has_nitrous = false
        nitrous_active = false
        plate_type_idx = -1
        plate_label = "N/A"
        plate_lit_hash = 0
        if pending_emit then
            pending_emit = false
            emit_snapshot(true)
        end
        return
    end

    in_vehicle = true

    local ok_model, model_hex = pcall(vise.native.call, "ENTITY::GET_ENTITY_MODEL", "h->u64", veh)
    if ok_model and type(model_hex) == "string" then
        vehicle_model_hex = model_hex
        vehicle_label = KNOWN_MODELS[model_hex] or model_hex
    end

    local ok_spd, speed_mps = pcall(vise.native.call, "ENTITY::GET_ENTITY_SPEED", "h->f32", veh)
    if ok_spd and type(speed_mps) == "number" then
        speed_kmh = math.max(0.0, speed_mps * 3.6)
        if speed_kmh > top_speed_kmh then
            top_speed_kmh = speed_kmh
            records_dirty = true
        end
        if speed_mps > 0.25 and safe_dt > 0.0 then
            odometer_km += (speed_mps * safe_dt) / 1000.0
            records_dirty = true
        end
    end

    local ok_run, running = pcall(vise.native.call, "VEHICLE::GET_IS_VEHICLE_ENGINE_RUNNING", "h->b", veh)
    if ok_run then
        engine_running = running == true
    end

    local ok_eh, eh = pcall(vise.native.call, "VEHICLE::GET_VEHICLE_ENGINE_HEALTH", "h->f32", veh)
    if ok_eh and type(eh) == "number" then
        engine_hp = eh
    end

    local ok_bh, bh = pcall(vise.native.call, "VEHICLE::GET_VEHICLE_BODY_HEALTH", "h->f32", veh)
    if ok_bh and type(bh) == "number" then
        body_hp = bh
    end

    local ok_ph, ph = pcall(vise.native.call, "VEHICLE::GET_VEHICLE_PETROL_TANK_HEALTH", "h->f32", veh)
    if ok_ph and type(ph) == "number" then
        petrol_hp = ph
    end

    local ok_dirt, dirt = pcall(vise.native.call, "VEHICLE::GET_VEHICLE_DIRT_LEVEL", "h->f32", veh)
    if ok_dirt and type(dirt) == "number" then
        dirt_level = dirt
    end

    local ok_hn, hn = pcall(vise.native.call, "VEHICLE::_HAS_NITROUS", "h->b", veh)
    if ok_hn then
        has_nitrous = hn == true
    end

    local ok_na, na = pcall(vise.native.call, "VEHICLE::IS_NITROUS_ACTIVE", "h->b", veh)
    if ok_na then
        nitrous_active = na == true
    end

    local ok_pt, pt = pcall(vise.native.call, "VEHICLE::GET_VEHICLE_PLATE_TYPE", "h->i32", veh)
    if ok_pt and type(pt) == "number" then
        plate_type_idx = pt
        plate_label, plate_lit_hash = describe_plate_type(pt)
    end

    if pending_emit then
        pending_emit = false
        emit_snapshot(true)
    end
end)

-- ---------------------------------------------------------------------------
-- 6. Overlay menu & HUD (render thread: read cached state only)
-- ---------------------------------------------------------------------------
local function format_speed(kmh: number): string
    if use_mph then
        return string.format("%.1f MPH", kmh * 0.621371)
    end
    return string.format("%.1f KM/H", kmh)
end

vise.ui.on_menu(function()
    vise.ui.window("Vehicle Telemetry & Diagnostics", function()
        vise.ui.text(string.format("Vehicle: %s (%s)", vehicle_label, if in_vehicle then (if engine_running then "RUN" else "OFF") else "IDLE"))
        vise.ui.text(string.format("Speed: %s  |  Top: %s", format_speed(speed_kmh), format_speed(top_speed_kmh)))
        vise.ui.text(string.format("Odometer: %.2f km  |  Plate: %s", odometer_km, plate_label))
        if in_vehicle then
            vise.ui.text(string.format("Engine %.0f  Body %.0f  Fuel %.0f  Dirt %.1f", engine_hp, body_hp, petrol_hp, dirt_level))
            vise.ui.text(string.format("Nitrous: %s", if nitrous_active then "ACTIVE" elseif has_nitrous then "ARMED" else "NONE"))
        end

        vise.ui.separator()
        local next_hud, hud_changed = vise.ui.checkbox("Show Telemetry HUD (F12)", show_hud)
        if hud_changed then
            show_hud = next_hud
            vise.storage.set("show_hud", show_hud)
        end
        local next_mph, mph_changed = vise.ui.checkbox("Imperial Units (MPH)", use_mph)
        if mph_changed then
            use_mph = next_mph
            vise.storage.set("use_mph", use_mph)
        end
        local next_sec, sec_changed = vise.ui.slider_int("Broadcast Interval (s)", broadcast_sec, 1, 60)
        if sec_changed then
            broadcast_sec = next_sec
            vise.storage.set("broadcast_sec", broadcast_sec)
            restart_periodic_timer()
        end

        if vise.ui.button("Emit Snapshot") then
            pending_emit = true
        end
        vise.ui.same_line()
        if vise.ui.button("Reset Records") then
            pending_reset = true
        end

        vise.ui.separator()
        vise.ui.text(string.format(
            "VISE %s (%s) | Ticks %d | %.1f/%.1f us | Timers %d | Keys %d",
            runtime_info.version,
            runtime_plat,
            stat_ticks,
            stat_last_us,
            stat_max_us,
            stat_timers,
            stat_keys
        ))
    end, { x = 56, y = 56, w = 360, h = 290 })
end)

vise.ui.on_hud(function()
    if not show_hud then
        return
    end
    local x, y, w, h = 24, 96, 300, 92
    vise.ui.draw_rect(x, y, w, h, 0.06, 0.08, 0.13, 0.84, 8.0)
    vise.ui.draw_rect(x, y, 4, h, 0.24, 0.86, 0.92, 0.95, 2.0)

    local header = string.format("TELEMETRY  %s", vehicle_label)
    vise.ui.draw_text(x + 14, y + 10, header, 0.35, 0.92, 0.96, 1.0)
    vise.ui.draw_text(
        x + 14,
        y + 30,
        string.format("%s  |  TOP %s", format_speed(speed_kmh), format_speed(top_speed_kmh)),
        0.95,
        0.97,
        1.0,
        1.0
    )
    vise.ui.draw_text(
        x + 14,
        y + 50,
        string.format("ODO %.2f km  |  PLATE %s", odometer_km, plate_label),
        0.80,
        0.86,
        0.94,
        1.0
    )
    local footer = if toast_message ~= nil
        then toast_message
        else string.format("VISE %s  %.1fus  T:%d", runtime_info.version, stat_last_us, stat_timers)
    vise.ui.draw_text(x + 14, y + 70, footer, 0.96, 0.78, 0.42, 1.0)
end)
