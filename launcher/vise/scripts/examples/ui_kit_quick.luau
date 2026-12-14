--!strict
-- UI kit example 8: the kit's own screens: a quick-pick wheel and text entry.
-- Home (or RB + D-pad right) opens the wheel; point with the stick or D-pad,
-- A picks. "Name Your Car" opens the on-screen keyboard (a real keyboard
-- types too). Every example is also on the shared Mods page (F10 / LB + RB).
-- Needs scripts/lib/ui_kit*.luau.

local UI = require("ui_kit")

local car_name = "Coupe"
local said: any = nil

local function tell(text: string)
    if said ~= nil then
        said:remove()
    end
    said = UI.objective(text, { time = 4 })
end

local wheel = UI.wheel({ "Map", "Phone", "Radio", "Name Your Car", "Horn", "Lights", "Wave", "Whistle" },
    function(_i, item)
        if item == "Name Your Car" then
            UI.keyboard({
                title = "Name Your Car",
                max = 16,
                on_done = function(text)
                    if text ~= "" then
                        car_name = text
                    end
                    tell("Your car is now called **" .. car_name .. "**.")
                end,
            }):open()
        else
            tell("Picked: **" .. tostring(item) .. "**.")
        end
    end, { title = "Quick Actions" })

UI.register("Quick Actions", wheel, { desc = "A quick-pick wheel, and text entry to name your car." })
UI.open_with(wheel, { key = "HOME", pad = { "RB", "DPAD_RIGHT" } })
vise.on_tick(UI.tick)
