-- Two coordinated tick handlers using WAIT(ms):
--   1. A four-phase state machine advancing every 500 ms of host time.
--   2. A peer watchdog reporting elapsed host time and transition progress every 1000 ms.
-- Runs strictly within VISE's sandboxed Luau surface (no standard libraries).

local phases = { "idle", "scan", "lock", "cooldown" }
local step_ms = 500
local watchdog_ms = 1000

local phase_index = 1
local cycle = 1
local transitions = 0
local last_seen_transitions = 0
local elapsed_ms = 0

vise.log("state_machine ready: phase=" .. phases[phase_index] .. " step=" .. step_ms .. "ms")

vise.on_tick(function()
    while true do
        WAIT(step_ms)
        phase_index += 1
        if phase_index > #phases then
            phase_index = 1
            cycle += 1
        end
        transitions += 1
        vise.log(
            "state_machine: cycle=" .. cycle ..
            " phase=" .. phases[phase_index] ..
            " transition=#" .. transitions
        )
    end
end)

vise.on_tick(function()
    while true do
        WAIT(watchdog_ms)
        elapsed_ms += watchdog_ms
        local delta = transitions - last_seen_transitions
        last_seen_transitions = transitions
        if delta == 0 then
            vise.log(
                "watchdog: stalled at phase=" .. phases[phase_index] ..
                " elapsed=" .. elapsed_ms .. "ms"
            )
        else
            vise.log(
                "watchdog: elapsed=" .. elapsed_ms .. "ms" ..
                " phase=" .. phases[phase_index] ..
                " cycle=" .. cycle ..
                " delta=" .. delta
            )
        end
    end
end)
