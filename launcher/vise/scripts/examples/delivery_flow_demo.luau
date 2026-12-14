--!strict
-- VISE Gameplay Libraries Example: Express Courier Delivery (`scripts/examples/delivery_flow_demo.luau`)
--
-- Demonstrates `world_nav`, `mission_flow`, and `npc_director` working together:
--   * Press F8 to start a mini delivery contract ~65m ahead of the player
--   * Drives to a ground-snapped drop-off zone guarded by hysteresis (`ZoneWatch`)
--     so arrival/departure never flickers at the boundary
--   * Spawns a living recipient NPC (`NpcDirector`) with ambient wandering (not frozen)
--   * Press E inside the zone to hand off the package, collect a $250 cash payout,
--     and automatically clean up blips, GPS route, objective text, and NPCs
--   * Press F9 at any time to abort cleanly (or reload the script — zero leaks)
--
-- Controls:
--   F8 : Start delivery contract
--   E  : Hand off package when inside the drop-off zone
--   F9 : Abort active contract

local WorldNav = require("world_nav")
local MissionFlow = require("mission_flow")
local NpcDirector = require("npc_director")

local VK_E = 0x45
local VK_F8 = 0x77
local VK_F9 = 0x78

local GPS_SLOT = 3
local DROP_DISTANCE_M = 65.0
local ENTER_RADIUS_M = 8.0
local EXIT_RADIUS_M = 12.5
local ABANDON_RADIUS_M = 350.0
local STAGE_TIMEOUT_MS = 180000
local PAYOUT_CASH = 250
local WALLET_PATHSET = 0x96F2DE61 -- PATHSET_PLAYER_CURRENCY

-- Edge-triggered key helper
local prev_key: { [number]: boolean } = {}
local function key_pressed(vk: number): boolean
    if type(vise) ~= "table" or type(vise.input) ~= "table" or type(vise.input.is_key_down) ~= "function" then
        return false
    end
    local down = vise.input.is_key_down(vk)
    local was_down = prev_key[vk] == true
    prev_key[vk] = down
    return down and not was_down
end

