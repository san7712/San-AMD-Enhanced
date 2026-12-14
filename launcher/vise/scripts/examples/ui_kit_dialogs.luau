--!strict
-- UI kit example 5: the game's full-screen alert, yes/no and pick-one
-- questions in its look, and the game's own notices.
-- F11 (or LB + X) opens a menu of them. A question takes the controls until it
-- is answered; the notices are the game's, shown by VISE's game UI bridge.

local UI = require("ui_kit")

local function said(ok: any, why: any)
    if ok == false then
        UI.notify("Not shown: " .. tostring(why))
    end
end

local menu = UI.menu("Messages", {
    UI.action("An Alert", function()
        UI.alert({ title = "Shift Over", body = "Your shift has ended. Head back to the station to sign off.",
            hints = { { "A", "Got it" } } })
    end),
    UI.action("Ask Yes or No", function()
        UI.confirm("Sell the Car?", "The buyer offers $18,500 for the coupe. The car goes for good.", function(yes)
            UI.notify(if yes then "Sold for $18,500." else "You kept the car.")
        end)
    end),
    UI.action("Pick One of Three", function()
        UI.choose("Where To?", "Pick a drop-off point for the delivery.", { "Docks", "Airport", "Hills" },
            function(i, name)
                if i ~= nil then
                    UI.notify("Drop-off set: " .. tostring(name) .. ".")
                end
            end)
    end),
    UI.header("The Game's Notices"),
    UI.action("Tip", function() said(UI.notify("A new job is waiting.")) end),
    UI.action("Card", function() said(UI.notify("A fight outside the diner on 5th.", { title = "Dispatch" })) end),
    UI.action("Banner", function() said(UI.notify("Shift started", { kind = "banner" })) end),
    UI.action("Big Banner", function() said(UI.notify("Shift Over", { kind = "big", title = "Shift Over" })) end),
}, { footer = "Example" })

UI.register("Messages", menu, { desc = "The full-screen alert, questions and the game's notices." })
UI.open_with(menu, { key = "F11", pad = { "LB", "X" } })
vise.on_tick(UI.tick)
