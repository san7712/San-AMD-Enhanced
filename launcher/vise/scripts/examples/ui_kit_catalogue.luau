--!strict
-- UI kit example 4: the look of the game's map section: tab names in a bar at
-- the top, and three kinds of tab besides lists: a profile sheet with a
-- picture, picture cards (Left / Right pick, A opens) and a log with filters.
-- F4 (or RB + D-pad up) opens it. Pictures: scripts/ui_kit_examples/*.png.

local UI = require("ui_kit")

local DIR = "ui_kit_examples/"

local function weather(name: string)
    return function()
        UI.notify("Weather set to " .. name .. ".", { title = "Weather" })
    end
end

local page = UI.page({
    bar = "top",
    tabs = {
        { name = "Profile", image = DIR .. "contact.png", sheet = { title = "Sam Ortega", rows = {
            { label = "Rank", value = "Sergeant", icon = "star" },
            { label = "Shifts Worked", value = "14" },
            { label = "Arrests", value = "37" },
            { label = "Tickets Given", value = "52" },
            { label = "Distance Driven", value = "418 mi" },
            { label = "Favourite Car", value = "Patrol Cruiser" },
        } } },
        { name = "Weather", cards = {
            { label = "Clear", image = DIR .. "sky_clear.png", on_select = weather("clear") },
            { label = "Sunset", image = DIR .. "sky_sunset.png", on_select = weather("sunset") },
            { label = "Night", image = DIR .. "sky_night.png", on_select = weather("night") },
            { label = "Thunder", image = DIR .. "sky_storm.png", on_select = weather("thunder") },
            { label = "Fog", image = DIR .. "sky_fog.png", on_select = weather("fog") },
        } },
        { name = "Log", filters = { "All", "Calls", "Arrests" }, empty = "Nothing here yet.", rows = {
            { text = "Call: a fight outside the diner on 5th.", filter = "Calls" },
            { text = "Arrested a suspect for theft.", filter = "Arrests" },
            { text = "Call: a car parked across a driveway.", filter = "Calls" },
        } },
    },
})

UI.register("Catalogue", page, { desc = "A profile sheet, picture cards and a log with filters." })
UI.open_with(page, { key = "F4", pad = { "RB", "DPAD_UP" } })
vise.on_tick(UI.tick)
