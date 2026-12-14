-- VISE Showcase Mod: Safe Path A Protagonist Switcher (Jason <-> Lucia)
-- Binary-verified GTA VI 1.0.2.1 protagonist switcher built strictly around the
-- safe synchronous Path A sequence in docs/re-deep/player-swap-and-mods-1.0.2.1.md.
--
-- Controls:
--   F9 (default, configurable via vise.storage "swap_hotkey") : Swap to partner protagonist
--
-- Cross-script Event Bus contract:
--   Emits      "protagonist:swapped"  -> { from, to, from_hash, to_hash, swap_count,
--                                          method, resolve_source }
--   Emits      "vise.telemetry.event" -> { source, kind, detail }
--   Listens to "protagonist:swap"     -> nil (toggle partner) | "jason" | "lucia"
--                                        | { target?: "jason" | "lucia" }
--
-- GTA VI 1.0.2.1 binary-verified architecture:
--   * Uses ONLY safe Path A: PLAYER::_CHANGE_PLAYER_TO_PED (0x0AB768C90340657C)
--     with exact 5 args (0, targetPed, false, false, false) -> CPlayerSwitchMgr::ChangePlayerToPed
--     -> real swap core (0x01EBA830) with ZERO scrThread TLS handle risk.
--   * Resolves current/partner via:
--       PLAYER::_GET_PLAYER_CHARACTER_HASH           (0x6BB683FC651CCE47) -> u32
--       PLAYER::_GET_PARTNER_PLAYER_CHARACTER_HASH   (0xD619914E19AA62DD) -> u32
--       PLAYER::_GET_PARTNER_PED                     (0xDA47D31E9BE29968) -> Ped
--       PERSCHAR::_IS_PERSISTENT_CHARACTER_ENTITY_READY (0xCD0642905E055F22) -> BOOL
--       PERSCHAR::_QUERY_PERSCHAR_INDEX_FROM_HASH    (0xCFF4391AEED220A9) -> PersChar
--       PERSCHAR::_GET_PERSCHAR_PED_INDEX            (0x9351E011CE38F58E) -> Ped
--       PLAYER::_GET_PLAYER_CHARACTER_SWAP_ACTIVE    (0xDDDB538E4C474272) -> BOOL
--       PLAYER::_IS_PROTAGONIST_PED_READY_FOR_SWITCH (0x317FC19343F91A7B) -> BOOL
--   * Protagonist persCharHash constants (joaat32):
--       player_jason = 0x072B3FF4
--       player_lucia = 0xD058819F

local PERSCHAR_JASON = 0x072B3FF4
local PERSCHAR_LUCIA = 0xD058819F

local HOTKEY_PRESETS: { string } = { "F9", "F10", "F11", "TAB" }
local POLL_INTERVAL_S = 0.25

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

local function opposite_protagonist(char_hash: number): number
    if char_hash == PERSCHAR_JASON then
        return PERSCHAR_LUCIA
    end
    return PERSCHAR_JASON
end

local function load_bool(key: string, fallback: boolean): boolean
    local v = vise.storage.get(key)
    if type(v) == "boolean" then
        return v
    end
    return fallback
end

local function load_nonneg_int(key: string, fallback: number): number
    local v = vise.storage.get(key)
    if type(v) == "number" and v >= 0 then
        return math.floor(v)
    end
    return fallback
end

local function load_hotkey(): string
    local v = vise.storage.get("swap_hotkey")
    if type(v) == "string" and #v > 0 and #v <= 16 then
        return string.upper(v)
    end
    return "F9"
end

local swap_hotkey = load_hotkey()
local swap_count = load_nonneg_int("swap_count", 0)
local show_hud = load_bool("show_hud", true)

local current_hash = 0
local current_name = "Offline"
local partner_hash = 0
local partner_name = "Unknown"
local partner_spawned = false
local partner_ready = false

local poll_accum_s = 0.0
local pending_swap = false
local pending_target_hash: number? = nil
local pending_cycle_hotkey = false
local pending_save_prefs = false
local status_text = "Ready (" .. swap_hotkey .. " to swap)"

local function save_state()
    vise.storage.set("swap_hotkey", swap_hotkey)
    vise.storage.set("swap_count", swap_count)
    vise.storage.set("show_hud", show_hud)
    if current_name == "Jason" or current_name == "Lucia" then
        vise.storage.set("last_protagonist", current_name)
    end