-- Optional native objective line wrapper (fails silently when unavailable)
local objective_id: number = 0
local function set_objective(text: string)
    if not (vise.native.available() and vise.native.resolve("VISE::_SHOW_OBJECTIVE") ~= nil) then
        return
    end
    local buf = buffer.create(#text + 1)
    buffer.writestring(buf, 0, text)
    local ok, id = pcall(vise.native.call, "VISE::_SHOW_OBJECTIVE", "buf,i32->u32", buf, 0)
    if ok and type(id) == "number" and id > 0 then
        objective_id = id
    end
end

local function clear_objective()
    if objective_id == 0 then
        return
    end
    local id = objective_id
    objective_id = 0
    if vise.native.available() and vise.native.resolve("VISE::_CLEAR_OBJECTIVE") ~= nil then
        pcall(vise.native.call, "VISE::_CLEAR_OBJECTIVE", "u32->b", id)
    end
end

local function award_cash(amount: number): number?
    if not (vise.native.available() and vise.native.resolve("VISE::_ADD_CASH") ~= nil) then
        return nil
    end
    local ok, balance = pcall(vise.native.call, "VISE::_ADD_CASH", "u32,i64->i64", WALLET_PATHSET, amount)
    if ok and type(balance) == "number" and balance >= 0 then
        return balance
    end
    return nil
end

local function player_heading_rad(): number
    if not vise.native.available() then
        return 0.0
    end
    local ok_p, ped = pcall(vise.native.call, "PLAYER::PLAYER_PED_ID", "->h")
    if not ok_p or not vise.native.handle_valid(ped) then
        return 0.0
    end
    local ok_h, hdg = pcall(vise.native.call, "ENTITY::GET_ENTITY_HEADING", "h->f32", ped)
    if ok_h and type(hdg) == "number" then
        return hdg
    end
    return 0.0
end

-- Scoped trackers owned by this script
local blips = WorldNav.BlipTracker.new()
local cast = NpcDirector.Director.new({ default_cleanup_mode = "delete" })

-- HUD telemetry snapshot (updated in vise.on_tick, read in vise.ui.on_hud)
local hud_banner = "Press F8 to start Express Courier"
local hud_dist_m: number? = nil
local hud_time_s: number? = nil
local completed_runs = 0
local total_earned = 0

local delivery = MissionFlow.new("express_courier", {
    on_complete = function(summary: any)
        local payout = if type(summary) == "table" and type(summary.payout) == "number"
            then summary.payout
            else PAYOUT_CASH
        completed_runs += 1
        total_earned += payout
        hud_dist_m = nil
        hud_time_s = nil
        hud_banner = string.format("Delivered! +$%d (F8 for next run)", payout)
        vise.log(string.format("delivery_flow_demo: completed run #%d (+$%d)", completed_runs, payout))
    end,
    on_fail = function(reason: string)
        hud_dist_m = nil
        hud_time_s = nil
        hud_banner = "Contract failed: " .. reason .. " (F8 retry)"
        vise.log("delivery_flow_demo: failed - " .. reason)
    end,
    on_abort = function(reason: string)
        hud_dist_m = nil
        hud_time_s = nil
        hud_banner = "Contract aborted (" .. reason .. ")"
        vise.log("delivery_flow_demo: aborted - " .. reason)
    end,
})

-- Stage 1: Compute drop-off location, place objective blip + GPS route, spawn living recipient
delivery:state("dispatch", {
    on_enter = function(ctx)
        -- Register automatic resource cleanup for the entire contract lifecycle.
        ctx:track_cleanup(function()
            clear_objective()
            blips:cleanup()
            cast:cleanup("delete")
        end)

        local ok_pos, px, py, pz = WorldNav.player_coords()
        if not ok_pos then
            ctx:fail("Player coordinates unavailable")
            return
        end

        local heading = player_heading_rad()
        local dx, dy, approx_z = WorldNav.offset_from_heading(px, py, pz, heading, DROP_DISTANCE_M, 0.0, 0.0)
        local dz = WorldNav.resolve_ground_z(dx, dy, approx_z, pz)

        ctx.data.drop_x = dx
        ctx.data.drop_y = dy
        ctx.data.drop_z = dz
        ctx.data.zone = WorldNav.ZoneWatch.new(dx, dy, dz, ENTER_RADIUS_M, EXIT_RADIUS_M, {
            use_2d = true,
            max_dz = 8.0,
        })

        blips:add_coord_blip(dx, dy, dz, {
            color = WorldNav.COLORS.YELLOW,
            scale = 1.1,
            gps_slot = GPS_SLOT,
            gps_color = WorldNav.COLORS.OBJECTIVE,
        })

        -- Spawn a reactive recipient NPC (non-blocking; wanders naturally near the drop-off).
        cast:spawn_async({
            model = "a_m_y_skater_01",
            x = dx,
            y = dy,
            z = dz,
            heading = WorldNav.heading_between(dx, dy, px, py),
            snap_ground = true,
            block_non_temp_events = false,
            behavior = "wander",
            wander_radius = 4.0,
            tag = "recipient",
        }, function(ped, err)
            if ped ~= nil then
                ctx.data.recipient = ped
                vise.log("delivery_flow_demo: recipient arrived at drop-off")
            elseif err ~= nil then
                vise.log("delivery_flow_demo: recipient spawn skipped (" .. err .. ")")
            end
        end)

        -- Arm mission-wide guards (grace periods prevent premature failure on start).
        ctx:guard_player_death(true, "You were incapacitated", 1000)
        ctx:guard_abandon(dx, dy, dz, ABANDON_RADIUS_M, {
            reason = "Abandoned the delivery area",
            use_2d = true,
            grace_ms = 2000,
        })

        ctx:transition("drive_to_drop")
    end,
})

-- Stage 2: Drive or walk to the drop-off zone
delivery:state("drive_to_drop", {
    on_enter = function(ctx)
        ctx:timeout(STAGE_TIMEOUT_MS, "Delivery window expired")
        hud_banner = "Deliver the package to the yellow marker"
        set_objective("Deliver the package to the drop-off zone.")
    end,
    on_tick = function(ctx, _dt_ms)
        local ok_pos, px, py, pz = WorldNav.player_coords()
        if not ok_pos then
            return
        end
        local zone = ctx.data.zone :: WorldNav.ZoneWatchObject
        hud_dist_m = zone:distance(px, py, pz)
        local rem = ctx:remaining_ms()
        hud_time_s = if rem ~= nil then math.ceil(rem / 1000.0) else nil

        local state = zone:update(px, py, pz)
        if state == "entered" or state == "inside" then
            ctx:transition("handoff")
        end
    end,
})

-- Stage 3: Inside the drop-off zone — press E to complete, or step outside exit_radius to resume approach
delivery:state("handoff", {
    on_enter = function(ctx)
        ctx:timeout(60000, "Recipient left the drop-off")
        hud_banner = "Arrived! Press E to hand off package"
        set_objective("Press E to hand off the package.")
    end,
    on_tick = function(ctx, _dt_ms)
        local ok_pos, px, py, pz = WorldNav.player_coords()
        if not ok_pos then
            return
        end
        local zone = ctx.data.zone :: WorldNav.ZoneWatchObject
        hud_dist_m = zone:distance(px, py, pz)
        local rem = ctx:remaining_ms()
        hud_time_s = if rem ~= nil then math.ceil(rem / 1000.0) else nil

        if zone:update(px, py, pz) == "exited" then
            ctx:transition("drive_to_drop")
            return
        end

        if key_pressed(VK_E) then
            local new_bal = award_cash(PAYOUT_CASH)
            if new_bal ~= nil then
                vise.log("delivery_flow_demo: wallet balance $" .. tostring(new_bal))
            end
            ctx:complete({ payout = PAYOUT_CASH })
        end
    end,
})

vise.log("delivery_flow_demo: ready (F8 Start | E Deliver | F9 Abort)")

vise.on_tick(function(dt: number)
    WorldNav.tick()
    cast:tick(dt)

    if key_pressed(VK_F8) and not delivery:is_running() then
        delivery:start("dispatch")
    elseif key_pressed(VK_F9) and delivery:is_running() then
        delivery:abort("cancelled by player")
    end

    delivery:tick(dt)
end)

vise.ui.on_hud(function()
    local x, y, w, h = 24, 26, 360, 72
    local running = delivery:is_running()
    local ar, ag, ab = if running then 0.96 else 0.45, if running then 0.78 else 0.72, if running then 0.24 else 0.96

    vise.ui.draw_rect(x, y, w, h, 0.06, 0.07, 0.11, 0.84, 8.0)
    vise.ui.draw_rect(x, y, 4, h, ar, ag, ab, 0.95, 2.0)

    local stage_label = delivery:current_state() or delivery:status()
    vise.ui.draw_text(x + 14, y + 8, "EXPRESS COURIER  |  " .. string.upper(stage_label), ar, ag, ab, 1.0)
    vise.ui.draw_text(x + 14, y + 29, hud_banner, 0.94, 0.96, 1.0, 1.0)

    local footer: string
    if running and hud_dist_m ~= nil then
        local t_str = if hud_time_s ~= nil then string.format("%ds", hud_time_s) else "--"
        footer = string.format("Dist %.0fm  |  Time %s  |  E Deliver  |  F9 Abort", hud_dist_m, t_str)
    else
        footer = string.format("Runs %d  |  Earned $%d  |  F8 Start", completed_runs, total_earned)
    end
    vise.ui.draw_text(x + 14, y + 49, footer, 0.72, 0.76, 0.86, 0.95)
end)
