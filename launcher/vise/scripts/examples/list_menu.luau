--!strict
-- The game's own list menu (the vertical list a fridge or a cupboard opens)
-- with your own rows, using scripts/lib/list_menu_helpers.luau.
--
-- Numpad+ : open a three-row list; A picks a row and closes it
-- Numpad- : open the same list, but it stays open after each pick
-- Numpad* : with the list open, grey the highlighted row, or un-grey it
-- In the list: up / down on the d-pad move the highlight, B closes it.
-- Row 2 starts greyed: the highlight still stops on it, but A on it is no
-- pick and the list stays open. The script logs every pick, every A on a
-- greyed row and every change; greyed rows stay greyed the next time the list
-- opens. Rows 1 and 2 are your own words; row 3 is a game text label
-- (INTERACT_OPEN) shown with the game's own word.
--
-- See list_menu_helpers.luau for the natives underneath.

local ListMenu = require("list_menu_helpers")

local TEXTS: { string | number } = { "Say hello", "Wave goodbye", vise.joaat("INTERACT_OPEN") }
local NAMES = { "Say hello", "Wave goodbye", "the game's INTERACT_OPEN" }
local enabled = { true, false, true } -- row 2 starts greyed

local function log(message: string)
    vise.log("list_menu: " .. message)
end

if not vise.native.available() then
    log("natives are not available here (offline host); nothing to do")
    return
end

local picks = 0

local function open(stay_open: boolean)
    local rows: { ListMenu.Row } = {}
    for i, text in TEXTS do
        rows[i] = { text = text, enabled = enabled[i] }
    end
    -- Open on the row that was highlighted last time.
    local ok, why = ListMenu.open(rows, { highlight = ListMenu.highlighted(), stay_open = stay_open })
    if not ok then
        log("no list: " .. tostring(why))
    elseif stay_open then
        log("list open; it stays open after a pick, B closes it")
    else
        log("list open; A picks a row, B closes it")
    end
end

local function toggle_highlighted()
    local row = ListMenu.highlighted()
    local ok, why = ListMenu.set_enabled(row, not enabled[row])
    if not ok then
        log("can't change row " .. row .. ": " .. tostring(why))
        return
    end
    enabled[row] = not enabled[row]
    log(string.format("row %d (%s) is %s now", row, NAMES[row], if enabled[row] then "enabled" else "greyed"))
end

local function cleanup_on_unload(reason: string?)
    if vise.native.available() then
        pcall(ListMenu.close)
    end
    log("unloaded (" .. tostring(reason or "unload") .. "); list menu closed")
end

if type(vise.on_unload) == "function" then
    pcall(vise.on_unload, cleanup_on_unload)
end

log("loaded; Numpad+ = a list that closes on a pick, Numpad- = one that stays open, Numpad* = grey a row")

vise.on_tick(function(_dt: number)
    local event, row = ListMenu.update()
    if event == "picked" and row ~= nil then
        picks += 1
        log(string.format("picked row %d (%s); %d pick(s) so far", row, NAMES[row], picks))
    elseif event == "blocked" and row ~= nil then
        log(string.format("row %d (%s) is greyed: no pick", row, NAMES[row]))
    elseif event == "back" then
        log("closed with B")
    end
    if vise.input.just_pressed("ADD") then
        open(false)
    elseif vise.input.just_pressed("SUBTRACT") then
        open(true)
    elseif vise.input.just_pressed("MULTIPLY") and ListMenu.is_open() then
        toggle_highlighted()
    end
end)
