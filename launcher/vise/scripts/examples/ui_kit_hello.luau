--!strict
-- UI kit example 1: the smallest menu, in the look of the game's pause pages.
-- F5 (or LB + D-pad right) opens it. Up/down pick a row, Enter / A runs it,
-- Backspace / B closes. Needs scripts/lib/ui_kit*.luau.

local UI = require("ui_kit")

local menu = UI.menu("Hello", {
    UI.action("Say Hello", function()
        UI.notify("Hello from a VISE menu.") -- the game's own tip, top left
    end),
    UI.toggle("Night Mode", false, function(on)
        UI.notify(if on then "Night mode on." else "Night mode off.")
    end),
    UI.action("Close", function(m)
        m:close()
    end),
}, { footer = "Example" })

UI.register("Hello", menu, { desc = "The smallest menu: a page, a toggle and a tip." })
UI.open_with(menu, { key = "F5", pad = { "LB", "DPAD_RIGHT" } })
vise.on_tick(UI.tick)
