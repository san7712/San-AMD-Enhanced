--!strict
-- UI kit example 6: the game's own list menu (the one a fridge or a cupboard
-- opens) with your rows. End (or RB + D-pad down) opens it; A picks a row,
-- B closes it. The game draws it, so it only shows in the game.

local UI = require("ui_kit")

local ROWS = { "Grab a Coffee", "Read the Paper", { text = "Use the Phone", enabled = false }, "Leave" }

local function open()
    local handle, why = UI.list({
        rows = ROWS,
        on_select = function(i: number, row: any)
            local text = if type(row) == "table" then row.text else row
            UI.notify("Picked: " .. tostring(text))
        end,
        on_blocked = function()
            UI.notify("Not now.")
        end,
    })
    if handle == false then
        vise.log("ui_kit_world: " .. tostring(why))
    end
end

UI.register("World List", open, { desc = "The game's own list menu, with your rows." })
UI.open_with(open, { key = "End", pad = { "RB", "DPAD_DOWN" } })
vise.on_tick(UI.tick)
