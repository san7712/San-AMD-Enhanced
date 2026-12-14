-- Edit these two values, save, then advance the offline host.
local label = "Desk check"
local interval_ms = 1000

local reminders = 0
vise.log("Reminder ready: " .. label .. " every " .. interval_ms .. " ms of host time")

vise.on_tick(function()
    -- The same handler resumes after each WAIT, so the count persists.
    while true do
        WAIT(interval_ms)
        reminders += 1
        vise.log(label .. ": reminder " .. reminders)
    end
end)
