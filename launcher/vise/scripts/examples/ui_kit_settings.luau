--!strict
-- UI kit example 2: a mod's settings in the look of the game's Settings.
-- F7 (or LB + D-pad up) opens it. LB / RB (Q / E) change tab, up/down pick a
-- row, left/right change a value, Y (F) restores a tab's defaults,
-- Backspace / B closes. Values with an `id` are saved between sessions.

local UI = require("ui_kit")

local DEFAULTS = { skies = false, traffic = 2, time = 5, text = 1, hints = true, sfx = 10, voices = 8 }

local page = UI.page({
    title = "Example Mod",
    save = "ui_kit_settings_example",
    tabs = {
        { name = "General", rows = {
            UI.header("World"),
            UI.toggle("Clear Skies", false, nil, { id = "skies",
                desc = "Keeps the weather clear while the mod runs." }),
            UI.choice("Traffic", { "Light", "Normal", "Heavy" }, 2, nil, { id = "traffic",
                desc = "How many cars are on the roads." }),
            UI.slider("Time Speed", { id = "time", min = 0, max = 10, step = 1, value = 5,
                desc = "How fast the clock runs: 5 is the game's own speed." }),
            UI.header("Controls"),
            UI.action("Using This Menu", nil, { detail = {
                body = "Press {A} to pick a row and {B} to go back.\n\n**Tip:** {LB} and {RB} change tab.",
            } }),
        } },
        { name = "Display", rows = {
            UI.header("Text"),
            UI.choice("Text Size", { "Small", "Medium", "Large" }, 1, nil, { id = "text" }),
            UI.toggle("Show Hints", true, nil, { id = "hints", desc = "Shows button hints at the bottom right." }),
        } },
        { name = "Audio", rows = {
            UI.header("Volume"),
            UI.slider("Effects", { id = "sfx", min = 0, max = 10, step = 1, value = 10 }),
            UI.slider("Voices", { id = "voices", min = 0, max = 10, step = 1, value = 8 }),
        } },
        { name = "About", rows = {
            UI.header("Example Mod"),
            UI.action("Version", nil, { locked = true, desc = "Version 1.0" }),
            UI.action("More Help", nil, { detail = {
                body = "Questions and fixes are on the mod's page.",
                box = UI.info_box({ image = "vi_logo", text = "Visit the mod's page for help:",
                    link = "example.com/example-mod" }),
            } }),
        } },
    },
    hints = { { "extra", "Restore Defaults" } },
    on_key = function(p, action)
        if action ~= "extra" then
            return
        end
        UI.confirm("Restore Defaults", "Put every setting on this tab back to its default?", function(yes)
            if yes then
                for id, v in DEFAULTS do
                    p:list():set_value(id, v) -- ids not on this tab are left alone
                end
            end
        end)
    end,
})

-- Reading a value anywhere in your mod (the shown tab's list, or keep each
-- tab's list from page:add_tab):  page:list():value("traffic") --> "Normal", 2

UI.register("Example Settings", page, { desc = "Tabs, choices, sliders and switches, saved between sessions." })
UI.open_with(page, { key = "F7", pad = { "LB", "DPAD_UP" } })
vise.on_tick(UI.tick)
