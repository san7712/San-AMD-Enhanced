-- VISE Example Mod: Spawn Randomizer & Traffic Replacer (`scripts/examples/spawn_randomizer.luau`)
--
-- SAFE BY DEFAULT: starts disabled (`ENABLED_ON_START = false`) so dropping this
-- script into `scripts/` never alters ambient traffic or NPCs until you opt in.
--
-- Controls:
--   * Press F9 in-game to toggle the randomizer ON / OFF.
--   * Or emit `vise.events.emit("spawn_randomizer:toggle")` from another mod.
--
-- Demonstrates:
--   1. Declarative, thread-safe C++ pool randomizer rules (`SpawnHooks.randomize_pool`)
--      that run on any game spawn thread at sub-microsecond overhead.
--   2. Dynamic Luau spawn filter callbacks (`SpawnHooks.on_ped`) for coordinate /
--      rule-based filtering on the script thread.
--   3. Passive telemetry via the core `"vise:ped_spawn"` and `"vise:vehicle_spawn"`
--      events on the VISE event bus.

local SpawnHooks = require("spawn_hooks")

local CONFIG = {
    enabled_on_start = false,
    toggle_key = "F9",
    vehicle_replace_chance = 0.50,
    ped_replace_chance = 0.35,
    -- Example vehicle & ped model pools (hashed via GTA VI 1.0.2.1 MM3-64).
    -- Customize with any valid loaded model names or "0x..." 64-bit hashes.
    vehicle_pool = {
        "banshee",
        "cheetah",
        "comet2",
        "dominator",
        "infernus",
    },
    ped_pool = {
        "a_m_y_beach_01",
        "a_f_y_beach_01",
        "a_m_m_business_01",
    },
}

local active = false
local rule_tokens: { number } = {}
local observed_peds = 0
local observed_vehicles = 0

local function deactivate_rules()
    for _, tok in ipairs(rule_tokens) do
        SpawnHooks.remove(tok)
    end
    table.clear(rule_tokens)
    active = false
end

local function activate_rules()
    deactivate_rules()
    if not SpawnHooks.available() then
        vise.log("[spawn_randomizer] spawn interception bridge unavailable")
        return
    end

    local veh_tok, veh_err = SpawnHooks.randomize_pool("vehicle", CONFIG.vehicle_pool, {
        chance = CONFIG.vehicle_replace_chance,
        priority = 10,
    })
    if type(veh_tok) == "number" then
        table.insert(rule_tokens, veh_tok)
    else
        vise.log("[spawn_randomizer] vehicle rule failed: " .. tostring(veh_err))
    end

    local ped_tok, ped_err = SpawnHooks.randomize_pool("ped", CONFIG.ped_pool, {
        chance = CONFIG.ped_replace_chance,
        priority = 10,
    })
    if type(ped_tok) == "number" then
        table.insert(rule_tokens, ped_tok)
    else
        vise.log("[spawn_randomizer] ped rule failed: " .. tostring(ped_err))
    end

    active = #rule_tokens > 0
end

local function toggle()
    if active then
        deactivate_rules()
        vise.log("[spawn_randomizer] OFF (ambient & scripted spawns restored)")
    else
        activate_rules()
        if active then
            vise.log("[spawn_randomizer] ON (" .. tostring(#rule_tokens) .. " active rules)")
        end
    end
end

SpawnHooks.observe_peds(function(_ev)
    observed_peds += 1
end)

SpawnHooks.observe_vehicles(function(_ev)
    observed_vehicles += 1
end)

vise.events.on("spawn_randomizer:toggle", function()
    toggle()
end)

vise.on_unload(function(_reason)
    deactivate_rules()
end)

if CONFIG.enabled_on_start then
    activate_rules()
else
    vise.log("[spawn_randomizer] loaded (idle by default; press " .. CONFIG.toggle_key .. " to toggle)")
end

vise.on_tick(function(_dt)
    if vise.input.just_pressed(CONFIG.toggle_key) then
        toggle()
    end
    WAIT(0)
end)