end

local function entity_exists(handle: string?): boolean
    if not vise.native.handle_valid(handle) then
        return false
    end
    local ok, exists = pcall(vise.native.call, "ENTITY::DOES_ENTITY_EXIST", "h->b", handle)
    return ok and exists == true
end

-- Resolves a spawned target protagonist Ped via Partner Ped first, then live PersChar lookup.
local function resolve_target_ped(target_hash: number, active_partner_hash: number): (string?, string)
    if active_partner_hash == target_hash then
        local ok_p, ped = pcall(vise.native.call, "PLAYER::_GET_PARTNER_PED", "->h")
        if ok_p and entity_exists(ped) then
            return ped, "partner_ped"
        end
    end

    local ok_ready, pc_ready = pcall(
        vise.native.call,
        "PERSCHAR::_IS_PERSISTENT_CHARACTER_ENTITY_READY",
        "u32->b",
        target_hash
    )
    if not ok_ready or pc_ready == true then
        local ok_pc, pc = pcall(
            vise.native.call,
            "PERSCHAR::_QUERY_PERSCHAR_INDEX_FROM_HASH",
            "u32->h",
            target_hash
        )
        if ok_pc and vise.native.handle_valid(pc) then
            local ok_ped, ped = pcall(vise.native.call, "PERSCHAR::_GET_PERSCHAR_PED_INDEX", "h->h", pc)
            if ok_ped and entity_exists(ped) then
                return ped, "perschar_lookup"
            end
        end
    end

    return nil, "not_spawned"
end

local function refresh_protagonist_state()
    if not vise.native.available() then
        current_name = "Offline"
        partner_name = "Offline"
        partner_spawned = false
        partner_ready = false
        return
    end

    local ok_cur, cur = pcall(vise.native.call, "PLAYER::_GET_PLAYER_CHARACTER_HASH", "i32->u32", 0)
    if ok_cur and type(cur) == "number" then
        current_hash = cur
        current_name = protagonist_name(cur)
    else
        current_hash = 0
        current_name = "Unknown"
    end

    local ok_part, part = pcall(vise.native.call, "PLAYER::_GET_PARTNER_PLAYER_CHARACTER_HASH", "->u32")
    if ok_part and type(part) == "number" and part ~= 0 and part ~= current_hash then
        partner_hash = part
    else
        partner_hash = opposite_protagonist(current_hash)
    end
    partner_name = protagonist_name(partner_hash)

    local target_ped = resolve_target_ped(partner_hash, if ok_part and type(part) == "number" then part else 0)
    if target_ped ~= nil then
        partner_spawned = true
        local ok_sw, is_ready = pcall(
            vise.native.call,
            "PLAYER::_IS_PROTAGONIST_PED_READY_FOR_SWITCH",
            "h->b",
            target_ped
        )
        partner_ready = ok_sw and is_ready == true
    else
        partner_spawned = false
        partner_ready = false
    end
end

