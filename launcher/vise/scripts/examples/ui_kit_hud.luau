--!strict
-- UI kit example 7: the kit's ready-made HUD pieces in the game's look: an
-- info panel with a meter, a countdown, an objective line, a hold-to-confirm
-- prompt, a checklist, subtitles, a label in the world and a busy spinner.
-- F9 (or RB + D-pad left) starts a delivery run, and F9 again ends it. Hold Y
-- (F on a keyboard) to drop the cargo.
-- Needs scripts/lib/ui_kit*.luau.

local UI = require("ui_kit")
local PINK = UI.look.colors.pink

local run: any = nil

local function stop()
    if run == nil then
        return
    end
    for _, p in ipairs(run.pieces) do
        p:remove()
    end
    run = nil
end

local function start()
    local r: any = { cargo = 1, pieces = {} }
    run = r
    local objective = UI.objective("Take the van to the **docks** before the time runs out.", { time = 8 })
    local panel = UI.panel({
        title = "Delivery",
        value = "1 / 3",
        lines = { "Pick-up: the airport", { "Fragile cargo", PINK } },
        meter = { 1, "Cargo", "100%" },
    })
    local timer = UI.timer(90, {
        label = "Time Left",
        on_done = function()
            objective:set("Out of time. The cargo is **late**.")
        end,
    })
    local jobs = UI.checklist({ title = "Jobs", items = { { "Pick up the van", true }, "Drive to the docks", "Drop the cargo" } })
    local talk = UI.subtitles()
    talk:say("Boss", "The van's yours. Get it to the docks, and don't scratch it.", 4)
    talk:say("You", "On my way.", 2)
    -- a label 6 m north of where the run started (a real mod puts it on its drop-off)
    local here = UI.hooks.player_pos
    local px, py, pz
    if here ~= nil then
        px, py, pz = here()
    end
    local drop = if px ~= nil and py ~= nil and pz ~= nil then UI.label({ px, py + 6, pz }, "Drop-off", { distance = true }) else nil
    local saving: any = nil
    local hold: any
    hold = UI.hold("extra", "Hold to Drop the Cargo", {
        time = 1.5,
        on_done = function()
            timer:pause()
            hold:hide()
            panel:set({ value = "2 / 3", accent = false, lines = { "Dropped at the docks", "Paid: $800" } })
            objective:set("Cargo dropped. **$800** paid.", 5)
            jobs:check(2)
            jobs:check(3)
            talk:say("Boss", "Nice work. Money's in your account.", 3)
            if drop ~= nil then
                drop:hide()
            end
            saving = UI.spinner("Saving")
            table.insert(r.pieces, saving)
        end,
    })
    -- the cargo takes knocks on the way: the meter in the panel goes down
    local knocks = UI.hud(function(dt: number)
        if r.cargo > 0.35 and timer.running then
            r.cargo = math.max(0.35, r.cargo - dt * 0.02)
            panel:set({ meter = { r.cargo, "Cargo", math.floor(r.cargo * 100 + 0.5) .. "%" } })
        end
    end)
    r.pieces = { objective, panel, timer, hold, knocks, jobs, talk }
    if drop ~= nil then
        table.insert(r.pieces, drop)
    end
end

local function toggle_run()
    if run == nil then
        start()
    else
        stop()
    end
end

UI.register("Delivery Run", toggle_run, { desc = "Start or end a delivery run, with every HUD piece." })
UI.open_with(toggle_run, { key = "F9", pad = { "RB", "DPAD_LEFT" } })
vise.on_tick(UI.tick)
