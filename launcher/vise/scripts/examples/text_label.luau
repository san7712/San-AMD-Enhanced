--!strict
-- Game text labels with your own words: everywhere the game shows a label
-- (prompts, menus, help text), it shows yours instead, until you clear it.
--
-- Numpad4 : the lock-on prompt's "Greet" option (label INTERACT_GREET) reads
--           "Say hi"; lock on to someone to see it
-- Numpad5 : the game's own words again
--
-- Underneath: VISE::_SET_TEXT_LABEL and VISE::_CLEAR_TEXT_LABEL, offered when
-- the game's profile has hooks.text_labels (profiles/1.0.2.1.json does).

local LABEL = vise.joaat("INTERACT_GREET") -- a label is the joaat hash of its name
local WORDS = "Say hi"

local function log(message: string)
    vise.log("text_label: " .. message)
end

if not vise.native.available() then
    log("natives are not available here (offline host); nothing to do")
    return
end

-- The words as the native wants them: a buffer ending in a NUL byte.
local function words_buffer(text: string): buffer
    local b = buffer.create(#text + 1) -- zero-filled, so the last byte is the NUL
    buffer.writestring(b, 0, text)
    return b
end

local function set_words()
    local ok, shown = pcall(vise.native.call, "VISE::_SET_TEXT_LABEL", "u32,buf->b", LABEL,
        words_buffer(WORDS))
    if not ok then
        log("this VISE can't change text labels: " .. tostring(shown))
    elseif shown then
        log('INTERACT_GREET now reads "' .. WORDS .. '"')
    else
        log("the game has no INTERACT_GREET text loaded")
    end
end

local function clear_words()
    local ok, had = pcall(vise.native.call, "VISE::_CLEAR_TEXT_LABEL", "u32->b", LABEL)
    if ok then
        log(if had then "INTERACT_GREET has the game's words again" else "nothing to clear")
    end
end

log("loaded; Numpad4 = Greet reads \"" .. WORDS .. "\", Numpad5 = the game's words")

-- Words stay until cleared, even after this script is gone: start clean, so
-- a hot reload never leaves words behind that no script owns. Natives only
-- work inside a tick, so this happens on the first one, not at load.
local started = false

vise.on_tick(function(_dt: number)
    if not started then
        started = true
        clear_words()
    end

    if vise.input.just_pressed("NUMPAD4") then
        set_words()
    elseif vise.input.just_pressed("NUMPAD5") then
        clear_words()
    end
end)