local function attempt_path_a_swap(explicit_target: number?)
    if not vise.native.available() then
        status_text = "Offline: natives unavailable"
        vise.log("protagonist_switcher: swap skipped (offline mode)")
        return
    end

    local ok_act, swap_active = pcall(vise.native.call, "PLAYER::_GET_PLAYER_CHARACTER_SWAP_ACTIVE", "->b")
    if ok_act and swap_active == true then
        status_text = "Swap already in progress"
        vise.log("protagonist_switcher: swap already active; skipping")
        return
    end

    local ok_cur, cur = pcall(vise.native.call, "PLAYER::_GET_PLAYER_CHARACTER_HASH", "i32->u32", 0)
    if not ok_cur or type(cur) ~= "number" then
        status_text = "Could not query current protagonist"
        vise.log("protagonist_switcher: failed to read PLAYER::_GET_PLAYER_CHARACTER_HASH")
        return
    end
    current_hash = cur
    current_name = protagonist_name(cur)

    local ok_part, live_partner = pcall(vise.native.call, "PLAYER::_GET_PARTNER_PLAYER_CHARACTER_HASH", "->u32")
    local live_partner_hash = if ok_part and type(live_partner) == "number" then live_partner else 0

    local target_hash: number
    if explicit_target ~= nil then
        target_hash = explicit_target
    elseif live_partner_hash ~= 0 and live_partner_hash ~= current_hash then
        target_hash = live_partner_hash
    else
        target_hash = opposite_protagonist(current_hash)
    end

    local target_name = protagonist_name(target_hash)
    if target_hash == current_hash then
        status_text = "Already playing as " .. current_name
        vise.log("protagonist_switcher: already active as " .. current_name)
        return
    end

    local target_ped, resolve_source = resolve_target_ped(target_hash, live_partner_hash)
    if target_ped == nil then
        partner_spawned = false
        partner_ready = false
        status_text = target_name .. " ped not spawned"
        vise.log(
            string.format(
                "protagonist_switcher: %s ped is not spawned in world (Path A requires spawned ped)",
                target_name
            )
        )
        return
    end

    -- Self-swap guard on Ped handle.
    local ok_self, cur_ped = pcall(vise.native.call, "PLAYER::GET_PLAYER_PED", "i32->h", 0)
    if ok_self and cur_ped == target_ped then
        status_text = "Target ped matches current ped"
        vise.log("protagonist_switcher: resolved target ped matches current player ped; aborting")
        return
    end

    partner_spawned = true
    local ok_ready, ready = pcall(
        vise.native.call,
        "PLAYER::_IS_PROTAGONIST_PED_READY_FOR_SWITCH",
        "h->b",
        target_ped
    )
    if not ok_ready or ready ~= true then
        partner_ready = false
        status_text = target_name .. " ped not ready for switch"
        vise.log(
            string.format(
                "protagonist_switcher: %s ped found (%s) but not ready for switch yet",
                target_name,
                resolve_source
            )
        )
        return
    end
    partner_ready = true

    -- Exact 5-arg safe synchronous Path A call (6 scrValue cells, zero TLS risk):
    --   playerIdx = 0, targetPed (16B handle), bKeepTasks = false, p3 = false, p4 = false
    local ok_swap, swapped = pcall(
        vise.native.call,
        "PLAYER::_CHANGE_PLAYER_TO_PED",
        "i32,h,b,b,b->b",
        0,
        target_ped,
        false,
        false,
        false
    )
    if not ok_swap or swapped ~= true then
        status_text = "Swap to " .. target_name .. " rejected"
        vise.log(string.format("protagonist_switcher: Path A swap %s -> %s returned false", current_name, target_name))
        return
    end

    local from_name = current_name
    local from_hash = current_hash
    current_hash = target_hash
    current_name = target_name
    partner_hash = from_hash
    partner_name = from_name
    swap_count += 1
    save_state()

    status_text = string.format("Swapped: %s -> %s (#%d)", from_name, target_name, swap_count)
    vise.log(
        string.format(
            "protagonist_switcher: swapped %s -> %s via %s (total=%d)",
            from_name,
            target_name,
            resolve_source,
            swap_count
        )
    )

    vise.events.emit("protagonist:swapped", {
        from = from_name,
        to = target_name,
        from_hash = from_hash,
        to_hash = target_hash,
        swap_count = swap_count,
        method = "path_a_sync",
        resolve_source = resolve_source,
    })

    vise.events.emit("vise.telemetry.event", {
        source = "protagonist_switcher",
        kind = "swapped",
        detail = string.format("%s -> %s (#%d)", from_name, target_name, swap_count),
    })
end

local function parse_target_name(raw: any): number?
    if type(raw) == "string" then
        local lo = string.lower(raw)
        if lo == "jason" or lo == "player_jason" then
            return PERSCHAR_JASON
        elseif lo == "lucia" or lo == "player_lucia" then
            return PERSCHAR_LUCIA
        end
    elseif type(raw) == "number" then
        if raw == PERSCHAR_JASON or raw == PERSCHAR_LUCIA then
            return raw
        end
    end
    return nil
end

-- Cross-script event: allow other mods to trigger a Path A protagonist swap.
vise.events.on("protagonist:swap", function(payload: any)
    pending_swap = true
    if type(payload) == "table" then
        pending_target_hash = parse_target_name(payload.target)
    else
        pending_target_hash = parse_target_name(payload)
    end
end)

if not vise.native.available() then
    status_text = string.format("Offline (%s | swaps=%d)", swap_hotkey, swap_count)
    vise.log(string.format("protagonist_switcher: offline mode (hotkey=%s, swaps=%d)", swap_hotkey, swap_count))
