--!strict
-- UI kit example: the game's pause menu look.
-- F6 (or LB + D-pad left) opens a pause home with the VI logo and icon rows;
-- Game opens a sub-page. Up/down pick a row, Enter / A runs it, Backspace / B
-- goes back. Needs scripts/lib/ui_kit*.luau.

local UI = require("ui_kit")

local game = UI.menu("Game", {
    UI.action("Save Game", function() UI.notify("Saved.") end),
    UI.action("Load Game"),
    UI.action("New Game"),
}, { footer = "Build 930.048.020" })

local home = UI.pause({
    rows = {
        UI.action("Map", nil, { icon = "menu_map" }),
        UI.submenu("Game", game, { icon = "menu_game" }),
        UI.action("Store", nil, { icon = "menu_store" }),
        UI.action("Help", nil, { icon = "menu_help" }),
        UI.action("Photo Studio", nil, { icon = "menu_photo" }),
        UI.action("Settings", nil, { icon = "menu_settings" }),
    },
    hints = { { "alt", "Photo Studio" } },
})

UI.register("Pause Menu", home, { desc = "The pause menu's home, with the VI logo and icon rows." })
UI.open_with(home, { key = "F6", pad = { "LB", "DPAD_LEFT" } })
vise.on_tick(UI.tick)
