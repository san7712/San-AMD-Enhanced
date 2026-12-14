--!strict
-- Live Per-Mod Frame-Time Profiler HUD (`scripts/examples/perf_hud.luau`)
--
-- Displays live per-script Luau tick timings from `vise.perf.stats()` in a
-- lightweight `ui_kit` HUD panel (last / avg / max ms and VM heap KiB),
-- color-coded against the 16.6 ms 60 fps frame budget.
--
-- Controls:
--   F8  (or LB + VIEW) : Toggle the profiler HUD on/off
--   F10 (or LB + RB)   : Shared Mods menu -> "Perf Profiler" (reset peaks, rows, budget)
--
-- Needs `scripts/lib/ui_kit*.luau`.

local UI = require("ui_kit")
local C = UI.look.colors

local COLOR_OK = C.text
local COLOR_WARN = { 255, 206, 86, 1 }
local COLOR_HOT = C.pink

local REFRESH_S = 0.25
local DEFAULT_MAX_ROWS = 5
local DEFAULT_BUDGET_MS = 4.0

local visible = true
local max_rows = DEFAULT_MAX_ROWS
local budget_ms = DEFAULT_BUDGET_MS
local accum_s = REFRESH_S

local function load_saved()
    if vise and vise.storage and vise.storage.get then
        local ok_v, v = pcall(vise.storage.get, "perf_hud_visible")
        if ok_v and type(v) == "boolean" then
            visible = v
        end
    end
end

local function save_visible()
    if vise and vise.storage and vise.storage.set then
        pcall(vise.storage.set, "perf_hud_visible", visible)
    end
end

local function color_for_ms(ms: number): { number }
    if ms >= budget_ms then
        return COLOR_HOT
    elseif ms >= budget_ms * 0.4 then
        return COLOR_WARN
    end
    return COLOR_OK
end

local function short_name(name: string): string
    local trimmed = name
    if string.sub(trimmed, -5) == ".luau" then
        trimmed = string.sub(trimmed, 1, -6)
    elseif string.sub(trimmed, -4) == ".lua" then
        trimmed = string.sub(trimmed, 1, -5)
    end
    if #trimmed > 16 then
        return string.sub(trimmed, 1, 15) .. "~"
    end
    return trimmed
end

local function format_ms(ms: number): string
    if ms >= 10.0 then
        return string.format("%.1f", ms)
    end
    return string.format("%.2f", ms)
end

local function build_snapshot(): (string, { any }, number, string)
    if not (vise and vise.perf and vise.perf.stats) then
        return "N/A", { "vise.perf unavailable" }, 0, "0%"
    end
    local snap = vise.perf.stats()
    local total_avg = snap.total_avg_ms or 0
    local total_max = snap.total_max_ms or 0
    local header_val = format_ms(total_avg) .. " / " .. format_ms(total_max) .. " ms"
    local lines: { any } = {}
    local scripts = snap.scripts or {}
    local count = math.min(#scripts, max_rows)
    for i = 1, count do
        local s = scripts[i]
        local row_text = short_name(tostring(s.name or "?"))
            .. "  " .. format_ms(s.avg_ms or 0)
            .. " / " .. format_ms(s.max_ms or 0) .. "ms"
            .. "  " .. tostring(math.floor((s.memory_kb or 0) + 0.5)) .. "K"
        table.insert(lines, { row_text, color_for_ms(s.avg_ms or 0) })
    end
    if #lines == 0 then
        table.insert(lines, "Waiting for script ticks...")
    end
    local frac = math.clamp(total_avg / math.max(0.1, budget_ms), 0, 1)
    local pct = tostring(math.floor(frac * 100 + 0.5)) .. "%"
    return header_val, lines, frac, pct
end

load_saved()

local panel = UI.panel({
    title = "Script Perf",
    value = "0.00 ms",
    anchor = "top_right",
    width = 500,
    lines = { "Collecting samples..." },
    meter = { 0, "Frame Budget", "0%" },
})

if not visible then
    panel:hide()
end

local function set_hud_visible(on: boolean)
    visible = on
    if visible then
        panel:show()
        accum_s = REFRESH_S
    else
        panel:hide()
    end
    save_visible()
end

local function toggle_hud()
    set_hud_visible(not visible)
end

local settings_menu = UI.menu("Perf Profiler", {
    UI.toggle("Show Perf HUD", visible, function(on: boolean)
        set_hud_visible(on)
    end, { id = "show_hud" }),
    UI.action("Reset Peaks & Averages", function()
        if vise and vise.perf and vise.perf.reset then
            vise.perf.reset()
        end
        accum_s = REFRESH_S
        UI.notify("Profiler counters reset.")
    end),
    UI.slider("Visible Scripts", { min = 2, max = 8, step = 1, value = max_rows }, function(v: number)
        max_rows = math.floor(v + 0.5)
        accum_s = REFRESH_S
    end),
    UI.choice("Budget Target", { "2.0 ms", "4.0 ms", "8.0 ms" }, 2, function(_label: string, idx: number)
        local targets = { 2.0, 4.0, 8.0 }
        budget_ms = targets[idx] or DEFAULT_BUDGET_MS
        accum_s = REFRESH_S
    end),
    UI.action("Close", function(m: any)
        m:close()
    end),
}, { footer = "F8 toggles HUD" })

UI.open_with(toggle_hud, { key = "F8", pad = { "LB", "VIEW" } })
UI.register("Perf Profiler", settings_menu, {
    desc = "Live per-script Luau tick timings (avg / max ms and VM heap KiB). Press F8 to toggle the HUD.",
})

local function refresh_hud(dt: number)
    if not visible then
        return
    end
    accum_s += dt
    if accum_s < REFRESH_S then
        return
    end
    accum_s = 0
    local value, lines, frac, pct = build_snapshot()
    panel:set({
        value = value,
        lines = lines,
        accent = if frac >= 1 then COLOR_HOT elseif frac >= 0.4 then COLOR_WARN else C.pink,
        meter = { frac, "Budget (" .. format_ms(budget_ms) .. "ms)", pct },
    })
end

vise.on_tick(function(dt: number)
    refresh_hud(dt)
    UI.tick(dt)
end)

if type(vise.on_unload) == "function" then
    pcall(vise.on_unload, function()
        panel:remove()
    end)
end