else
    vise.log(string.format("protagonist_switcher: ready (hotkey=%s, Path A sync, swaps=%d)", swap_hotkey, swap_count))
end

vise.on_tick(function(dt: number)
    local step_dt = if dt > 0.0 and dt < 0.25 then dt else (1.0 / 60.0)

    if pending_cycle_hotkey then
        pending_cycle_hotkey = false
        local next_idx = 1
        for i = 1, #HOTKEY_PRESETS do
            if HOTKEY_PRESETS[i] == swap_hotkey then
                next_idx = (i % #HOTKEY_PRESETS) + 1
                break
            end
        end
        swap_hotkey = HOTKEY_PRESETS[next_idx]
        save_state()
        status_text = "Hotkey set to " .. swap_hotkey
        vise.log("protagonist_switcher: hotkey updated to " .. swap_hotkey)
    end

    if pending_save_prefs then
        pending_save_prefs = false
        save_state()
    end

    if vise.input.just_pressed(swap_hotkey) then
        pending_swap = true
        pending_target_hash = nil
    end

    if pending_swap then
        local req_target = pending_target_hash
        pending_swap = false
        pending_target_hash = nil
        attempt_path_a_swap(req_target)
        return
    end

    poll_accum_s += step_dt
    if poll_accum_s >= POLL_INTERVAL_S then
        poll_accum_s = 0.0
        refresh_protagonist_state()
    end
end)

vise.ui.on_menu(function()
    vise.ui.push_color("title_bg", 0.34, 0.12, 0.24, 0.96)
    vise.ui.push_color("border", 0.96, 0.44, 0.62, 0.90)
    vise.ui.push_color("button", 0.40, 0.16, 0.30, 0.92)
    vise.ui.push_color("button_hover", 0.92, 0.36, 0.56, 0.96)

    vise.ui.window("Protagonist Switcher (Path A)", function()
        vise.ui.text(string.format("Active: %s (0x%08X)", current_name, current_hash))
        vise.ui.text(
            string.format(
                "Partner: %s | Spawned: %s | Ready: %s",
                partner_name,
                if partner_spawned then "YES" else "NO",
                if partner_ready then "YES" else "NO"
            )
        )
        vise.ui.text(string.format("Hotkey: %s | Total Swaps: %d", swap_hotkey, swap_count))
        vise.ui.text("Status: " .. status_text)
        vise.ui.separator()

        if vise.ui.button("Swap to Partner (" .. swap_hotkey .. ")") then
            pending_swap = true
            pending_target_hash = nil
        end
        vise.ui.same_line()
        if vise.ui.button("Cycle Hotkey (" .. swap_hotkey .. ")") then
            pending_cycle_hotkey = true
        end

        if vise.ui.button("Switch to Jason") then
            pending_swap = true
            pending_target_hash = PERSCHAR_JASON
        end
        vise.ui.same_line()
        if vise.ui.button("Switch to Lucia") then
            pending_swap = true
            pending_target_hash = PERSCHAR_LUCIA
        end

        local next_hud, ch_hud = vise.ui.checkbox("Show Switcher HUD", show_hud)
        if ch_hud then
            show_hud = next_hud
            pending_save_prefs = true
        end
    end, {
        x = 820,
        y = 48,
        w = 340,
        auto_resize = true,
        bg = { 0.10, 0.05, 0.09, 0.92 },
    })

    vise.ui.pop_color(4)
end)

vise.ui.on_hud(function()
    if not show_hud then
        return
    end

    local x, y, w, h = 24, 206, 304, 62
    vise.ui.draw_rect(x, y, w, h, 0.10, 0.05, 0.09, 0.86, 8.0)
    vise.ui.draw_rect(x, y, w, 3, 0.96, 0.44, 0.62, 0.96, 2.0)

    local header = string.format("PROTAGONIST: %s  |  SWAPS: %d", string.upper(current_name), swap_count)
    vise.ui.draw_text(x + 12, y + 10, header, 0.98, 0.64, 0.76, 1.0)

    local readiness = if partner_ready
        then (partner_name .. " READY (" .. swap_hotkey .. " Swap)")
        elseif partner_spawned then (partner_name .. " spawned (not ready)")
        else status_text
    vise.ui.draw_text(x + 12, y + 32, readiness, 0.94, 0.94, 0.96, 0.94)
end)
