-- Minimal heartbeat script demonstrating host-time accumulation and interval logging.
-- Runs strictly within VISE's sandboxed Luau surface (no standard libraries).

local beats = 0
local ticks = 0
local elapsed_seconds = 0

vise.log("heartbeat ready: logging every 1000 ms of host time")

vise.on_tick(function()
    while true do
        vise.wait(1000)
        beats += 1
        vise.log(
            "heartbeat #" .. beats ..
            " | host_time=" .. elapsed_seconds .. "s" ..
            " | ticks=" .. ticks
        )
    end
end)

vise.on_tick(function(dt)
    ticks += 1
    elapsed_seconds += dt
end)
